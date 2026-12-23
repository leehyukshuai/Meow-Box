using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using MeowBox.Controller.Services;
using MeowBox.Controller.Views;
using MeowBox.Core.Services;
using WinRT.Interop;
using Windows.Foundation;
using Windows.Graphics;

namespace MeowBox.Controller;

public sealed partial class MainWindow : Window
{
    private const int InitialWidth = 1020;
    private const int InitialHeight = 720;
    private const int MinimumWidth = 760;
    private const int MinimumHeight = 560;
    private const float ServiceSwitchTravelDip = 24f;
    private const uint WmEraseBackground = 0x0014;
    private const int DcBrush = 18;
    private static readonly SubclassProc BackgroundProc = PaintWindowBackground;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int SwRestore = 9;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private static readonly IntPtr HwndTop = IntPtr.Zero;

    public Services.MeowBoxController Controller => App.Controller;

    private readonly Dictionary<string, Type> _pages = new()
    {
        ["battery"] = typeof(BatteryPage),
        ["keyboard"] = typeof(MappingsPage),
        ["touchpad"] = typeof(TouchpadPage),
        ["nfc"] = typeof(NfcPage),
        ["settings"] = typeof(SettingsPage)
    };

    private readonly Dictionary<string, (Button Button, TextBlock Label, Border Indicator)> _navItems;

    private AppWindow? _appWindow;
    private InputNonClientPointerSource? _nonClientInputSource;
    private IntPtr _windowHandle;
    private string _currentNavKey = "battery";
    private bool _micaSupported;
    private bool _isServiceSwitchPointerOver;
    private bool _isServiceSwitchPressed;
    private bool? _lastServiceSwitchThumbOn;
    private bool _isServicePulseRunning;

    public MainWindow()
    {
        InitializeComponent();

        _navItems = new(StringComparer.OrdinalIgnoreCase)
        {
            ["battery"] = (NavBatteryButton, NavBatteryLabel, NavBatteryIndicator),
            ["keyboard"] = (NavMappingsButton, NavMappingsLabel, NavMappingsIndicator),
            ["touchpad"] = (NavTouchpadButton, NavTouchpadLabel, NavTouchpadIndicator),
            ["nfc"] = (NavNfcButton, NavNfcLabel, NavNfcIndicator),
            ["settings"] = (NavSettingsButton, NavSettingsLabel, NavSettingsIndicator)
        };

        Controller.Initialize(this);
        ApplyLocalizedShellText();
        ConfigureBackdrop();
        ConfigureWindowChrome();
        ConfigureNavigation();

        Controller.PropertyChanged += OnControllerPropertyChanged;
        App.ThemeService.ResolvedThemeChanged += OnResolvedThemeChanged;
        RootGrid.ActualThemeChanged += OnRootActualThemeChanged;
        AppTitleBar.Loaded += OnTitleBarLoaded;
        AppTitleBar.SizeChanged += OnTitleBarLayoutChanged;
        TopNavBar.SizeChanged += OnTitleBarLayoutChanged;
        QuickServiceButton.SizeChanged += OnTitleBarLayoutChanged;
        SizeChanged += OnWindowSizeChanged;
        Closed += OnWindowClosed;
    }

    private static IntPtr PaintWindowBackground(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint color)
    {
        if (message == WmEraseBackground && GetClientRect(hwnd, out var rect))
        {
            var previous = SetDCBrushColor(wParam, (uint)color);
            var painted = FillRect(wParam, ref rect, GetStockObject(DcBrush));
            SetDCBrushColor(wParam, previous);
            if (painted != 0)
            {
                return 1;
            }
        }

        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    public void PresentToFront()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            Activate();
            ShowWindow(_windowHandle, SwRestore);
            _ = SetWindowPos(_windowHandle, HwndTop, 0, 0, 0, 0, SwpNoMove | SwpNoSize);
            _ = SetForegroundWindow(_windowHandle);
        }
        catch
        {
        }
    }

    private void ApplyLocalizedShellText()
    {
        Title = ResourceStringService.GetString("App.Title", "Meow Box");

        SetNavItemLabel("keyboard", ResourceStringService.GetString("MappingsItem.Content", "Keyboard"));
        SetNavItemLabel("touchpad", ResourceStringService.GetString("TouchpadItem.Content", "Touch"));
        SetNavItemLabel("battery", ResourceStringService.GetString("BatteryItem.Content", "Power"));
        SetNavItemLabel("nfc", ResourceStringService.GetString("NfcItem.Content", "NFC"));
        SetNavItemLabel("settings", ResourceStringService.GetString("SettingsItem.Content", "Settings"));

        var bannerText = ResourceStringService.GetString(
            "Shell.ServiceStoppedBanner",
            "Background service is not running. Click the status switch in the top right to start it.");
        ServiceStoppedBannerTextBlock.Text = bannerText;
        AutomationProperties.SetName(ServiceStoppedBanner, bannerText);

        LockServiceSwitchThumbWidth();
    }

    private void LockServiceSwitchThumbWidth()
    {
        var candidates = new[]
        {
            ResourceStringService.GetString("ServiceStatus.Running", "Service running"),
            ResourceStringService.GetString("ServiceStatus.Starting", "Service starting"),
            ResourceStringService.GetString("ServiceStatus.Stopping", "Service stopping"),
            ResourceStringService.GetString("ServiceStatus.Stopped", "Service stopped")
        };

        var maxTextWidth = 0d;
        foreach (var text in candidates)
        {
            var probe = new TextBlock
            {
                Text = text,
                FontSize = ServiceStatusTextBlock.FontSize
            };
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (probe.DesiredSize.Width > maxTextWidth)
            {
                maxTextWidth = probe.DesiredSize.Width;
            }
        }

        // LED (8) + spacing (6) + horizontal padding (20) + border (2) + optical buffer (2)
        ServiceSwitchThumb.Width = Math.Ceiling(maxTextWidth) + 38d;
    }

    private void SetNavItemLabel(string key, string label)
    {
        if (!_navItems.TryGetValue(key, out var item))
        {
            return;
        }

        item.Label.Text = label;
        AutomationProperties.SetName(item.Button, label);
    }

    private void ConfigureBackdrop()
    {
        try
        {
            if (MicaController.IsSupported())
            {
                SystemBackdrop = new MicaBackdrop();
                _micaSupported = true;
                return;
            }

            if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
                _micaSupported = true;
                return;
            }
        }
        catch
        {
        }

        _micaSupported = false;
        UpdateFallbackRootBackground();
    }

    private void ConfigureWindowChrome()
    {
        _windowHandle = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_windowHandle);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Changed += OnAppWindowChanged;

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = true;
            presenter.IsMinimizable = true;
            var minSize = GetWindowSizePixels(MinimumWidth, MinimumHeight);
            presenter.PreferredMinimumWidth = minSize.Width;
            presenter.PreferredMinimumHeight = minSize.Height;
        }

        var applicationIconPath = BuiltInAssetResolver.ResolveApplicationIconPath("app");
        if (!string.IsNullOrWhiteSpace(applicationIconPath))
        {
            _appWindow.SetIcon(applicationIconPath);
        }

        var titleBarIconPath = BuiltInAssetResolver.GetAssetsPath(BuiltInAssetResolver.AppIconsDirectoryName, "app.png");
        var iconImagePath = File.Exists(titleBarIconPath) ? titleBarIconPath : applicationIconPath;
        if (!string.IsNullOrWhiteSpace(iconImagePath))
        {
            AppIcon.Source = new BitmapImage { DecodePixelWidth = 64, UriSource = new Uri(iconImagePath) };
        }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            _appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }

        try
        {
            _nonClientInputSource = InputNonClientPointerSource.GetForWindowId(windowId);
        }
        catch
        {
            _nonClientInputSource = null;
        }

        _appWindow.Resize(GetWindowSizePixels(InitialWidth, InitialHeight));

        ApplyTitleBarTheme(RootGrid.RequestedTheme == ElementTheme.Default ? RootGrid.ActualTheme : RootGrid.RequestedTheme);
        UpdateServiceIndicator();
        UpdateQuickServiceButton();
        UpdateServiceStoppedBannerVisibility();
        UpdateTitleBarMetricsAndPassthrough();
    }

    private void ConfigureNavigation()
    {
        Navigate("battery");
    }

    private void OnNavButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
        {
            Navigate(key);
        }
    }

    private void Navigate(string key)
    {
        if (!_pages.TryGetValue(key, out var pageType))
        {
            return;
        }

        if (ContentFrame.CurrentSourcePageType == pageType)
        {
            return;
        }

        Controller.SetTouchpadMonitoringActive(string.Equals(key, "touchpad", StringComparison.OrdinalIgnoreCase));
        var previous = TopNavBar.Children.IndexOf(_navItems[_currentNavKey].Button);
        var next = TopNavBar.Children.IndexOf(_navItems[key].Button);
        NavigationTransitionInfo transition = ContentFrame.Content is null
            ? new SuppressNavigationTransitionInfo()
            : new SlideNavigationTransitionInfo
            {
                Effect = next > previous
                    ? SlideNavigationTransitionEffect.FromRight
                    : SlideNavigationTransitionEffect.FromLeft
            };
        ContentFrame.Navigate(pageType, null, transition);
        _currentNavKey = key;
        UpdateNavSelectionVisuals(key);
        UpdateServiceStoppedBannerVisibility();
    }

    private void UpdateNavSelectionVisuals(string activeKey)
    {
        var theme = ThemeResourceHelper.ResolveTheme(RootGrid);
        var activeBg = ThemeResourceHelper.GetBrush(theme, "AppAccentTintSubtleColor");
        var activeBorder = ThemeResourceHelper.GetBrush(theme, "AppAccentBorderSubtleColor");
        var activeFg = ThemeResourceHelper.GetBrush(theme, "AppTextPrimaryColor");
        var inactiveFg = ThemeResourceHelper.GetBrush(theme, "AppTextSecondaryColor");
        var transparent = new SolidColorBrush(Colors.Transparent);

        foreach (var (key, item) in _navItems)
        {
            var isSelected = string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase);
            item.Button.Background = isSelected ? activeBg : transparent;
            item.Button.BorderBrush = isSelected ? activeBorder : transparent;
            item.Button.Foreground = isSelected ? activeFg : inactiveFg;
            item.Indicator.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnResolvedThemeChanged(object? sender, ElementTheme theme)
    {
        DispatcherQueue.TryEnqueue(() => ApplyTitleBarTheme(theme));
    }

    private void OnRootActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyTitleBarTheme(sender.ActualTheme);
    }

    private void ApplyTitleBarTheme(ElementTheme theme)
    {
        var resolvedTheme = theme == ElementTheme.Default ? ThemeResourceHelper.ResolveTheme(RootGrid) : theme;
        var isDark = resolvedTheme == ElementTheme.Dark;
        var baseBg = ThemeResourceHelper.GetColor(resolvedTheme, "AppBackgroundColor");
        var colorRef = ((uint)baseBg.B << 16) | ((uint)baseBg.G << 8) | baseBg.R;
        // Match the HWND erase color to the XAML surface before DWM presents its first frame (COLORREF).
        _ = SetWindowSubclass(_windowHandle, BackgroundProc, 1, colorRef);

        if (_micaSupported)
        {
            RootGrid.Background = ThemeResourceHelper.GetBrush(resolvedTheme, "AppWindowMicaOverlayColor");
        }
        else
        {
            UpdateFallbackRootBackground();
        }

        UpdateNavSelectionVisuals(_currentNavKey);
        UpdateServiceIndicator();
        UpdateServiceSwitchSurface(resolvedTheme);

        if (_windowHandle != IntPtr.Zero && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            try
            {
                var dark = isDark ? 1 : 0;
                _ = DwmSetWindowAttribute(_windowHandle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            }
            catch
            {
            }
        }

        if (_appWindow is null || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var titleBar = _appWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = ThemeResourceHelper.GetColor(resolvedTheme, "AppTitleBarButtonForegroundColor");
        titleBar.ButtonHoverForegroundColor = ThemeResourceHelper.GetColor(resolvedTheme, "AppTitleBarButtonHoverForegroundColor");
        titleBar.ButtonHoverBackgroundColor = ThemeResourceHelper.GetColor(resolvedTheme, "AppTitleBarButtonHoverBackgroundColor");
        titleBar.ButtonPressedForegroundColor = ThemeResourceHelper.GetColor(resolvedTheme, "AppTitleBarButtonPressedForegroundColor");
        titleBar.ButtonPressedBackgroundColor = ThemeResourceHelper.GetColor(resolvedTheme, "AppTitleBarButtonPressedBackgroundColor");
        titleBar.ButtonInactiveForegroundColor = ThemeResourceHelper.GetColor(resolvedTheme, "AppTitleBarButtonInactiveForegroundColor");
    }

    private void UpdateFallbackRootBackground()
    {
        var theme = ThemeResourceHelper.ResolveTheme(RootGrid);
        RootGrid.Background = ThemeResourceHelper.GetBrush(theme, "AppBackgroundColor");
    }

    private void OnTitleBarLoaded(object sender, RoutedEventArgs e)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(ServiceSwitchThumb, true);
        LockServiceSwitchThumbWidth();
        UpdateServiceSwitchThumbPosition(forceSnap: true);
        UpdateTitleBarMetricsAndPassthrough();
    }

    private void OnTitleBarLayoutChanged(object sender, RoutedEventArgs e)
    {
        UpdateTitleBarMetricsAndPassthrough();
    }

    private void OnWindowSizeChanged(object sender, WindowSizeChangedEventArgs args)
    {
        UpdateTitleBarMetricsAndPassthrough();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPresenterChange)
        {
            DispatcherQueue.TryEnqueue(UpdateTitleBarMetricsAndPassthrough);
        }
    }

    private void UpdateTitleBarMetricsAndPassthrough()
    {
        if (_appWindow is null || RootGrid.XamlRoot is null)
        {
            return;
        }

        var scale = RootGrid.XamlRoot.RasterizationScale;
        if (scale <= 0)
        {
            return;
        }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var leftInsetDip = _appWindow.TitleBar.LeftInset / scale;
            var rightInsetDip = _appWindow.TitleBar.RightInset > 0
                ? _appWindow.TitleBar.RightInset / scale
                : 138d;

            LeftInsetColumn.Width = new GridLength(Math.Max(0, leftInsetDip));
            RightInsetColumn.Width = new GridLength(Math.Max(138d, rightInsetDip));
        }

        if (_nonClientInputSource is null)
        {
            return;
        }

        var passthroughRects = new List<RectInt32>(2);
        TryAddPassthroughRect(TopNavBar, scale, passthroughRects);
        TryAddPassthroughRect(QuickServiceButton, scale, passthroughRects);

        try
        {
            _nonClientInputSource.SetRegionRects(NonClientRegionKind.Passthrough, passthroughRects.ToArray());
        }
        catch
        {
        }
    }

    private static void TryAddPassthroughRect(FrameworkElement element, double scale, List<RectInt32> target)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return;
        }

        try
        {
            var transform = element.TransformToVisual(null);
            var origin = transform.TransformPoint(new Point(0, 0));
            var x = (int)Math.Floor(origin.X * scale);
            var y = (int)Math.Floor(origin.Y * scale);
            var width = (int)Math.Ceiling(element.ActualWidth * scale);
            var height = (int)Math.Ceiling(element.ActualHeight * scale);
            if (width > 0 && height > 0)
            {
                target.Add(new RectInt32(x, y, width, height));
            }
        }
        catch
        {
        }
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Services.MeowBoxController.ServiceState) or nameof(Services.MeowBoxController.ServiceRunning))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateServiceIndicator();
                UpdateQuickServiceButton();
                UpdateServiceStoppedBannerVisibility();
                UpdateTitleBarMetricsAndPassthrough();
            });
        }
    }

    private string GetServiceStatusText() => Controller.ServiceState switch
    {
        WorkerServiceState.Running => ResourceStringService.GetString("ServiceStatus.Running", "Service running"),
        WorkerServiceState.Starting => ResourceStringService.GetString("ServiceStatus.Starting", "Service starting"),
        WorkerServiceState.Stopping => ResourceStringService.GetString("ServiceStatus.Stopping", "Service stopping"),
        WorkerServiceState.UnexpectedlyStopped => ResourceStringService.GetString("ServiceStatus.WorkerStopped", "Background worker stopped"),
        _ => ResourceStringService.GetString("ServiceStatus.Stopped", "Service stopped")
    };

    private string GetServiceDisplayStatusText() => Controller.ServiceState switch
    {
        WorkerServiceState.Running => ResourceStringService.GetString("ServiceStatus.Running", "Service running"),
        WorkerServiceState.Starting => ResourceStringService.GetString("ServiceStatus.Starting", "Service starting"),
        WorkerServiceState.Stopping => ResourceStringService.GetString("ServiceStatus.Stopping", "Service stopping"),
        _ => ResourceStringService.GetString("ServiceStatus.Stopped", "Service stopped")
    };

    private void UpdateServiceIndicator()
    {
        var statusText = GetServiceStatusText();
        ServiceStatusTextBlock.Text = GetServiceDisplayStatusText();
        AutomationProperties.SetName(ServiceStatusBadge, statusText);

        var theme = ThemeResourceHelper.ResolveTheme(RootGrid);
        var semanticKey = Controller.ServiceState switch
        {
            WorkerServiceState.Running => "SemanticSuccessColor",
            WorkerServiceState.Starting or WorkerServiceState.Stopping => "SemanticWarningColor",
            _ => "SemanticDangerColor"
        };
        var semanticColor = ThemeResourceHelper.GetColor(theme, semanticKey);

        ServiceStatusGlow.Fill = new SolidColorBrush(ThemeResourceHelper.WithAlpha(semanticColor, 56));
        ServiceStatusHalo.Fill = new SolidColorBrush(ThemeResourceHelper.WithAlpha(semanticColor, 144));
        ServiceStatusCore.Fill = new SolidColorBrush(semanticColor);

        UpdateServiceSwitchSurface(theme);
        UpdateServiceSwitchThumbPosition();
        UpdateServiceStatusPulse();
    }

    private void UpdateServiceStatusPulse()
    {
        var isTransitioning = Controller.ServiceState is WorkerServiceState.Starting or WorkerServiceState.Stopping;
        var visual = ElementCompositionPreview.GetElementVisual(ServiceStatusBadge);
        if (!isTransitioning)
        {
            if (_isServicePulseRunning)
            {
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
                _isServicePulseRunning = false;
            }
            return;
        }

        if (_isServicePulseRunning)
        {
            return;
        }

        _isServicePulseRunning = true;
        var compositor = visual.Compositor;
        var pulse = compositor.CreateScalarKeyFrameAnimation();
        pulse.Duration = TimeSpan.FromMilliseconds(900);
        pulse.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
        pulse.InsertKeyFrame(0f, 1f);
        pulse.InsertKeyFrame(0.5f, 0.35f);
        pulse.InsertKeyFrame(1f, 1f);
        visual.StartAnimation("Opacity", pulse);
    }

    private void UpdateServiceSwitchSurface(ElementTheme theme)
    {
        var isDark = theme == ElementTheme.Dark;
        var isRunning = Controller.ServiceState is WorkerServiceState.Running or WorkerServiceState.Starting;

        ServiceSwitchTrack.Background = new SolidColorBrush(isDark
            ? Windows.UI.Color.FromArgb(0x74, 0x08, 0x0C, 0x12)
            : Windows.UI.Color.FromArgb(0x14, 0x26, 0x20, 0x19));
        ServiceSwitchTrack.BorderBrush = ThemeResourceHelper.GetBrush(
            theme,
            _isServiceSwitchPointerOver ? "AppStrokePointerOverColor" : "AppDividerColor");

        var thumbFill = isDark
            ? (_isServiceSwitchPressed
                ? Windows.UI.Color.FromArgb(0xFF, 0x20, 0x2B, 0x3A)
                : _isServiceSwitchPointerOver
                    ? Windows.UI.Color.FromArgb(0xFF, 0x2D, 0x3B, 0x4F)
                    : Windows.UI.Color.FromArgb(0xFF, 0x25, 0x31, 0x42))
            : (_isServiceSwitchPressed
                ? Windows.UI.Color.FromArgb(0xFF, 0xF2, 0xEC, 0xE1)
                : _isServiceSwitchPointerOver
                    ? Windows.UI.Color.FromArgb(0xFF, 0xFD, 0xFC, 0xF9)
                    : Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        ServiceSwitchThumb.Background = new SolidColorBrush(thumbFill);
        ServiceSwitchThumb.BorderBrush = new SolidColorBrush(isDark
            ? Windows.UI.Color.FromArgb(0x2A, 0xF0, 0xF7, 0xFF)
            : Windows.UI.Color.FromArgb(0x28, 0x26, 0x20, 0x19));
        ServiceStatusTextBlock.Foreground = ThemeResourceHelper.GetBrush(
            theme,
            isRunning ? "AppTextPrimaryColor" : "AppTextSecondaryColor");
    }

    private void UpdateServiceSwitchThumbPosition(bool forceSnap = false)
    {
        var isOn = Controller.ServiceState is WorkerServiceState.Running or WorkerServiceState.Starting;
        var targetX = isOn ? ServiceSwitchTravelDip : 0f;

        ElementCompositionPreview.SetIsTranslationEnabled(ServiceSwitchThumb, true);
        var visual = ElementCompositionPreview.GetElementVisual(ServiceSwitchThumb);
        var target = new Vector3(targetX, 0f, 0f);

        if (forceSnap || _lastServiceSwitchThumbOn is null)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", target);
            _lastServiceSwitchThumbOn = isOn;
            return;
        }

        if (_lastServiceSwitchThumbOn == isOn)
        {
            // Keep any in-progress glide running smoothly across Starting->Running / Stopping->Stopped.
            return;
        }

        var startX = _lastServiceSwitchThumbOn.Value ? ServiceSwitchTravelDip : 0f;
        _lastServiceSwitchThumbOn = isOn;

        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.Duration = TimeSpan.FromMilliseconds(240);
        slide.InsertKeyFrame(0f, new Vector3(startX, 0f, 0f));
        slide.InsertKeyFrame(1f, target, ease);
        visual.StartAnimation("Translation", slide);
    }

    private void OnQuickServiceButtonPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isServiceSwitchPointerOver = true;
        UpdateServiceSwitchSurface(ThemeResourceHelper.ResolveTheme(RootGrid));
    }

    private void OnQuickServiceButtonPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isServiceSwitchPointerOver = false;
        _isServiceSwitchPressed = false;
        UpdateServiceSwitchSurface(ThemeResourceHelper.ResolveTheme(RootGrid));
    }

    private void OnQuickServiceButtonPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isServiceSwitchPressed = true;
        UpdateServiceSwitchSurface(ThemeResourceHelper.ResolveTheme(RootGrid));
    }

    private void OnQuickServiceButtonPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _isServiceSwitchPressed = false;
        UpdateServiceSwitchSurface(ThemeResourceHelper.ResolveTheme(RootGrid));
    }

    private void UpdateServiceStoppedBannerVisibility()
    {
        var showBanner = !Controller.ServiceRunning;
        ServiceStoppedBanner.Visibility = showBanner ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateQuickServiceButton()
    {
        var actionText = Controller.ServiceState switch
        {
            WorkerServiceState.Running => ResourceStringService.GetString("QuickService.Stop", "Stop service"),
            WorkerServiceState.Starting => ResourceStringService.GetString("QuickService.Starting", "Starting..."),
            WorkerServiceState.Stopping => ResourceStringService.GetString("QuickService.Stopping", "Stopping..."),
            _ => ResourceStringService.GetString("QuickService.Start", "Start service")
        };

        AutomationProperties.SetName(QuickServiceButton, actionText);
        ToolTipService.SetToolTip(QuickServiceButton, $"{GetServiceStatusText()} · {actionText}");
        var isTransitioning = Controller.ServiceState is WorkerServiceState.Starting or WorkerServiceState.Stopping;
        QuickServiceButton.IsEnabled = !isTransitioning;
        ServiceSwitchTrack.Opacity = isTransitioning ? 0.65 : 1.0;
    }

    private async void OnQuickServiceButtonClick(object sender, RoutedEventArgs e)
    {
        if (Controller.ServiceState is WorkerServiceState.Starting or WorkerServiceState.Stopping)
        {
            return;
        }

        QuickServiceButton.IsEnabled = false;
        try
        {
            if (Controller.ServiceRunning)
            {
                await Controller.StopWorkerServiceAsync();
            }
            else
            {
                await Controller.StartWorkerServiceAsync();
            }
        }
        finally
        {
            UpdateServiceIndicator();
            UpdateQuickServiceButton();
            UpdateServiceStoppedBannerVisibility();
            UpdateTitleBarMetricsAndPassthrough();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _ = RemoveWindowSubclass(_windowHandle, BackgroundProc, 1);
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        App.ThemeService.ResolvedThemeChanged -= OnResolvedThemeChanged;
        RootGrid.ActualThemeChanged -= OnRootActualThemeChanged;
        if (_appWindow is not null)
        {
            _appWindow.Changed -= OnAppWindowChanged;
        }

        App.Controller.FlushPendingSaves();
        App.Controller.Dispose();
    }

    private SizeInt32 GetWindowSizePixels(int width, int height)
    {
        var dpi = GetDpiForWindow(_windowHandle);
        return new SizeInt32(
            MulDiv(width, dpi, 96),
            MulDiv(height, dpi, 96));
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern int GetDpiForWindow(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    private static extern int MulDiv(int number, int numerator, int denominator);

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc callback, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc callback, nuint id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref NativeRect rect, IntPtr brush);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);

    [DllImport("gdi32.dll")]
    private static extern uint SetDCBrushColor(IntPtr hdc, uint color);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);
}
