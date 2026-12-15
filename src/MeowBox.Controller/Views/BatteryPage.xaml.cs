using System.ComponentModel;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MeowBox.Controller.Services;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Controller.Views;

public sealed partial class BatteryPage : Page
{
    private static readonly Windows.UI.Color EnergySaverAccent = ColorHelper.FromArgb(255, 68, 178, 134);
    private const double CompactOverviewThresholdDip = 600d;
    private const string PerformanceCatLightFill = "#4F463E";
    private const string PerformanceCatDarkFill = "#D8E0EA";
    private const double PerformanceCatLightOpacity = 0.24;
    private const double PerformanceCatDarkOpacity = 0.42;
    private const int PowerStatusRefreshIntervalSeconds = 15;
    private const int PowerChangeWorkerSyncDebounceMs = 450;

    private bool _isLoading;
    private bool _isActive;
    private bool _isApplyingChargeLimit;
    private int? _requestedChargeLimitPercent;
    private CancellationTokenSource? _pageLifetimeCts;
    private CancellationTokenSource? _powerSyncDebounceCts;
    private IDisposable? _powerStatusSubscription;
    private DispatcherQueueTimer? _powerRefreshTimer;

    private Button[] _batterySaverPillButtons = Array.Empty<Button>();
    private Button[] _chargeLimitPillButtons = Array.Empty<Button>();

    public MeowBoxController Controller => App.Controller;

    public BatteryPage()
    {
        InitializeComponent();
        _batterySaverPillButtons = new[]
        {
            BatterySaverPillNever,
            BatterySaverPill20,
            BatterySaverPill30,
            BatterySaverPill40,
            BatterySaverPill50,
            BatterySaverPill60,
            BatterySaverPillAlways
        };
        _chargeLimitPillButtons = new[]
        {
            ChargeLimitPill60,
            ChargeLimitPill70,
            ChargeLimitPill80,
            ChargeLimitPill90,
            ChargeLimitPill100
        };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnPageSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isActive = true;
        _pageLifetimeCts?.Cancel();
        _pageLifetimeCts?.Dispose();
        _pageLifetimeCts = new CancellationTokenSource();

        Controller.PropertyChanged += OnControllerPropertyChanged;
        ActualThemeChanged += OnActualThemeChanged;

        ApplyStaticLabels();
        UpdateOverviewLayout(ActualWidth);
        UpdatePerformanceCatArtSources();
        Controller.RefreshLocalPowerStatus();
        StartPowerStatusMonitoring();
        SyncState();
        _ = InitializeBatteryControlsAsync(_pageLifetimeCts.Token);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isActive = false;
        StopPowerStatusMonitoring();
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        ActualThemeChanged -= OnActualThemeChanged;

        _pageLifetimeCts?.Cancel();
        _pageLifetimeCts?.Dispose();
        _pageLifetimeCts = null;
    }

    private void StartPowerStatusMonitoring()
    {
        StopPowerStatusMonitoring();

        // Kernel event-driven AC/DC & battery % notifications via PowerSettingRegisterNotification (0% idle CPU).
        _powerStatusSubscription = Controller.SubscribePowerStatusChanges(OnSystemPowerStatusChanged);

        // Low-frequency visible-only safety refresh while BatteryPage is open; stopped immediately on Unloaded.
        _powerRefreshTimer = DispatcherQueue.CreateTimer();
        _powerRefreshTimer.Interval = TimeSpan.FromSeconds(PowerStatusRefreshIntervalSeconds);
        _powerRefreshTimer.Tick += (_, _) =>
        {
            if (_isActive)
            {
                Controller.RefreshLocalPowerStatus();
            }
        };
        _powerRefreshTimer.Start();
    }

    private void StopPowerStatusMonitoring()
    {
        _powerStatusSubscription?.Dispose();
        _powerStatusSubscription = null;

        if (_powerRefreshTimer is not null)
        {
            _powerRefreshTimer.Stop();
            _powerRefreshTimer = null;
        }

        _powerSyncDebounceCts?.Cancel();
        _powerSyncDebounceCts?.Dispose();
        _powerSyncDebounceCts = null;
    }

    private void OnSystemPowerStatusChanged()
    {
        if (!_isActive)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isActive)
            {
                return;
            }

            // Immediately reflect AC/DC adapter plug/unplug and battery % from Win32 GetSystemPowerStatus.
            Controller.RefreshLocalPowerStatus();
            ScheduleSilentWorkerBatteryRefresh();
        });
    }

    private void ScheduleSilentWorkerBatteryRefresh()
    {
        if (!_isActive || !Controller.ServiceRunning || !Controller.WorkerElevated)
        {
            return;
        }

        _powerSyncDebounceCts?.Cancel();
        _powerSyncDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _powerSyncDebounceCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PowerChangeWorkerSyncDebounceMs, token);
                if (!token.IsCancellationRequested && _isActive)
                {
                    await Controller.RefreshBatteryControlStateSilentlyAsync();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateOverviewLayout(e.NewSize.Width);
    }

    private void UpdateOverviewLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var compact = width < CompactOverviewThresholdDip;
        if (compact)
        {
            // 2x2 centered layout for ultra-narrow windows (< 600 DIP)
            PowerOverviewGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            PowerOverviewGrid.ColumnDefinitions[1].Width = GridLength.Auto;
            PowerOverviewGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            PowerOverviewGrid.ColumnDefinitions[3].Width = new GridLength(0);
            PowerOverviewGrid.ColumnDefinitions[4].Width = new GridLength(0);
            PowerOverviewGrid.ColumnDefinitions[5].Width = new GridLength(0);
            PowerOverviewGrid.ColumnDefinitions[6].Width = new GridLength(0);

            OverviewDivider1.Visibility = Visibility.Visible;
            OverviewDivider2.Visibility = Visibility.Collapsed;
            OverviewDivider3.Visibility = Visibility.Collapsed;

            Grid.SetRow(OverviewPowerSourceCell, 0);
            Grid.SetColumn(OverviewPowerSourceCell, 0);
            Grid.SetRow(OverviewBatteryLevelCell, 0);
            Grid.SetColumn(OverviewBatteryLevelCell, 2);
            Grid.SetRow(OverviewBatteryHealthCell, 1);
            Grid.SetColumn(OverviewBatteryHealthCell, 0);
            Grid.SetRow(OverviewChargeLimitCell, 1);
            Grid.SetColumn(OverviewChargeLimitCell, 2);
        }
        else
        {
            // Strictly even 4-column distribution with centered cells and balanced dividers
            PowerOverviewGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            PowerOverviewGrid.ColumnDefinitions[1].Width = GridLength.Auto;
            PowerOverviewGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            PowerOverviewGrid.ColumnDefinitions[3].Width = GridLength.Auto;
            PowerOverviewGrid.ColumnDefinitions[4].Width = new GridLength(1, GridUnitType.Star);
            PowerOverviewGrid.ColumnDefinitions[5].Width = GridLength.Auto;
            PowerOverviewGrid.ColumnDefinitions[6].Width = new GridLength(1, GridUnitType.Star);

            OverviewDivider1.Visibility = Visibility.Visible;
            OverviewDivider2.Visibility = Visibility.Visible;
            OverviewDivider3.Visibility = Visibility.Visible;

            Grid.SetRow(OverviewPowerSourceCell, 0);
            Grid.SetColumn(OverviewPowerSourceCell, 0);
            Grid.SetRow(OverviewBatteryLevelCell, 0);
            Grid.SetColumn(OverviewBatteryLevelCell, 2);
            Grid.SetRow(OverviewBatteryHealthCell, 0);
            Grid.SetColumn(OverviewBatteryHealthCell, 4);
            Grid.SetRow(OverviewChargeLimitCell, 0);
            Grid.SetColumn(OverviewChargeLimitCell, 6);
        }
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MeowBoxController.BatteryControlBusy) or
            nameof(MeowBoxController.BatteryControlStatusMessage) or
            nameof(MeowBoxController.BatteryControlSupported) or
            nameof(MeowBoxController.BatteryStateKnown) or
            nameof(MeowBoxController.SyncWindowsEnergySaver) or
            nameof(MeowBoxController.CurrentPerformanceSelectionKey) or
            nameof(MeowBoxController.CurrentChargeLimitPercent) or
            nameof(MeowBoxController.CurrentBatteryHealthPercent) or
            nameof(MeowBoxController.CurrentBatteryLevelPercent) or
            nameof(MeowBoxController.IsAcPowered) or
            nameof(MeowBoxController.SwitchToBatteryModeOnDcThresholdPercent) or
            nameof(MeowBoxController.ResetChargeLimitToFullOnStartup) or
            nameof(MeowBoxController.ShowEasterEggs) or
            nameof(MeowBoxController.ServiceState) or
            nameof(MeowBoxController.WorkerElevated) or
            nameof(MeowBoxController.ServiceRunning))
        {
            if (_isActive)
            {
                DispatcherQueue.TryEnqueue(SyncState);
            }
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdatePerformanceCatArtSources();
        SyncState();
    }

    private void ApplyStaticLabels()
    {
        OverviewPowerSourceLabel.Text = ResourceStringService.GetString("Battery.Overview.PowerSource", "Power source");
        OverviewBatteryLevelLabel.Text = ResourceStringService.GetString("Battery.Overview.Level", "Battery level");
        OverviewBatteryHealthLabel.Text = ResourceStringService.GetString("Battery.Overview.Health", "Battery health");
        OverviewChargeLimitLabel.Text = ResourceStringService.GetString("Battery.Overview.ChargeLimit", "Charge limit");
        BatterySaverPillNever.Content = BatteryControlCatalog.GetEnergySaverThresholdLabel(BatteryControlCatalog.AutoSwitchNeverThreshold);
        BatterySaverPillAlways.Content = BatteryControlCatalog.GetEnergySaverThresholdLabel(BatteryControlCatalog.AutoSwitchAlwaysThreshold);

        SaverActiveLabel.Text = ResourceStringService.GetString("Battery.EnergySaver.Active", "Power Saver on");
        ExitBatterySaverButton.Content = ResourceStringService.GetString("Battery.EnergySaver.Exit", "Exit Power Saver");
        PerformanceSilentButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceSilentInfoBar.Title", "Silent mode"),
            "\uE708");
        PerformanceSmartButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceSmartInfoBar.Title", "Smart mode"),
            "\uF1BA");
        PerformanceExtremeButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceExtremeInfoBar.Title", "Extreme mode"),
            "\uE945");
    }

    private void SyncState()
    {
        _isLoading = true;

        var canShowRuntimeState = Controller.ServiceRunning && Controller.WorkerElevated && Controller.BatteryStateKnown;
        var canShowBatteryControls = canShowRuntimeState && Controller.BatteryControlSupported;
        // Service-stopped notice is handled uniformly by MainWindow.ServiceStoppedBanner.
        var showNotice = Controller.ServiceRunning && !canShowBatteryControls;

        RuntimeNoticeInfoBar.Title = BuildRuntimeStateText();
        RuntimeNoticeInfoBar.Message = Controller.BatteryControlStatusMessage;
        RuntimeNoticeInfoBar.Severity = ResolveRuntimeNoticeSeverity();
        RuntimeNoticeInfoBar.Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
        RuntimeNoticeInfoBar.IsOpen = showNotice;

        PowerOverviewCard.Visibility = canShowBatteryControls ? Visibility.Visible : Visibility.Collapsed;
        if (canShowBatteryControls)
        {
            SyncPowerOverviewUi();
        }

        // Keep PerformanceCard and ChargeCard visible even when service is stopped so offline config stays accessible.
        var controlsEnabled = Controller.BatteryControlsEnabled;
        var saving = canShowBatteryControls && Controller.CurrentPerformanceSelectionKey == BatteryControlCatalog.Battery;
        foreach (var button in PerformanceModeButtonStackPanel.Children.OfType<Button>())
        {
            button.IsEnabled = controlsEnabled && !saving;
        }

        SaverActivePanel.Visibility = saving ? Visibility.Visible : Visibility.Collapsed;
        ExitBatterySaverButton.IsEnabled = controlsEnabled && saving;
        SyncWindowsEnergySaverToggle.IsOn = Controller.SyncWindowsEnergySaver;
        SyncWindowsEnergySaverToggle.IsEnabled = !Controller.BatteryControlBusy;

        SyncPerformanceModeSelectionUi(canShowBatteryControls
            ? Controller.CurrentPerformanceSelectionKey
            : BatteryControlCatalog.Smart);
        SyncBatterySaverThresholdPillsUi(Controller.SwitchToBatteryModeOnDcThresholdPercent, !Controller.BatteryControlBusy);
        SyncChargeLimitPillsUi(_requestedChargeLimitPercent ?? Controller.CurrentChargeLimitPercent, controlsEnabled);
        ChargeStartupApplyToggleSwitch.IsOn = Controller.ResetChargeLimitToFullOnStartup;

        PerformanceCycleSettingsPanel.IsHitTestVisible = !Controller.BatteryControlBusy;
        PerformanceCycleSettingsPanel.Opacity = Controller.BatteryControlBusy ? 0.6 : 1;
        ChargeStartupApplyToggleSwitch.IsEnabled = !Controller.BatteryControlBusy;

        _isLoading = false;
    }

    private void SyncPowerOverviewUi()
    {
        var unknown = ResourceStringService.GetString("Battery.Overview.Unknown", "--");

        if (Controller.IsAcPowered.HasValue)
        {
            PowerSourceValueTextBlock.Text = Controller.IsAcPowered.Value
                ? ResourceStringService.GetString("QuickHub.Power.Ac", "Plugged in")
                : ResourceStringService.GetString("QuickHub.Power.Battery", "On battery");
        }
        else
        {
            PowerSourceValueTextBlock.Text = unknown;
        }

        BatteryLevelValueTextBlock.Text = Controller.CurrentBatteryLevelPercent is >= 0 and <= 100
            ? Controller.CurrentBatteryLevelPercent.ToString(CultureInfo.CurrentCulture) + "%"
            : unknown;

        var limit = BatteryControlCatalog.NormalizeChargeLimitPercent(Controller.CurrentChargeLimitPercent);
        OverviewChargeLimitValueTextBlock.Text = limit.ToString(CultureInfo.CurrentCulture) + "%";

        SyncBatteryHealthUi();
    }

    private void SyncBatteryHealthUi()
    {
        BatteryHealthValueTextBlock.Text = Controller.CurrentBatteryHealthLabel;
        BatteryHealthStatusTextBlock.Text = Controller.CurrentBatteryHealthStatusLabel;

        if (Controller.CurrentBatteryHealthPercent < 0)
        {
            BatteryHealthValueTextBlock.ClearValue(TextBlock.ForegroundProperty);
            BatteryHealthStatusTextBlock.ClearValue(TextBlock.ForegroundProperty);
            return;
        }

        var brush = new SolidColorBrush(GetBatteryHealthColor(Controller.CurrentBatteryHealthPercent));
        BatteryHealthValueTextBlock.Foreground = brush;
        BatteryHealthStatusTextBlock.Foreground = brush;
    }

    private Windows.UI.Color GetBatteryHealthColor(int percent)
    {
        var dark = ActualTheme == ElementTheme.Dark;
        return percent switch
        {
            >= 80 => dark
                ? ColorHelper.FromArgb(255, 92, 214, 139)
                : ColorHelper.FromArgb(255, 36, 128, 74),
            >= 60 => dark
                ? ColorHelper.FromArgb(255, 242, 192, 90)
                : ColorHelper.FromArgb(255, 156, 104, 24),
            _ => dark
                ? ColorHelper.FromArgb(255, 255, 125, 125)
                : ColorHelper.FromArgb(255, 180, 52, 52)
        };
    }

    private async Task InitializeBatteryControlsAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || Controller.BatteryControlBusy)
        {
            return;
        }

        if (!Controller.ServiceRunning || !Controller.WorkerElevated)
        {
            return;
        }

        try
        {
            if (Controller.BatteryStateKnown)
            {
                // Always refresh silently when re-entering BatteryPage so AC/DC & mode stay fresh.
                await Controller.RefreshBatteryControlStateSilentlyAsync();
            }
            else
            {
                await Controller.RefreshBatteryControlStateAsync();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!_isActive || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await ShowMessageAsync(
                ResourceStringService.GetString("Battery.Error.Failed", "Battery controls failed"),
                exception.Message);
        }
    }

    private async void OnPerformanceModeButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string modeKey)
        {
            return;
        }

        if (_isLoading || !Controller.BatteryControlsEnabled ||
            string.Equals(modeKey, Controller.CurrentPerformanceSelectionKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        SyncPerformanceModeSelectionUi(modeKey);

        try
        {
            await Controller.SetPerformanceModeAsync(modeKey);
        }
        catch (Exception exception)
        {
            SyncState();
            await ShowMessageAsync(
                ResourceStringService.GetString("Battery.Error.CouldNotChangePerformance", "Could not change performance mode"),
                exception.Message);
        }
    }

    private async void OnExitBatterySaverClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || !Controller.BatteryControlsEnabled)
        {
            return;
        }

        try
        {
            await Controller.ExitBatterySaverAsync();
        }
        catch (Exception exception)
        {
            await ShowMessageAsync(
                ResourceStringService.GetString("Battery.EnergySaver.Exit", "Exit Power Saver"),
                exception.Message);
        }
    }

    private void OnSyncWindowsEnergySaverToggled(object sender, RoutedEventArgs e)
    {
        if (!_isLoading && _isActive)
        {
            Controller.SetSyncWindowsEnergySaver(SyncWindowsEnergySaverToggle.IsOn);
        }
    }

    private void OnChargeLimitPillClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || !_isActive || !Controller.BatteryControlsEnabled ||
            sender is not Button button)
        {
            return;
        }

        var selectedPercent = ParseIntTag(button.Tag, BatteryControlCatalog.DefaultChargeLimitPercent);
        _requestedChargeLimitPercent = selectedPercent;
        SyncChargeLimitPillsUi(selectedPercent, Controller.BatteryControlsEnabled);
        _ = ApplyPendingChargeLimitAsync();
    }

    private void OnChargeStartupApplyToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        Controller.SetResetChargeLimitToFullOnStartup(ChargeStartupApplyToggleSwitch.IsOn);
    }

    private void OnBatterySaverThresholdPillClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || Controller.BatteryControlBusy || sender is not Button button)
        {
            return;
        }

        var threshold = ParseIntTag(button.Tag, BatteryControlCatalog.AutoSwitchNeverThreshold);
        if (threshold == Controller.SwitchToBatteryModeOnDcThresholdPercent)
        {
            return;
        }

        Controller.SetSwitchToBatteryModeOnDcThresholdPercent(threshold);
        SyncBatterySaverThresholdPillsUi(threshold, !Controller.BatteryControlBusy);
    }

    private void OnPerformanceCycleModeIncludeClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || sender is not CheckBox checkBox || checkBox.Tag is not string modeKey)
        {
            return;
        }

        Controller.SetPerformanceCycleModeIncluded(modeKey, checkBox.IsChecked == true);
    }

    private void OnPerformanceCycleMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || sender is not FrameworkElement element || element.Tag is not string modeKey)
        {
            return;
        }

        Controller.MovePerformanceCycleModeUp(modeKey);
    }

    private void OnPerformanceCycleMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || sender is not FrameworkElement element || element.Tag is not string modeKey)
        {
            return;
        }

        Controller.MovePerformanceCycleModeDown(modeKey);
    }

    private static Windows.UI.Color BlendColor(Windows.UI.Color baseColor, Windows.UI.Color targetColor, double amount)
    {
        var r = (byte)Math.Clamp((int)Math.Round(baseColor.R + ((targetColor.R - baseColor.R) * amount)), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(baseColor.G + ((targetColor.G - baseColor.G) * amount)), 0, 255);
        var b = (byte)Math.Clamp((int)Math.Round(baseColor.B + ((targetColor.B - baseColor.B) * amount)), 0, 255);
        return ColorHelper.FromArgb(255, r, g, b);
    }

    private void SyncPerformanceModeSelectionUi(string modeKey)
    {
        var normalized = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(modeKey);
        foreach (var button in PerformanceModeButtonStackPanel.Children.OfType<Button>())
        {
            ApplyPerformanceModeButtonSelectionState(button, (string)button.Tag == normalized);
        }

        var messageKey = normalized switch
        {
            BatteryControlCatalog.Battery => "PerformanceBatteryInfoBar.Message",
            var key when string.Equals(key, BatteryControlCatalog.Silent, StringComparison.OrdinalIgnoreCase) => "PerformanceSilentInfoBar.Message",
            var key when string.Equals(key, BatteryControlCatalog.Extreme, StringComparison.OrdinalIgnoreCase) => "PerformanceExtremeInfoBar.Message",
            _ => "PerformanceSmartInfoBar.Message"
        };

        PerformanceModeDescriptionTextBlock.Text = ResourceStringService.GetString(messageKey, string.Empty);
        SetPerformanceCatArt(normalized);
    }

    private void SetPerformanceCatArt(string? normalizedModeKey)
    {
        PerformanceSilentCatCanvas.Visibility = Visibility.Collapsed;
        PerformanceSmartCatCanvas.Visibility = Visibility.Collapsed;
        PerformanceExtremeCatCanvas.Visibility = Visibility.Collapsed;
        PerformanceBatteryCatCanvas.Visibility = Visibility.Collapsed;

        if (!Controller.ShowEasterEggs)
        {
            return;
        }

        if (string.Equals(normalizedModeKey, BatteryControlCatalog.Silent, StringComparison.OrdinalIgnoreCase))
        {
            PerformanceSilentCatCanvas.Visibility = Visibility.Visible;
            return;
        }

        if (string.Equals(normalizedModeKey, BatteryControlCatalog.Extreme, StringComparison.OrdinalIgnoreCase))
        {
            PerformanceExtremeCatCanvas.Visibility = Visibility.Visible;
            return;
        }

        if (string.Equals(normalizedModeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase))
        {
            PerformanceBatteryCatCanvas.Visibility = Visibility.Visible;
            return;
        }

        if (!string.IsNullOrWhiteSpace(normalizedModeKey))
        {
            PerformanceSmartCatCanvas.Visibility = Visibility.Visible;
        }
    }

    private async void UpdatePerformanceCatArtSources()
    {
        var theme = ActualTheme;
        var fillColor = theme == ElementTheme.Light
            ? PerformanceCatLightFill
            : PerformanceCatDarkFill;
        var opacity = theme == ElementTheme.Light
            ? PerformanceCatLightOpacity
            : PerformanceCatDarkOpacity;

        PerformanceSilentCatCanvas.Opacity = opacity;
        PerformanceSmartCatCanvas.Opacity = opacity;
        PerformanceExtremeCatCanvas.Opacity = opacity;
        PerformanceBatteryCatCanvas.Opacity = opacity;

        var silentSource = await SvgAssetTintService.CreateTintedImageSourceAsync("cat-stand.svg", fillColor);
        var smartSource = await SvgAssetTintService.CreateTintedImageSourceAsync("cat-walk.svg", fillColor);
        var extremeSource = await SvgAssetTintService.CreateTintedImageSourceAsync("cat-run.svg", fillColor);
        var batterySource = await SvgAssetTintService.CreateTintedImageSourceAsync("cat-sleep.svg", fillColor);

        if (!_isActive || ActualTheme != theme)
        {
            return;
        }

        PerformanceSilentCatImage.Source = silentSource;
        PerformanceSmartCatImage.Source = smartSource;
        PerformanceExtremeCatImage.Source = extremeSource;
        PerformanceBatteryCatImage.Source = batterySource;
    }

    private void SyncBatterySaverThresholdPillsUi(int thresholdPercent, bool enabled)
    {
        var accent = EnergySaverAccent;
        foreach (var button in _batterySaverPillButtons)
        {
            var value = ParseIntTag(button.Tag, BatteryControlCatalog.AutoSwitchNeverThreshold);
            var selected = value == thresholdPercent;
            button.IsEnabled = enabled;
            var pillAccent = value == BatteryControlCatalog.AutoSwitchNeverThreshold
                ? ColorHelper.FromArgb(255, 92, 146, 220)
                : accent;
            ApplySegmentedPillVisualState(button, selected, enabled, pillAccent);
        }

        BatterySaverSegmentedTrack.Opacity = enabled ? 1.0 : 0.65;
    }

    private void SyncChargeLimitPillsUi(int chargeLimitPercent, bool enabled)
    {
        var normalized = BatteryControlCatalog.NormalizeChargeLimitPercent(chargeLimitPercent);
        var accent = ColorHelper.FromArgb(255, 72, 148, 232);
        var matchedPreset = false;

        foreach (var button in _chargeLimitPillButtons)
        {
            var value = ParseIntTag(button.Tag, BatteryControlCatalog.DefaultChargeLimitPercent);
            var selected = value == normalized;
            if (selected)
            {
                matchedPreset = true;
            }

            button.IsEnabled = enabled;
            ApplySegmentedPillVisualState(button, selected, enabled, accent);
        }

        if (!matchedPreset)
        {
            ChargeLimitCustomValueTextBlock.Text = normalized.ToString(CultureInfo.CurrentCulture) + "%";
            ChargeLimitCustomValuePill.Visibility = Visibility.Visible;
        }
        else
        {
            ChargeLimitCustomValuePill.Visibility = Visibility.Collapsed;
        }

        ChargeLimitSegmentedTrack.Opacity = enabled ? 1.0 : 0.65;
    }

    private void ApplySegmentedPillVisualState(Button button, bool selected, bool enabled, Windows.UI.Color accentColor)
    {
        var dark = ActualTheme == ElementTheme.Dark;

        if (selected)
        {
            button.Background = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)54 : (byte)30, accentColor.R, accentColor.G, accentColor.B));
            button.BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)175 : (byte)145, accentColor.R, accentColor.G, accentColor.B));
            button.Foreground = new SolidColorBrush(dark
                ? BlendColor(accentColor, Colors.White, 0.55)
                : BlendColor(accentColor, Colors.Black, 0.36));
            button.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            button.Background = new SolidColorBrush(Colors.Transparent);
            button.BorderBrush = new SolidColorBrush(Colors.Transparent);
            button.Foreground = new SolidColorBrush(dark
                ? ColorHelper.FromArgb(215, 204, 212, 224)
                : ColorHelper.FromArgb(220, 74, 82, 94));
            button.FontWeight = FontWeights.Normal;
        }

        button.Opacity = enabled ? 1.0 : 0.65;
    }

    private static int ParseIntTag(object? tag, int fallback)
    {
        return tag is string value && int.TryParse(value, out var parsed)
            ? parsed
            : fallback;
    }

    private async Task ApplyPendingChargeLimitAsync()
    {
        if (_isApplyingChargeLimit || _requestedChargeLimitPercent is not int percent)
        {
            return;
        }

        if (percent == Controller.CurrentChargeLimitPercent)
        {
            _requestedChargeLimitPercent = null;
            return;
        }

        _isApplyingChargeLimit = true;
        try
        {
            var applied = await Controller.SetChargeLimitPercentAsync(percent);
            if (_requestedChargeLimitPercent == percent || !applied)
            {
                _requestedChargeLimitPercent = null;
            }
        }
        finally
        {
            _isApplyingChargeLimit = false;
            if (_requestedChargeLimitPercent is int pendingPercent &&
                pendingPercent != Controller.CurrentChargeLimitPercent)
            {
                _ = ApplyPendingChargeLimitAsync();
            }
        }
    }

    private static object CreatePerformanceModeButtonContent(string label, string glyph)
    {
        var content = new Grid { ColumnSpacing = 0 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var indicator = new Border
        {
            Background = new SolidColorBrush(Colors.Transparent),
            CornerRadius = new CornerRadius(8, 0, 0, 8),
            Margin = new Thickness(0)
        };
        content.Children.Add(indicator);

        var body = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(8, 8, 12, 8)
        };
        Grid.SetColumn(body, 1);
        body.Children.Add(new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            Glyph = glyph,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        });
        body.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center
        });
        content.Children.Add(body);

        return content;
    }

    private void ApplyPerformanceModeButtonSelectionState(Button button, bool selected)
    {
        var enabled = button.IsEnabled;
        var dark = ActualTheme == ElementTheme.Dark;
        var accentColor = GetPerformanceModeAccentColor(button.Tag as string);

        button.BorderThickness = new Thickness(1);
        if (selected && enabled)
        {
            button.BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)165 : (byte)145, accentColor.R, accentColor.G, accentColor.B));
            button.Background = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)30 : (byte)24, accentColor.R, accentColor.G, accentColor.B));
        }
        else
        {
            button.ClearValue(Control.BorderBrushProperty);
            button.ClearValue(Control.BackgroundProperty);
        }

        button.Opacity = enabled ? 1.0 : 0.65;

        if (button.Content is not Grid content || content.Children.Count < 2)
        {
            return;
        }

        if (content.Children[0] is Border indicator)
        {
            indicator.Background = selected && enabled
                ? new SolidColorBrush(accentColor)
                : new SolidColorBrush(Colors.Transparent);
        }

        if (content.Children[1] is StackPanel body)
        {
            var normalBrush = new SolidColorBrush(dark
                ? ColorHelper.FromArgb(255, 243, 246, 250)
                : ColorHelper.FromArgb(255, 34, 38, 45));
            var disabledBrush = new SolidColorBrush(dark
                ? ColorHelper.FromArgb(140, 195, 202, 213)
                : ColorHelper.FromArgb(140, 96, 104, 115));

            foreach (var child in body.Children)
            {
                switch (child)
                {
                    case TextBlock textBlock:
                        textBlock.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                        textBlock.Foreground = enabled ? normalBrush : disabledBrush;
                        break;
                    case FontIcon icon:
                        icon.Foreground = !enabled
                            ? disabledBrush
                            : selected
                            ? new SolidColorBrush(accentColor)
                            : normalBrush;
                        break;
                }
            }
        }
    }

    private static Windows.UI.Color GetPerformanceModeAccentColor(string? modeKey)
    {
        var normalized = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(modeKey);
        return normalized switch
        {
            var key when string.Equals(key, BatteryControlCatalog.Silent, StringComparison.OrdinalIgnoreCase) => ColorHelper.FromArgb(255, 92, 146, 220),
            var key when string.Equals(key, BatteryControlCatalog.Extreme, StringComparison.OrdinalIgnoreCase) => ColorHelper.FromArgb(255, 217, 146, 78),
            _ => ColorHelper.FromArgb(255, 88, 166, 103)
        };
    }

    private string BuildRuntimeStateText()
    {
        if (Controller.BatteryControlBusy)
        {
            return ResourceStringService.GetString("Battery.Runtime.Preparing", "Preparing admin runtime...");
        }

        if (!Controller.ServiceRunning)
        {
            return ResourceStringService.GetString("Battery.Runtime.NotRunning", "Background service is not running.");
        }

        if (Controller.ServiceState == WorkerServiceState.Starting)
        {
            return ResourceStringService.GetString("Battery.Runtime.WorkerStarting", "Worker is starting...");
        }

        if (Controller.ServiceState == WorkerServiceState.Stopping)
        {
            return ResourceStringService.GetString("Battery.Runtime.WorkerStopping", "Worker is stopping...");
        }

        if (!Controller.WorkerElevated)
        {
            return ResourceStringService.GetString("Battery.Runtime.NeedsAdmin", "Background service needs admin rights.");
        }

        if (!Controller.BatteryStateKnown)
        {
            return ResourceStringService.GetString("Battery.Runtime.WaitingStatus", "Waiting for current power status...");
        }

        if (Controller.WorkerElevated && Controller.ServiceRunning)
        {
            return ResourceStringService.GetString("Battery.Runtime.AdminActive", "Admin runtime is active.");
        }

        return ResourceStringService.GetString("Battery.Runtime.AdminInactive", "Admin runtime is inactive.");
    }

    private InfoBarSeverity ResolveRuntimeNoticeSeverity()
    {
        return InfoBarSeverity.Informational;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        if (!_isActive)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            RequestedTheme = App.ThemeService.GetResolvedTheme(),
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = message,
            CloseButtonText = ResourceStringService.GetString("Dialog.Close", "Close")
        };

        await dialog.ShowAsync();
    }
}
