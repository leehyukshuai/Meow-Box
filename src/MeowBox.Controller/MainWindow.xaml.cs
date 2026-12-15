using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using MeowBox.Controller.Services;
using MeowBox.Controller.Views;
using MeowBox.Core.Services;
using WinRT.Interop;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace MeowBox.Controller;

public sealed partial class MainWindow : Window
{
    private const int InitialWidth = 1020;
    private const int InitialHeight = 720;
    private const int MinimumWidth = 760;
    private const int MinimumHeight = 560;
    private const double CompactStatusThresholdDip = 940d;
    private const int GwlWndProc = -4;
    private const int WmGetMinMaxInfo = 0x0024;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int SwRestore = 9;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private static readonly IntPtr HwndTop = IntPtr.Zero;

    public Services.MeowBoxController Controller => App.Controller;

    private readonly Dictionary<string, Type> _pages = new()
    {
        ["keyboard"] = typeof(MappingsPage),
        ["touchpad"] = typeof(TouchpadPage),
        ["battery"] = typeof(BatteryPage),
        ["nfc"] = typeof(NfcPage),
        ["settings"] = typeof(SettingsPage)
    };

    private readonly Dictionary<string, (Button Button, TextBlock Label, Border Indicator)> _navItems;

    private AppWindow? _appWindow;
    private InputNonClientPointerSource? _nonClientInputSource;
    private IntPtr _windowHandle;
    private IntPtr _previousWndProc;
    private WindowProcDelegate? _windowProcDelegate;
    private string _currentNavKey = "keyboard";
    private bool _micaSupported;

    public MainWindow()
    {
        InitializeComponent();

        _navItems = new(StringComparer.OrdinalIgnoreCase)
        {
            ["keyboard"] = (NavMappingsButton, NavMappingsLabel, NavMappingsIndicator),
            ["touchpad"] = (NavTouchpadButton, NavTouchpadLabel, NavTouchpadIndicator),
            ["battery"] = (NavBatteryButton, NavBatteryLabel, NavBatteryIndicator),
            ["nfc"] = (NavNfcButton, NavNfcLabel, NavNfcIndicator),
            ["settings"] = (NavSettingsButton, NavSettingsLabel, NavSettingsIndicator)
        };

        ApplyLocalizedShellText();
        ConfigureBackdrop();
        ConfigureWindowChrome();
        ConfigureNavigation();

        Controller.PropertyChanged += OnControllerPropertyChanged;
        App.ThemeService.ResolvedThemeChanged += OnResolvedThemeChanged;
        RootGrid.ActualThemeChanged += OnRootActualThemeChanged;
        AppTitleBar.Loaded += OnTitleBarLayoutChanged;
        AppTitleBar.SizeChanged += OnTitleBarLayoutChanged;
        TopNavBar.SizeChanged += OnTitleBarLayoutChanged;
        ServiceControlsPanel.SizeChanged += OnTitleBarLayoutChanged;
        SizeChanged += OnWindowSizeChanged;
        Closed += OnWindowClosed;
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
            _ = SetFocus(_windowHandle);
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
            if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
                _micaSupported = true;
                RootGrid.Background = new SolidColorBrush(Colors.Transparent);
                return;
            }

            if (MicaController.IsSupported())
            {
                SystemBackdrop = new MicaBackdrop();
                _micaSupported = true;
                RootGrid.Background = new SolidColorBrush(Colors.Transparent);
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

        InstallWindowProc();
        _appWindow.Resize(GetWindowSizePixels(InitialWidth, InitialHeight));

        ApplyTitleBarTheme(RootGrid.ActualTheme);
        UpdateServiceIndicator();
        UpdateQuickServiceButton();
        UpdateTitleBarMetricsAndPassthrough();
    }

    private void ConfigureNavigation()
    {
        Navigate("keyboard");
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
    }

    private void UpdateNavSelectionVisuals(string activeKey)
    {
        var isDark = RootGrid.ActualTheme == ElementTheme.Dark;
        var activeBg = new SolidColorBrush(isDark
            ? Color.FromArgb(36, 152, 206, 255)
            : Color.FromArgb(172, 255, 255, 255));
        var activeBorder = new SolidColorBrush(isDark
            ? Color.FromArgb(46, 224, 242, 255)
            : Color.FromArgb(42, 35, 77, 124));
        var transparent = new SolidColorBrush(Colors.Transparent);

        foreach (var (key, item) in _navItems)
        {
            var isSelected = string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase);
            item.Button.Background = isSelected ? activeBg : transparent;
            item.Button.BorderBrush = isSelected ? activeBorder : transparent;
            item.Label.FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal;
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
        var isDark = theme == ElementTheme.Dark;

        if (!_micaSupported)
        {
            UpdateFallbackRootBackground();
        }

        UpdateNavSelectionVisuals(_currentNavKey);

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

        if (isDark)
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 243, 246, 250);
            titleBar.ButtonHoverForegroundColor = Colors.White;
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(24, 255, 255, 255);
            titleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 214, 220, 228);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(16, 255, 255, 255);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 138, 146, 160);
        }
        else
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 34, 38, 45);
            titleBar.ButtonHoverForegroundColor = Colors.Black;
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(18, 0, 0, 0);
            titleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 68, 74, 84);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(12, 0, 0, 0);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 134, 140, 150);
        }
    }

    private void UpdateFallbackRootBackground()
    {
        if (Application.Current.Resources.TryGetValue("ApplicationPageBackgroundThemeBrush", out var brushObj) &&
            brushObj is Brush brush)
        {
            RootGrid.Background = brush;
        }
    }

    private void OnTitleBarLayoutChanged(object sender, RoutedEventArgs e)
    {
        UpdateTitleBarMetricsAndPassthrough();
    }

    private void OnWindowSizeChanged(object sender, WindowSizeChangedEventArgs args)
    {
        UpdateResponsiveTitleBarChrome(args.Size.Width);
        UpdateTitleBarMetricsAndPassthrough();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPresenterChange)
        {
            DispatcherQueue.TryEnqueue(UpdateTitleBarMetricsAndPassthrough);
        }
    }

    private void UpdateResponsiveTitleBarChrome(double windowWidthDip)
    {
        if (windowWidthDip <= 0)
        {
            return;
        }

        ServiceStatusTextBlock.Visibility = windowWidthDip < CompactStatusThresholdDip
            ? Visibility.Collapsed
            : Visibility.Visible;
        QuickServiceButtonTextBlock.Visibility = windowWidthDip < 840d
            ? Visibility.Collapsed
            : Visibility.Visible;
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

        if (AppTitleBar.ActualWidth > 0)
        {
            UpdateResponsiveTitleBarChrome(AppTitleBar.ActualWidth);
        }

        if (_nonClientInputSource is null)
        {
            return;
        }

        var passthroughRects = new List<RectInt32>(2);
        TryAddPassthroughRect(TopNavBar, scale, passthroughRects);
        TryAddPassthroughRect(ServiceControlsPanel, scale, passthroughRects);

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

    private void InstallWindowProc()
    {
        _windowProcDelegate = WindowProc;
        var functionPointer = Marshal.GetFunctionPointerForDelegate(_windowProcDelegate);
        _previousWndProc = SetWindowLongPtr(_windowHandle, GwlWndProc, functionPointer);
    }

    private void RestoreWindowProc()
    {
        if (_previousWndProc != IntPtr.Zero && _windowHandle != IntPtr.Zero)
        {
            SetWindowLongPtr(_windowHandle, GwlWndProc, _previousWndProc);
            _previousWndProc = IntPtr.Zero;
        }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmGetMinMaxInfo)
        {
            var minMaxInfo = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            var dpi = GetDpiForWindow(hWnd);
            minMaxInfo.ptMinTrackSize.x = MulDiv(MinimumWidth, dpi, 96);
            minMaxInfo.ptMinTrackSize.y = MulDiv(MinimumHeight, dpi, 96);
            Marshal.StructureToPtr(minMaxInfo, lParam, true);
            return IntPtr.Zero;
        }

        return CallWindowProc(_previousWndProc, hWnd, message, wParam, lParam);
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Services.MeowBoxController.ServiceState) or nameof(Services.MeowBoxController.ServiceRunning))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateServiceIndicator();
                UpdateQuickServiceButton();
                UpdateTitleBarMetricsAndPassthrough();
            });
        }
    }

    private void UpdateServiceIndicator()
    {
        var statusText = Controller.ServiceState switch
        {
            WorkerServiceState.Running => ResourceStringService.GetString("ServiceStatus.Running", "Service running"),
            WorkerServiceState.Starting => ResourceStringService.GetString("ServiceStatus.Starting", "Service starting"),
            WorkerServiceState.Stopping => ResourceStringService.GetString("ServiceStatus.Stopping", "Service stopping"),
            WorkerServiceState.UnexpectedlyStopped => ResourceStringService.GetString("ServiceStatus.WorkerStopped", "Background worker stopped"),
            _ => ResourceStringService.GetString("ServiceStatus.Stopped", "Service stopped")
        };

        ServiceStatusTextBlock.Text = statusText;
        ToolTipService.SetToolTip(ServiceStatusBadge, statusText);

        ServiceStatusBadge.Background = (Brush)Application.Current.Resources[
            Controller.ServiceState == WorkerServiceState.Running ? "ShellAccentSoftBrush" : "ControlFillColorDefaultBrush"];

        var glowColor = Controller.ServiceState switch
        {
            WorkerServiceState.Running => ColorHelper.FromArgb(52, 41, 192, 146),
            WorkerServiceState.Starting or WorkerServiceState.Stopping => ColorHelper.FromArgb(96, 255, 192, 82),
            _ => ColorHelper.FromArgb(96, 255, 111, 97)
        };

        var haloColor = Controller.ServiceState switch
        {
            WorkerServiceState.Running => ColorHelper.FromArgb(255, 17, 137, 99),
            WorkerServiceState.Starting or WorkerServiceState.Stopping => ColorHelper.FromArgb(255, 191, 132, 42),
            _ => ColorHelper.FromArgb(255, 144, 54, 48)
        };

        var coreColor = Controller.ServiceState switch
        {
            WorkerServiceState.Running => ColorHelper.FromArgb(255, 99, 236, 183),
            WorkerServiceState.Starting or WorkerServiceState.Stopping => ColorHelper.FromArgb(255, 255, 214, 120),
            _ => ColorHelper.FromArgb(255, 255, 138, 124)
        };

        ServiceStatusGlow.Fill = new SolidColorBrush(glowColor);
        ServiceStatusHalo.Fill = new SolidColorBrush(haloColor);
        ServiceStatusCore.Fill = new SolidColorBrush(coreColor);
    }

    private void UpdateQuickServiceButton()
    {
        QuickServiceButtonTextBlock.Text = Controller.ServiceState switch
        {
            WorkerServiceState.Running => ResourceStringService.GetString("QuickService.Stop", "Stop service"),
            WorkerServiceState.Starting => ResourceStringService.GetString("QuickService.Starting", "Starting..."),
            WorkerServiceState.Stopping => ResourceStringService.GetString("QuickService.Stopping", "Stopping..."),
            _ => ResourceStringService.GetString("QuickService.Start", "Start service")
        };

        QuickServiceButtonIcon.Glyph = Controller.ServiceState is WorkerServiceState.Running or WorkerServiceState.Stopping
            ? "\uE71A"
            : "\uE768";

        AutomationProperties.SetName(QuickServiceButton, QuickServiceButtonTextBlock.Text);
        ToolTipService.SetToolTip(QuickServiceButton, QuickServiceButtonTextBlock.Text);
        QuickServiceButton.IsEnabled = Controller.ServiceState is not WorkerServiceState.Starting and not WorkerServiceState.Stopping;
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
            UpdateTitleBarMetricsAndPassthrough();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        App.ThemeService.ResolvedThemeChanged -= OnResolvedThemeChanged;
        RootGrid.ActualThemeChanged -= OnRootActualThemeChanged;
        if (_appWindow is not null)
        {
            _appWindow.Changed -= OnAppWindowChanged;
        }

        RestoreWindowProc();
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

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    private delegate IntPtr WindowProcDelegate(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr newProc);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallWindowProc(IntPtr prevWndFunc, IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetDpiForWindow(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    private static extern int MulDiv(int number, int numerator, int denominator);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);
}
