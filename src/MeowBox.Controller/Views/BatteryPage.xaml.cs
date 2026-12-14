using System.ComponentModel;
using System.Globalization;
using Microsoft.UI;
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
    private const string PerformanceCatLightFill = "#4F463E";
    private const string PerformanceCatDarkFill = "#D8E0EA";
    private const double PerformanceCatLightOpacity = 0.24;
    private const double PerformanceCatDarkOpacity = 0.42;
    private const double CompactOverviewThresholdDip = 780d;

    private bool _isLoading;
    private bool _isActive;
    private bool _isApplyingChargeLimit;
    private int? _requestedChargeLimitPercent;
    private CancellationTokenSource? _pageLifetimeCts;

    public MeowBoxController Controller => App.Controller;

    public BatteryPage()
    {
        InitializeComponent();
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
        SyncState();
        _ = InitializeBatteryControlsAsync(_pageLifetimeCts.Token);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isActive = false;
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        ActualThemeChanged -= OnActualThemeChanged;
        _pageLifetimeCts?.Cancel();
        _pageLifetimeCts?.Dispose();
        _pageLifetimeCts = null;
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
            PowerOverviewGrid.ColumnDefinitions[2].Width = new GridLength(0);
            PowerOverviewGrid.ColumnDefinitions[3].Width = new GridLength(0);
            Grid.SetRow(OverviewPowerSourceCell, 0);
            Grid.SetColumn(OverviewPowerSourceCell, 0);
            Grid.SetRow(OverviewBatteryLevelCell, 0);
            Grid.SetColumn(OverviewBatteryLevelCell, 1);
            Grid.SetRow(OverviewBatteryHealthCell, 1);
            Grid.SetColumn(OverviewBatteryHealthCell, 0);
            Grid.SetRow(OverviewChargeLimitCell, 1);
            Grid.SetColumn(OverviewChargeLimitCell, 1);
        }
        else
        {
            PowerOverviewGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            PowerOverviewGrid.ColumnDefinitions[3].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(OverviewPowerSourceCell, 0);
            Grid.SetColumn(OverviewPowerSourceCell, 0);
            Grid.SetRow(OverviewBatteryLevelCell, 0);
            Grid.SetColumn(OverviewBatteryLevelCell, 1);
            Grid.SetRow(OverviewBatteryHealthCell, 0);
            Grid.SetColumn(OverviewBatteryHealthCell, 2);
            Grid.SetRow(OverviewChargeLimitCell, 0);
            Grid.SetColumn(OverviewChargeLimitCell, 3);
        }
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MeowBoxController.BatteryControlBusy) or
            nameof(MeowBoxController.BatteryControlStatusMessage) or
            nameof(MeowBoxController.BatteryControlSupported) or
            nameof(MeowBoxController.BatteryStateKnown) or
            nameof(MeowBoxController.CurrentPerformanceModeKey) or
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
        StartServiceFromBatteryButton.Content = ResourceStringService.GetString("QuickService.Start", "Start service");

        PerformanceSilentButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceSilentInfoBar.Title", "Silent mode"),
            "\uE708");
        PerformanceSmartButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceSmartInfoBar.Title", "Smart mode"),
            "\uF1BA");
        PerformanceExtremeButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceExtremeInfoBar.Title", "Extreme mode"),
            "\uE945");
        PerformanceBatteryButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceBatteryInfoBar.Title", "Battery saver"),
            "\uEBB5");
    }

    private void SyncState()
    {
        _isLoading = true;

        var canShowRuntimeState = Controller.ServiceRunning && Controller.WorkerElevated && Controller.BatteryStateKnown;
        var canShowBatteryControls = canShowRuntimeState && Controller.BatteryControlSupported;
        var showNotice = !canShowBatteryControls;

        RuntimeNoticeInfoBar.Title = BuildRuntimeStateText();
        RuntimeNoticeInfoBar.Message = Controller.BatteryControlStatusMessage;
        RuntimeNoticeInfoBar.Severity = ResolveRuntimeNoticeSeverity();
        RuntimeNoticeInfoBar.Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
        RuntimeNoticeInfoBar.IsOpen = showNotice;

        var showStartAction = !Controller.ServiceRunning &&
            Controller.ServiceState is not WorkerServiceState.Starting and not WorkerServiceState.Stopping;
        StartServiceFromBatteryButton.Visibility = showStartAction ? Visibility.Visible : Visibility.Collapsed;
        StartServiceFromBatteryButton.IsEnabled = showStartAction;

        PowerOverviewCard.Visibility = canShowBatteryControls ? Visibility.Visible : Visibility.Collapsed;
        if (canShowBatteryControls)
        {
            SyncPowerOverviewUi();
        }

        // Keep PerformanceCard and ChargeCard visible even when service is stopped so offline config stays accessible.
        var controlsEnabled = Controller.BatteryControlsEnabled;
        PerformanceSilentButton.IsEnabled = controlsEnabled;
        PerformanceSmartButton.IsEnabled = controlsEnabled;
        PerformanceExtremeButton.IsEnabled = controlsEnabled;
        PerformanceBatteryButton.IsEnabled = controlsEnabled;

        SyncPerformanceModeSelectionUi(Controller.CurrentPerformanceSelectionKey);
        SetSelectedChargeLimit(_requestedChargeLimitPercent ?? Controller.CurrentChargeLimitPercent);
        SetSelectedComboBoxTag(SwitchToBatteryModeOnDcComboBox, Controller.SwitchToBatteryModeOnDcThresholdPercent);
        ChargeStartupApplyToggleSwitch.IsOn = Controller.ResetChargeLimitToFullOnStartup;

        ChargeLimitComboBox.IsEnabled = controlsEnabled;
        PerformanceCycleSettingsPanel.IsHitTestVisible = !Controller.BatteryControlBusy;
        PerformanceCycleSettingsPanel.Opacity = Controller.BatteryControlBusy ? 0.6 : 1;
        SwitchToBatteryModeOnDcComboBox.IsEnabled = !Controller.BatteryControlBusy;
        ChargeStartupApplyToggleSwitch.IsEnabled = !Controller.BatteryControlBusy;

        _isLoading = false;
    }

    private void SyncPowerOverviewUi()
    {
        var unknown = ResourceStringService.GetString("Battery.Overview.Unknown", "--");

        if (Controller.IsAcPowered.HasValue)
        {
            var ac = Controller.IsAcPowered.Value;
            PowerSourceValueTextBlock.Text = ac
                ? ResourceStringService.GetString("QuickHub.Power.Ac", "Plugged in")
                : ResourceStringService.GetString("QuickHub.Power.Battery", "On battery");
            OverviewPowerSourceIcon.Glyph = ac ? "\uE83E" : "\uE850";
        }
        else
        {
            PowerSourceValueTextBlock.Text = unknown;
            OverviewPowerSourceIcon.Glyph = "\uE850";
        }

        BatteryLevelValueTextBlock.Text = Controller.CurrentBatteryLevelPercent is >= 0 and <= 100
            ? Controller.CurrentBatteryLevelPercent.ToString(CultureInfo.CurrentCulture) + "%"
            : unknown;

        var limit = Controller.CurrentChargeLimitPercent;
        OverviewChargeLimitValueTextBlock.Text = limit >= 100
            ? ResourceStringService.GetString("QuickHub.ChargeLimitOff", "100% (Off)")
            : string.Format(
                CultureInfo.CurrentCulture,
                ResourceStringService.GetString("QuickHub.ChargeLimitFormat", "Limit {0}%"),
                limit);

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

    private async void OnStartServiceClick(object sender, RoutedEventArgs e)
    {
        StartServiceFromBatteryButton.IsEnabled = false;
        try
        {
            await Controller.StartWorkerServiceAsync();
            if (_isActive && Controller.ServiceRunning && Controller.WorkerElevated && !Controller.BatteryStateKnown)
            {
                await Controller.RefreshBatteryControlStateAsync();
            }
        }
        catch (Exception exception)
        {
            await ShowMessageAsync(
                ResourceStringService.GetString("Battery.Error.Failed", "Battery controls failed"),
                exception.Message);
        }
        finally
        {
            if (_isActive)
            {
                SyncState();
            }
        }
    }

    private async Task InitializeBatteryControlsAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || Controller.BatteryControlBusy)
        {
            return;
        }

        if (!Controller.ServiceRunning || !Controller.WorkerElevated || Controller.BatteryStateKnown)
        {
            return;
        }

        try
        {
            await Controller.RefreshBatteryControlStateAsync();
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

    private void OnChargeLimitSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || !_isActive || !Controller.BatteryStateKnown || !Controller.BatteryControlSupported ||
            ChargeLimitComboBox.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        _requestedChargeLimitPercent = ParseComboBoxItemTag(item.Tag);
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

    private void OnSwitchToBatteryModeOnDcSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || SwitchToBatteryModeOnDcComboBox.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        Controller.SetSwitchToBatteryModeOnDcThresholdPercent(ParseComboBoxItemTag(item.Tag));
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

    private void SyncPerformanceModeSelectionUi(string modeKey)
    {
        var normalized = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(modeKey);

        var selectedButton = normalized switch
        {
            var key when string.Equals(key, BatteryControlCatalog.Silent, StringComparison.OrdinalIgnoreCase) => PerformanceSilentButton,
            var key when string.Equals(key, BatteryControlCatalog.Extreme, StringComparison.OrdinalIgnoreCase) => PerformanceExtremeButton,
            var key when string.Equals(key, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase) => PerformanceBatteryButton,
            _ => PerformanceSmartButton
        };

        ApplyPerformanceModeButtonSelectionState(PerformanceSilentButton, ReferenceEquals(selectedButton, PerformanceSilentButton));
        ApplyPerformanceModeButtonSelectionState(PerformanceSmartButton, ReferenceEquals(selectedButton, PerformanceSmartButton));
        ApplyPerformanceModeButtonSelectionState(PerformanceExtremeButton, ReferenceEquals(selectedButton, PerformanceExtremeButton));
        ApplyPerformanceModeButtonSelectionState(PerformanceBatteryButton, ReferenceEquals(selectedButton, PerformanceBatteryButton));

        var messageKey = normalized switch
        {
            var key when string.Equals(key, BatteryControlCatalog.Silent, StringComparison.OrdinalIgnoreCase) => "PerformanceSilentInfoBar.Message",
            var key when string.Equals(key, BatteryControlCatalog.Extreme, StringComparison.OrdinalIgnoreCase) => "PerformanceExtremeInfoBar.Message",
            var key when string.Equals(key, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase) => "PerformanceBatteryInfoBar.Message",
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

    private void SetSelectedChargeLimit(int percent)
    {
        SetSelectedComboBoxTag(ChargeLimitComboBox, Math.Max(60, BatteryControlCatalog.NormalizeChargeLimitPercent(percent)));
    }

    private static int ParseComboBoxItemTag(object? tag)
    {
        return tag is string value && int.TryParse(value, out var parsed)
            ? parsed
            : BatteryControlCatalog.AutoSwitchNeverThreshold;
    }

    private static void SetSelectedComboBoxTag(ComboBox comboBox, int selectedTag)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (ParseComboBoxItemTag(item.Tag) != selectedTag)
            {
                continue;
            }

            comboBox.SelectedItem = item;
            return;
        }

        comboBox.SelectedIndex = 0;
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
            var key when string.Equals(key, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase) => ColorHelper.FromArgb(255, 68, 178, 134),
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
