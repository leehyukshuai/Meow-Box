using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MeowBox.Controller.Services;
using MeowBox.Controller.ViewModels;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Windows.Foundation;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace MeowBox.Controller.Views;

public sealed partial class BatteryPage : Page
{
    private const double CompactOverviewThresholdDip = 600d;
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

    private bool _cycleSourceSelected;
    private bool _isMutatingCycleItems;
    private bool _isSyncingCycleCards;
    private bool _isTwoRowCycleLayout;
    private bool _syncStatePending;
    private readonly Dictionary<string, CycleModeCardSlot> _cycleCardSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FontIcon> _cycleConnectorIcons = new();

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
        _cycleSourceSelected = false;
        _pageLifetimeCts?.Cancel();
        _pageLifetimeCts?.Dispose();
        _pageLifetimeCts = new CancellationTokenSource();

        Controller.PropertyChanged += OnControllerPropertyChanged;
        Controller.PerformanceCycleModeItems.CollectionChanged += OnPerformanceCycleItemsChanged;
        ActualThemeChanged += OnActualThemeChanged;

        ApplyStaticLabels();
        UpdateOverviewLayout(ActualWidth);
        UpdateCycleStripLayout(ActualWidth);
        UpdatePerformanceCatArtSources();
        Controller.RefreshLocalPowerStatus();
        StartPowerStatusMonitoring();
        SyncState();
        _ = InitializeBatteryControlsAsync(_pageLifetimeCts.Token);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isActive = false;
        _syncStatePending = false;
        StopPowerStatusMonitoring();
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        Controller.PerformanceCycleModeItems.CollectionChanged -= OnPerformanceCycleItemsChanged;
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
            _ = ScheduleSilentWorkerBatteryRefreshAsync();
        });
    }

    private async Task ScheduleSilentWorkerBatteryRefreshAsync()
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

        // Resume on the UI dispatcher so a delayed read cannot race selection updates on a pool thread.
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
    }

    private void OnPerformanceCycleItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isActive && !_isMutatingCycleItems)
        {
            DispatcherQueue.TryEnqueue(SyncPerformanceCycleStripUi);
        }
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateOverviewLayout(e.NewSize.Width);
        UpdateCycleStripLayout(e.NewSize.Width);
    }

    private void UpdateCycleStripLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var twoRow = ShouldUseTwoRowCycleLayout(width);
        var changed = twoRow != _isTwoRowCycleLayout;
        _isTwoRowCycleLayout = twoRow;
        ApplyCycleStripGridLayout(resetTransforms: changed);
    }

    private bool ShouldUseTwoRowCycleLayout(double pageWidth)
    {
        // Page horizontal padding (40) + PerformanceCard padding and border (38).
        var availableStripWidth = pageWidth - 78d;
        var items = Controller.PerformanceCycleModeItems;
        var maxLabelWidth = 0d;
        for (var i = 0; i < items.Count; i++)
        {
            maxLabelWidth = Math.Max(maxLabelWidth, EstimateSemiBoldTextWidth(items[i].Label, 13d));
        }

        if (maxLabelWidth <= 0)
        {
            maxLabelWidth = EstimateSemiBoldTextWidth(
                BatteryControlCatalog.GetPerformanceModeLabel(BatteryControlCatalog.Battery),
                13d);
        }

        var badgeText = ResourceStringService.GetString("Battery.Cycle.DefaultBadge", "Default");
        var badgeWidth = EstimateSemiBoldTextWidth(badgeText, 10d) + 17d;
        // Card border (2) + toggle padding (12) + check circle (16) + spacing (7) + move buttons (44) + safety slack (4).
        var minCardWidth = 85d + maxLabelWidth + badgeWidth;
        var requiredStripWidth = (minCardWidth * 4d) + 48d;
        return availableStripWidth < requiredStripWidth;
    }

    private static double EstimateSemiBoldTextWidth(string? text, double fontSize)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0d;
        }

        var units = 0d;
        foreach (var ch in text)
        {
            if (ch >= 0x2E80)
            {
                units += 1.02d;
            }
            else if (ch is 'i' or 'l' or 'I' or 't' or 'f' or 'j' or 'r' or ' ')
            {
                units += 0.34d;
            }
            else if (ch is 'W' or 'M' or 'm' or 'w')
            {
                units += 0.80d;
            }
            else
            {
                units += 0.56d;
            }
        }

        return units * fontSize * 1.06d;
    }

    private static (int Row, int Column) GetCycleCardGridPosition(int index, bool twoRow)
    {
        return twoRow
            ? (index / 2, (index % 2) * 2)
            : (0, index * 2);
    }

    private void ApplyCycleStripGridLayout(bool resetTransforms)
    {
        var columns = PerformanceCycleStripGrid.ColumnDefinitions;
        if (columns.Count < 7)
        {
            return;
        }

        if (_isTwoRowCycleLayout)
        {
            PerformanceCycleStripGrid.RowSpacing = 8;
            columns[0].Width = new GridLength(1, GridUnitType.Star);
            columns[1].Width = GridLength.Auto;
            columns[2].Width = new GridLength(1, GridUnitType.Star);
            columns[3].Width = new GridLength(0);
            columns[4].Width = new GridLength(0);
            columns[5].Width = new GridLength(0);
            columns[6].Width = new GridLength(0);
        }
        else
        {
            PerformanceCycleStripGrid.RowSpacing = 0;
            columns[0].Width = new GridLength(1, GridUnitType.Star);
            columns[1].Width = GridLength.Auto;
            columns[2].Width = new GridLength(1, GridUnitType.Star);
            columns[3].Width = GridLength.Auto;
            columns[4].Width = new GridLength(1, GridUnitType.Star);
            columns[5].Width = GridLength.Auto;
            columns[6].Width = new GridLength(1, GridUnitType.Star);
        }

        for (var i = 0; i < _cycleConnectorIcons.Count; i++)
        {
            var connector = _cycleConnectorIcons[i];
            if (_isTwoRowCycleLayout)
            {
                if (i == 1)
                {
                    connector.Visibility = Visibility.Collapsed;
                }
                else
                {
                    connector.Visibility = Visibility.Visible;
                    Grid.SetRow(connector, i == 0 ? 0 : 1);
                    Grid.SetColumn(connector, 1);
                }
            }
            else
            {
                connector.Visibility = Visibility.Visible;
                Grid.SetRow(connector, 0);
                Grid.SetColumn(connector, (i * 2) + 1);
            }
        }

        var items = Controller.PerformanceCycleModeItems;
        for (var i = 0; i < items.Count; i++)
        {
            if (!_cycleCardSlots.TryGetValue(items[i].Key, out var slot))
            {
                continue;
            }

            var (row, col) = GetCycleCardGridPosition(i, _isTwoRowCycleLayout);
            if (Grid.GetRow(slot.Card) != row)
            {
                Grid.SetRow(slot.Card, row);
            }

            if (Grid.GetColumn(slot.Card) != col)
            {
                Grid.SetColumn(slot.Card, col);
            }

            if (resetTransforms)
            {
                var visual = ElementCompositionPreview.GetElementVisual(slot.Card);
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
        }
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
            if (_isActive && !_syncStatePending)
            {
                _syncStatePending = true;
                DispatcherQueue.TryEnqueue(() =>
                {
                    _syncStatePending = false;
                    if (_isActive)
                    {
                        SyncState();
                    }
                });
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

        PerformanceBatteryButton.Content = CreatePerformanceModeButtonContent(
            BatteryControlCatalog.GetPerformanceModeLabel(BatteryControlCatalog.Battery),
            BatteryControlCatalog.Battery);
        PerformanceSilentButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceSilentInfoBar.Title", "Quiet Mode"),
            BatteryControlCatalog.Silent);
        PerformanceSmartButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceSmartInfoBar.Title", "Smart Mode"),
            BatteryControlCatalog.Smart);
        PerformanceExtremeButton.Content = CreatePerformanceModeButtonContent(
            ResourceStringService.GetString("PerformanceExtremeInfoBar.Title", "Extreme Mode"),
            BatteryControlCatalog.Extreme);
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
        foreach (var button in PerformanceModeButtonStackPanel.Children.OfType<Button>())
        {
            button.IsEnabled = controlsEnabled;
        }

        SyncWindowsEnergySaverToggle.IsOn = Controller.SyncWindowsEnergySaver;
        SyncWindowsEnergySaverToggle.IsEnabled = !Controller.BatteryControlBusy;

        SyncPerformanceModeSelectionUi(Controller.ServiceRunning
            ? Controller.CurrentPerformanceSelectionKey
            : BatteryControlCatalog.Smart);
        SyncBatterySaverThresholdPillsUi(Controller.SwitchToBatteryModeOnDcThresholdPercent, !Controller.BatteryControlBusy);
        SyncChargeLimitPillsUi(_requestedChargeLimitPercent ?? Controller.CurrentChargeLimitPercent, controlsEnabled);
        PersistChargeLimitToggle.IsOn = !Controller.ResetChargeLimitToFullOnStartup;
        PersistChargeLimitToggle.IsEnabled = !Controller.BatteryControlBusy;

        if (!_cycleSourceSelected && Controller.IsAcPowered is bool ac)
        {
            _cycleSourceSelected = true;
            Controller.SelectPerformanceCycle(ac);
        }

        if (!_isMutatingCycleItems)
        {
            SyncPerformanceCycleStripUi();
        }

        _isLoading = false;
    }

    private void SyncPowerOverviewUi()
    {
        var unknown = ResourceStringService.GetString("Battery.Overview.Unknown", "--");

        if (Controller.IsAcPowered.HasValue)
        {
            PowerSourceValueTextBlock.Text = Controller.IsAcPowered.Value
                ? ResourceStringService.GetString("Battery.Overview.Ac", "Plugged in")
                : ResourceStringService.GetString("Battery.Overview.Battery", "On battery");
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
        BatteryHealthValueTextBlock.ClearValue(TextBlock.ForegroundProperty);

        if (Controller.CurrentBatteryHealthPercent < 0)
        {
            BatteryHealthStatusTextBlock.ClearValue(TextBlock.ForegroundProperty);
            return;
        }

        var theme = ThemeResourceHelper.ResolveTheme(this);
        var semanticKey = Controller.CurrentBatteryHealthPercent switch
        {
            >= 80 => "SemanticSuccessForegroundColor",
            >= 60 => "SemanticWarningIconColor",
            _ => "SemanticDangerForegroundColor"
        };
        BatteryHealthStatusTextBlock.Foreground = ThemeResourceHelper.GetBrush(theme, semanticKey);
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

    private void OnPersistChargeLimitToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        Controller.SetResetChargeLimitToFullOnStartup(!PersistChargeLimitToggle.IsOn);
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

    private void EnsureCycleCardsCreated(IReadOnlyList<PerformanceCycleModeItemViewModel> items)
    {
        var count = items.Count;
        var needsBuild = _cycleCardSlots.Count != count;
        if (!needsBuild)
        {
            for (var i = 0; i < count; i++)
            {
                if (!_cycleCardSlots.ContainsKey(items[i].Key))
                {
                    needsBuild = true;
                    break;
                }
            }
        }

        if (!needsBuild)
        {
            return;
        }

        PerformanceCycleStripGrid.Children.Clear();
        _cycleCardSlots.Clear();
        _cycleConnectorIcons.Clear();

        for (var i = 0; i < count; i++)
        {
            var item = items[i];
            var slot = CreateCycleModeCardSlot(item);
            _cycleCardSlots[item.Key] = slot;
            var (row, col) = GetCycleCardGridPosition(i, _isTwoRowCycleLayout);
            Grid.SetRow(slot.Card, row);
            Grid.SetColumn(slot.Card, col);
            PerformanceCycleStripGrid.Children.Add(slot.Card);

            if (i < count - 1)
            {
                var connector = new FontIcon
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons"),
                    Glyph = "\uE76C",
                    FontSize = 10,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(3, 0, 3, 0),
                    IsHitTestVisible = false
                };
                Grid.SetRow(connector, 0);
                Grid.SetColumn(connector, (i * 2) + 1);
                PerformanceCycleStripGrid.Children.Add(connector);
                _cycleConnectorIcons.Add(connector);
            }
        }

        ApplyCycleStripGridLayout(resetTransforms: false);
    }

    private void OnCycleSourceClick(object sender, RoutedEventArgs e)
    {
        _cycleSourceSelected = true;
        Controller.SelectPerformanceCycle(ReferenceEquals(sender, CycleAcPill));
        SyncPerformanceCycleStripUi();
    }

    private void SyncPerformanceCycleStripUi()
    {
        ApplySegmentedPillVisualState(CycleAcPill, Controller.EditingAcCycle, enabled: true);
        ApplySegmentedPillVisualState(CycleDcPill, !Controller.EditingAcCycle, enabled: true);

        var items = Controller.PerformanceCycleModeItems;
        var count = items.Count;
        if (count == 0)
        {
            return;
        }

        var theme = ThemeResourceHelper.ResolveTheme(this);
        var dark = theme == ElementTheme.Dark;
        EnsureCycleCardsCreated(items);
        if (ActualWidth > 0)
        {
            UpdateCycleStripLayout(ActualWidth);
        }

        var firstIncludedIndex = -1;
        for (var i = 0; i < count; i++)
        {
            if (items[i].IsIncluded)
            {
                firstIncludedIndex = i;
                break;
            }
        }

        var arrowBrush = ThemeResourceHelper.GetBrush(theme, "AppCycleConnectorColor");
        for (var i = 0; i < _cycleConnectorIcons.Count; i++)
        {
            var connector = _cycleConnectorIcons[i];
            connector.Foreground = arrowBrush;
            connector.Opacity = (i + 1 < count && items[i + 1].IsIncluded) ? 0.92 : 0.28;
        }

        _isSyncingCycleCards = true;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var item = items[i];
                if (!_cycleCardSlots.TryGetValue(item.Key, out var slot))
                {
                    continue;
                }

                var isDefault = i == firstIncludedIndex;
                var (targetRow, targetColumn) = GetCycleCardGridPosition(i, _isTwoRowCycleLayout);
                if (Grid.GetRow(slot.Card) != targetRow)
                {
                    Grid.SetRow(slot.Card, targetRow);
                }

                if (Grid.GetColumn(slot.Card) != targetColumn)
                {
                    Grid.SetColumn(slot.Card, targetColumn);
                }

                UpdateCycleCardSlot(slot, item, isDefault, dark);
            }
        }
        finally
        {
            _isSyncingCycleCards = false;
        }
    }

    private CycleModeCardSlot CreateCycleModeCardSlot(PerformanceCycleModeItemViewModel item)
    {
        // UpdateCycleCardSlot applies the current theme before the card is shown.
        var cardBgBrush = new SolidColorBrush();
        var cardBorderBrush = new SolidColorBrush();
        var checkCircleFillBrush = new SolidColorBrush();
        var checkCircleStrokeBrush = new SolidColorBrush();
        var checkMarkBrush = new SolidColorBrush();
        var labelBrush = new SolidColorBrush();
        var badgeBgBrush = new SolidColorBrush();
        var badgeBorderBrush = new SolidColorBrush();
        var badgeFgBrush = new SolidColorBrush();
        var moveButtonFgBrush = new SolidColorBrush();

        var card = new Border
        {
            Tag = item.Key,
            Height = 44,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = cardBgBrush,
            BorderBrush = cardBorderBrush,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        ElementCompositionPreview.SetIsTranslationEnabled(card, true);
        AutomationProperties.SetAutomationId(card, "PerformanceCycleCard_" + item.Key);

        var layout = new Grid
        {
            VerticalAlignment = VerticalAlignment.Stretch
        };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var checkIndicator = new Grid
        {
            Width = 16,
            Height = 16,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        var checkCircle = new Ellipse
        {
            Width = 16,
            Height = 16,
            Fill = checkCircleFillBrush,
            Stroke = checkCircleStrokeBrush,
            StrokeThickness = 1.25
        };
        checkIndicator.Children.Add(checkCircle);

        var checkMarkPath = new ShapePath
        {
            Data = CreateCheckMarkGeometry(),
            Stroke = checkMarkBrush,
            StrokeThickness = 1.65,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Visibility = item.IsIncluded ? Visibility.Visible : Visibility.Collapsed,
            Opacity = item.IsIncluded ? 1.0 : 0.0,
            IsHitTestVisible = false
        };
        checkIndicator.Children.Add(checkMarkPath);

        var modeLabel = new TextBlock
        {
            Text = item.Label,
            FontSize = 13,
            FontWeight = item.IsIncluded ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = labelBrush,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var defaultBadgeText = new TextBlock
        {
            Text = ResourceStringService.GetString("Battery.Cycle.DefaultBadge", "Default"),
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = badgeFgBrush,
            VerticalAlignment = VerticalAlignment.Center
        };

        var defaultBadge = new Border
        {
            Margin = new Thickness(5, 0, 0, 0),
            Padding = new Thickness(5, 1, 5, 1.5),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Background = badgeBgBrush,
            BorderBrush = badgeBorderBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            Child = defaultBadgeText
        };

        var labelRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(modeLabel, 0);
        Grid.SetColumn(defaultBadge, 1);
        labelRow.Children.Add(modeLabel);
        labelRow.Children.Add(defaultBadge);

        var toggleContent = new Grid
        {
            ColumnSpacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        toggleContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toggleContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(checkIndicator, 0);
        Grid.SetColumn(labelRow, 1);
        toggleContent.Children.Add(checkIndicator);
        toggleContent.Children.Add(labelRow);

        var toggleButton = new CycleToggleButton
        {
            Tag = item.Key,
            Style = (Style)Resources["CycleToggleAreaButtonStyle"],
            Padding = new Thickness(10, 0, 2, 0),
            CornerRadius = new CornerRadius(7, 0, 0, 7),
            IsChecked = item.IsIncluded,
            IsEnabled = item.CanChangeInclusion,
            Content = toggleContent
        };
        toggleButton.SetInteractiveCursor(item.CanChangeInclusion);
        AutomationProperties.SetAutomationId(toggleButton, "PerformanceCycleCheckBox_" + item.Key);
        AutomationProperties.SetName(toggleButton, item.Label);
        toggleButton.Click += OnCycleToggleClick;
        Grid.SetColumn(toggleButton, 0);
        layout.Children.Add(toggleButton);

        var moveButtonsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 0,
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Visible
        };

        var moveButtonStyle = (Style)Resources["CycleMoveIconButtonStyle"];
        var moveLeftButton = CreateCycleMoveButton(
            item.Key,
            "\uE76B",
            ResourceStringService.GetString("Battery.Cycle.MoveLeftTooltip", "Move earlier"),
            "PerformanceCycleMoveLeft_" + item.Key,
            moveButtonStyle,
            moveButtonFgBrush,
            item.CanMoveUp,
            OnCycleMoveLeftClick);

        var moveRightButton = CreateCycleMoveButton(
            item.Key,
            "\uE76C",
            ResourceStringService.GetString("Battery.Cycle.MoveRightTooltip", "Move later"),
            "PerformanceCycleMoveRight_" + item.Key,
            moveButtonStyle,
            moveButtonFgBrush,
            item.CanMoveDown,
            OnCycleMoveRightClick);

        moveButtonsPanel.Children.Add(moveLeftButton);
        moveButtonsPanel.Children.Add(moveRightButton);

        Grid.SetColumn(moveButtonsPanel, 1);
        layout.Children.Add(moveButtonsPanel);

        card.Child = layout;

        var slot = new CycleModeCardSlot(
            item.Key,
            card,
            cardBgBrush,
            cardBorderBrush,
            checkCircleFillBrush,
            checkCircleStrokeBrush,
            checkMarkBrush,
            labelBrush,
            badgeBgBrush,
            badgeBorderBrush,
            badgeFgBrush,
            moveButtonFgBrush,
            toggleButton,
            checkMarkPath,
            modeLabel,
            defaultBadge,
            defaultBadgeText,
            moveLeftButton,
            moveRightButton);

        toggleButton.PointerEntered += (_, _) =>
        {
            if (slot.ToggleButton.IsEnabled)
            {
                slot.IsToggleHovered = true;
                ApplyCycleCardVisuals(slot);
            }
        };
        toggleButton.PointerExited += (_, _) =>
        {
            if (slot.IsToggleHovered || slot.IsTogglePressed)
            {
                slot.IsToggleHovered = false;
                slot.IsTogglePressed = false;
                ApplyCycleCardVisuals(slot);
            }
        };
        toggleButton.PointerPressed += (_, _) =>
        {
            if (slot.ToggleButton.IsEnabled)
            {
                slot.IsTogglePressed = true;
                ApplyCycleCardVisuals(slot);
            }
        };
        toggleButton.PointerReleased += (_, _) =>
        {
            if (slot.IsTogglePressed)
            {
                slot.IsTogglePressed = false;
                ApplyCycleCardVisuals(slot);
            }
        };
        toggleButton.PointerCanceled += (_, _) =>
        {
            if (slot.IsTogglePressed || slot.IsToggleHovered)
            {
                slot.IsTogglePressed = false;
                slot.IsToggleHovered = false;
                ApplyCycleCardVisuals(slot);
            }
        };
        toggleButton.PointerCaptureLost += (_, _) =>
        {
            if (slot.IsTogglePressed)
            {
                slot.IsTogglePressed = false;
                ApplyCycleCardVisuals(slot);
            }
        };

        return slot;
    }

    private static PathGeometry CreateCheckMarkGeometry()
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(4.4, 8.2),
            IsClosed = false,
            IsFilled = false
        };
        figure.Segments.Add(new LineSegment { Point = new Point(6.9, 10.7) });
        figure.Segments.Add(new LineSegment { Point = new Point(11.6, 5.4) });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static (
        Windows.UI.Color CardBg,
        Windows.UI.Color CardBorder,
        Windows.UI.Color CircleFill,
        Windows.UI.Color CircleStroke,
        Windows.UI.Color LabelColor) ResolveCycleCardColors(
        ElementTheme theme,
        bool included,
        bool hovered,
        bool pressed)
    {
        var dark = theme == ElementTheme.Dark;
        var primary = ThemeResourceHelper.GetColor(theme, "AppTextPrimaryColor");
        var secondary = ThemeResourceHelper.GetColor(theme, "AppTextSecondaryColor");
        var accent = ThemeResourceHelper.GetColor(theme, "SystemAccentColor");

        Windows.UI.Color cardBg;
        Windows.UI.Color cardBorder;
        if (dark)
        {
            if (included)
            {
                var subtleHover = ThemeResourceHelper.GetColor(theme, "AppSubtleBackgroundPointerOverColor");
                var subtlePressed = ThemeResourceHelper.GetColor(theme, "AppSubtleBackgroundPressedColor");
                cardBg = pressed
                    ? subtlePressed
                    : hovered
                        ? ThemeResourceHelper.WithAlpha(subtleHover, 0x9E)
                        : ThemeResourceHelper.WithAlpha(subtleHover, 0x7A);
                cardBorder = hovered
                    ? ThemeResourceHelper.GetColor(theme, "AppStrokePointerOverColor")
                    : ThemeResourceHelper.GetColor(theme, "AppCycleCardBorderColor");
            }
            else
            {
                var subtle = ThemeResourceHelper.GetColor(theme, "AppSubtleBackgroundColor");
                var stroke = ThemeResourceHelper.GetColor(theme, "AppStrokeColor");
                cardBg = pressed
                    ? ThemeResourceHelper.WithAlpha(subtle, 0x3D)
                    : hovered
                        ? ThemeResourceHelper.WithAlpha(subtle, 0x4E)
                        : ThemeResourceHelper.WithAlpha(subtle, 0x2B);
                cardBorder = hovered
                    ? ThemeResourceHelper.WithAlpha(stroke, 0x30)
                    : ThemeResourceHelper.WithAlpha(stroke, 0x1A);
            }
        }
        else
        {
            if (included)
            {
                var white = ThemeResourceHelper.GetColor(theme, "AppBackgroundColor");
                cardBg = pressed
                    ? ThemeResourceHelper.GetColor(theme, "AppButtonBackgroundColor")
                    : hovered
                        ? white
                        : ThemeResourceHelper.WithAlpha(white, 0xEA);
                cardBorder = hovered
                    ? ThemeResourceHelper.GetColor(theme, "AppStrokePointerOverColor")
                    : ThemeResourceHelper.GetColor(theme, "AppCycleCardBorderColor");
            }
            else
            {
                var subtle = ThemeResourceHelper.GetColor(theme, "AppSubtleBackgroundColor");
                var stroke = ThemeResourceHelper.GetColor(theme, "AppStrokeColor");
                cardBg = pressed
                    ? ThemeResourceHelper.GetColor(theme, "AppSubtleBackgroundPressedColor")
                    : hovered
                        ? ThemeResourceHelper.WithAlpha(subtle, 0xB8)
                        : ThemeResourceHelper.WithAlpha(subtle, 0x6E);
                cardBorder = hovered
                    ? ThemeResourceHelper.GetColor(theme, "AppCycleCardBorderColor")
                    : ThemeResourceHelper.WithAlpha(stroke, 0xAD);
            }
        }

        var circleFill = included ? accent : Colors.Transparent;
        var circleStroke = included
            ? accent
            : hovered
                ? ThemeResourceHelper.WithAlpha(secondary, 0xCC)
                : ThemeResourceHelper.WithAlpha(secondary, dark ? (byte)0x72 : (byte)0x7A);
        var labelColor = included
            ? primary
            : ThemeResourceHelper.WithAlpha(secondary, 0xBA);

        return (cardBg, cardBorder, circleFill, circleStroke, labelColor);
    }

    private static void ApplyCycleCardVisuals(CycleModeCardSlot slot)
    {
        if (!slot.HasInitializedVisuals)
        {
            return;
        }

        var theme = slot.LastDark ? ElementTheme.Dark : ElementTheme.Light;
        var included = slot.LastIncluded;
        var isDefault = slot.LastDefault;
        var interactive = slot.ToggleButton.IsEnabled;
        var secondary = ThemeResourceHelper.GetColor(theme, "AppTextSecondaryColor");

        var colors = ResolveCycleCardColors(
            theme,
            included,
            slot.IsToggleHovered && interactive,
            slot.IsTogglePressed && interactive);

        slot.CardBackgroundBrush.Color = colors.CardBg;
        slot.CardBorderBrush.Color = colors.CardBorder;
        slot.CheckCircleFillBrush.Color = colors.CircleFill;
        slot.CheckCircleStrokeBrush.Color = colors.CircleStroke;

        // Apply checkmark visibility and contrast directly (no Storyboard HoldEnd locks).
        slot.CheckMarkBrush.Color = ThemeResourceHelper.GetColor(theme, "AppTextOnAccentPrimaryColor");
        slot.CheckMarkPath.Visibility = included ? Visibility.Visible : Visibility.Collapsed;
        slot.CheckMarkPath.Opacity = included ? 1.0 : 0.0;

        slot.LabelBrush.Color = colors.LabelColor;
        slot.ModeLabel.FontWeight = included ? FontWeights.SemiBold : FontWeights.Normal;

        slot.BadgeBgBrush.Color = ThemeResourceHelper.GetColor(theme, "AppAccentTintSubtleColor");
        slot.BadgeBorderBrush.Color = ThemeResourceHelper.GetColor(theme, "AppAccentBorderSubtleColor");
        slot.BadgeFgBrush.Color = ThemeResourceHelper.GetColor(theme, "AppAccentTextColor");
        slot.DefaultBadge.Visibility = isDefault ? Visibility.Visible : Visibility.Collapsed;
        slot.DefaultBadge.Opacity = isDefault ? 1.0 : 0.0;

        slot.MoveButtonFgBrush.Color = included
            ? ThemeResourceHelper.WithAlpha(secondary, slot.LastDark ? (byte)0xB8 : (byte)0xC8)
            : ThemeResourceHelper.WithAlpha(secondary, slot.LastDark ? (byte)0x8C : (byte)0x94);
    }

    private static void UpdateCycleCardSlot(
        CycleModeCardSlot slot,
        PerformanceCycleModeItemViewModel item,
        bool isDefault,
        bool dark)
    {
        if (!item.CanChangeInclusion)
        {
            slot.IsToggleHovered = false;
            slot.IsTogglePressed = false;
        }

        if (slot.ToggleButton.IsChecked != item.IsIncluded)
        {
            slot.ToggleButton.IsChecked = item.IsIncluded;
        }

        if (slot.ToggleButton.IsEnabled != item.CanChangeInclusion || !slot.HasInitializedVisuals)
        {
            slot.ToggleButton.IsEnabled = item.CanChangeInclusion;
            slot.ToggleButton.SetInteractiveCursor(item.CanChangeInclusion);
            var lockTip = item.CanChangeInclusion
                ? null
                : ResourceStringService.GetString("Battery.Cycle.KeepOneTooltip", "At least one mode must remain enabled");
            ToolTipService.SetToolTip(slot.Card, lockTip);
            AutomationProperties.SetHelpText(slot.ToggleButton, lockTip ?? string.Empty);
        }

        slot.ModeLabel.Text = item.Label;
        AutomationProperties.SetName(slot.ToggleButton, item.Label);
        slot.DefaultBadgeText.Text = ResourceStringService.GetString("Battery.Cycle.DefaultBadge", "Default");

        slot.MoveLeftButton.IsEnabled = item.CanMoveUp;
        slot.MoveLeftButton.SetInteractiveCursor(item.CanMoveUp);
        slot.MoveRightButton.IsEnabled = item.CanMoveDown;
        slot.MoveRightButton.SetInteractiveCursor(item.CanMoveDown);

        slot.HasInitializedVisuals = true;
        slot.LastIncluded = item.IsIncluded;
        slot.LastDefault = isDefault;
        slot.LastDark = dark;

        ApplyCycleCardVisuals(slot);
    }

    private void AnimateCycleCardReorder(string movedKey, Action reorderAction)
    {
        var items = Controller.PerformanceCycleModeItems;
        var count = items.Count;
        if (count == 0)
        {
            return;
        }

        // FLIP Step 1 (First): capture pure layout slot positions via ActualOffset (never polluted by transforms)
        // plus any in-flight Composition Translation so rapid consecutive clicks glide smoothly from current visual position.
        var oldIndexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var oldVisualPosByKey = new Dictionary<string, Vector2>(StringComparer.OrdinalIgnoreCase);
        var slotPosByIndex = new Vector2[count];

        for (var i = 0; i < count; i++)
        {
            var key = items[i].Key;
            oldIndexByKey[key] = i;

            if (_cycleCardSlots.TryGetValue(key, out var slot))
            {
                var layoutPos = new Vector2(slot.Card.ActualOffset.X, slot.Card.ActualOffset.Y);
                slotPosByIndex[i] = layoutPos;

                var visual = ElementCompositionPreview.GetElementVisual(slot.Card);
                var currentTx = 0f;
                var currentTy = 0f;
                if (visual.Properties.TryGetVector3("Translation", out var currentTranslation) == Microsoft.UI.Composition.CompositionGetValueStatus.Succeeded)
                {
                    currentTx = currentTranslation.X;
                    currentTy = currentTranslation.Y;
                }

                oldVisualPosByKey[key] = new Vector2(layoutPos.X + currentTx, layoutPos.Y + currentTy);
            }
        }

        // FLIP Step 2 (Last): mutate order and update Grid.Row/Grid.Column & slot visuals in place without racing UpdateLayout().
        _isMutatingCycleItems = true;
        try
        {
            reorderAction();
        }
        finally
        {
            _isMutatingCycleItems = false;
        }

        SyncPerformanceCycleStripUi();

        // FLIP Step 3 & 4 (Invert & Play): animate GPU Composition "Translation" deterministically for every moved card (1x4 or 2x2).
        var updatedItems = Controller.PerformanceCycleModeItems;
        var updatedCount = updatedItems.Count;
        var fallbackStepX = PerformanceCycleStripGrid.ActualWidth > 0
            ? (float)(PerformanceCycleStripGrid.ActualWidth / (_isTwoRowCycleLayout ? 2d : Math.Max(1, updatedCount)))
            : 220f;
        var fallbackStepY = 52f;

        for (var newIndex = 0; newIndex < updatedCount; newIndex++)
        {
            var key = updatedItems[newIndex].Key;
            if (!_cycleCardSlots.TryGetValue(key, out var slot) ||
                !oldIndexByKey.TryGetValue(key, out var oldIndex))
            {
                continue;
            }

            if (newIndex == oldIndex)
            {
                Canvas.SetZIndex(slot.Card, 0);
                continue;
            }

            var targetPos = slotPosByIndex[newIndex];
            var startPos = oldVisualPosByKey.TryGetValue(key, out var capturedVisualPos)
                ? capturedVisualPos
                : slotPosByIndex[oldIndex];
            var deltaX = startPos.X - targetPos.X;
            var deltaY = startPos.Y - targetPos.Y;
            if (Math.Abs(deltaX) < 1f && Math.Abs(deltaY) < 1f)
            {
                var (oldRow, oldCol) = GetCycleCardGridPosition(oldIndex, _isTwoRowCycleLayout);
                var (newRow, newCol) = GetCycleCardGridPosition(newIndex, _isTwoRowCycleLayout);
                deltaX = ((oldCol - newCol) / 2f) * fallbackStepX;
                deltaY = (oldRow - newRow) * fallbackStepY;
            }

            Canvas.SetZIndex(slot.Card, string.Equals(key, movedKey, StringComparison.OrdinalIgnoreCase) ? 2 : 1);

            var visual = ElementCompositionPreview.GetElementVisual(slot.Card);
            var compositor = visual.Compositor;
            var startDelta = new Vector3(deltaX, deltaY, 0f);
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", startDelta);

            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
            var slideAnimation = compositor.CreateVector3KeyFrameAnimation();
            slideAnimation.Duration = TimeSpan.FromMilliseconds(240);
            slideAnimation.InsertKeyFrame(0f, startDelta);
            slideAnimation.InsertKeyFrame(1f, Vector3.Zero, ease);
            visual.StartAnimation("Translation", slideAnimation);
        }
    }

    private static CycleActionButton CreateCycleMoveButton(
        string modeKey,
        string glyph,
        string tooltip,
        string automationId,
        Style style,
        SolidColorBrush foregroundBrush,
        bool isEnabled,
        RoutedEventHandler clickHandler)
    {
        var button = new CycleActionButton
        {
            Tag = modeKey,
            Style = style,
            Foreground = foregroundBrush,
            IsEnabled = isEnabled,
            Content = new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons"),
                Glyph = glyph,
                FontSize = 10
            }
        };
        button.SetInteractiveCursor(isEnabled);
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, tooltip);
        ToolTipService.SetToolTip(button, tooltip);
        button.Click += clickHandler;
        return button;
    }

    private void OnCycleToggleClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isMutatingCycleItems || _isSyncingCycleCards ||
            sender is not ToggleButton { Tag: string modeKey } toggleButton)
        {
            return;
        }

        _isMutatingCycleItems = true;
        try
        {
            Controller.SetPerformanceCycleModeIncluded(modeKey, toggleButton.IsChecked == true);
        }
        finally
        {
            _isMutatingCycleItems = false;
        }

        SyncPerformanceCycleStripUi();
    }

    private void OnCycleMoveLeftClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isMutatingCycleItems ||
            sender is not FrameworkElement { Tag: string modeKey })
        {
            return;
        }

        AnimateCycleCardReorder(modeKey, () => Controller.MovePerformanceCycleModeUp(modeKey));
    }

    private void OnCycleMoveRightClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isMutatingCycleItems ||
            sender is not FrameworkElement { Tag: string modeKey })
        {
            return;
        }

        AnimateCycleCardReorder(modeKey, () => Controller.MovePerformanceCycleModeDown(modeKey));
    }

    private static UIElement CreatePerformanceModeIcon(string? modeKey, double fontSize, Brush? foreground = null)
    {
        var normalized = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(modeKey);
        if (string.Equals(normalized, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase))
        {
            return CreatePowerSaverBatteryLeafIcon(fontSize + 2d, foreground);
        }

        var icon = new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            Glyph = GetPerformanceModeGlyph(normalized),
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (foreground is not null)
        {
            icon.Foreground = foreground;
        }

        return icon;
    }

    private static Viewbox CreatePowerSaverBatteryLeafIcon(double size, Brush? strokeBrush = null)
    {
        var canvas = new Canvas
        {
            Width = 24,
            Height = 24
        };

        var body = new Rectangle
        {
            Width = 16.4,
            Height = 11.6,
            RadiusX = 2.5,
            RadiusY = 2.5,
            Stroke = strokeBrush,
            StrokeThickness = 1.65,
            StrokeLineJoin = PenLineJoin.Round
        };
        Canvas.SetLeft(body, 2.4);
        Canvas.SetTop(body, 6.2);
        canvas.Children.Add(body);

        var terminal = new Line
        {
            X1 = 21.1,
            Y1 = 9.9,
            X2 = 21.1,
            Y2 = 14.1,
            Stroke = strokeBrush,
            StrokeThickness = 1.75,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        canvas.Children.Add(terminal);

        var leafFigure = new PathFigure
        {
            StartPoint = new Point(7.7, 14.3),
            IsClosed = true,
            IsFilled = false
        };
        leafFigure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(7.9, 10.8),
            Point2 = new Point(10.4, 9.0),
            Point3 = new Point(14.1, 9.0)
        });
        leafFigure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(14.0, 12.7),
            Point2 = new Point(12.1, 14.8),
            Point3 = new Point(8.9, 14.8)
        });
        leafFigure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(8.35, 14.8),
            Point2 = new Point(7.95, 14.6),
            Point3 = new Point(7.7, 14.3)
        });

        var leafGeometry = new PathGeometry();
        leafGeometry.Figures.Add(leafFigure);

        var leaf = new ShapePath
        {
            Data = leafGeometry,
            Stroke = strokeBrush,
            StrokeThickness = 1.45,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        canvas.Children.Add(leaf);

        var stem = new Line
        {
            X1 = 7.2,
            Y1 = 14.8,
            X2 = 7.8,
            Y2 = 14.2,
            Stroke = strokeBrush,
            StrokeThickness = 1.35,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        canvas.Children.Add(stem);

        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Child = canvas
        };
    }

    private static string GetPerformanceModeGlyph(string? modeKey)
    {
        var normalized = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(modeKey);
        return normalized switch
        {
            var key when string.Equals(key, BatteryControlCatalog.Silent, StringComparison.OrdinalIgnoreCase) => "\uE708",
            var key when string.Equals(key, BatteryControlCatalog.Extreme, StringComparison.OrdinalIgnoreCase) => "\uE945",
            _ => "\uF1BA"
        };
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
        var theme = ThemeResourceHelper.ResolveTheme(this);
        var fillColor = ThemeResourceHelper.GetHexColor(theme, "AppCatArtTintColor");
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

        if (!_isActive || ThemeResourceHelper.ResolveTheme(this) != theme)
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
        foreach (var button in _batterySaverPillButtons)
        {
            var value = ParseIntTag(button.Tag, BatteryControlCatalog.AutoSwitchNeverThreshold);
            var selected = value == thresholdPercent;
            button.IsEnabled = enabled;
            ApplySegmentedPillVisualState(button, selected, enabled);
        }

        BatterySaverSegmentedTrack.Opacity = enabled ? 1.0 : 0.65;
    }

    private void SyncChargeLimitPillsUi(int chargeLimitPercent, bool enabled)
    {
        var normalized = BatteryControlCatalog.NormalizeChargeLimitPercent(chargeLimitPercent);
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
            ApplySegmentedPillVisualState(button, selected, enabled);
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

    private void ApplySegmentedPillVisualState(Button button, bool selected, bool enabled)
    {
        var theme = ThemeResourceHelper.ResolveTheme(this);

        if (selected)
        {
            button.Background = ThemeResourceHelper.GetBrush(theme, "AppAccentTintColor");
            button.BorderBrush = ThemeResourceHelper.GetBrush(theme, "AppAccentBorderColor");
            button.Foreground = ThemeResourceHelper.GetBrush(theme, "AppAccentTextColor");
            button.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            button.Background = new SolidColorBrush(Colors.Transparent);
            button.BorderBrush = new SolidColorBrush(Colors.Transparent);
            button.Foreground = ThemeResourceHelper.GetBrush(theme, "AppTextSecondaryColor");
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

    private static object CreatePerformanceModeButtonContent(string label, string modeKey)
    {
        var content = new Grid { ColumnSpacing = 0 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var indicator = new Border
        {
            Width = 3,
            Background = new SolidColorBrush(Colors.Transparent),
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(3, 7, 0, 7)
        };
        content.Children.Add(indicator);

        var body = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(6, 8, 12, 8)
        };
        Grid.SetColumn(body, 1);
        body.Children.Add(CreatePerformanceModeIcon(modeKey, 14));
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
        var theme = ThemeResourceHelper.ResolveTheme(this);
        var modePrefix = GetPerformanceModeTokenPrefix(button.Tag as string);
        var active = selected && enabled;

        button.BorderThickness = new Thickness(1);
        if (active)
        {
            button.BorderBrush = ThemeResourceHelper.GetBrush(theme, modePrefix + "BorderColor");
            button.Background = ThemeResourceHelper.GetBrush(theme, modePrefix + "BackgroundColor");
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
            indicator.Background = active
                ? ThemeResourceHelper.GetBrush(theme, modePrefix + "AccentColor")
                : new SolidColorBrush(Colors.Transparent);
        }

        if (content.Children[1] is StackPanel body)
        {
            var neutralPrimaryBrush = ThemeResourceHelper.GetBrush(theme, "AppTextPrimaryColor");
            var neutralSecondaryBrush = ThemeResourceHelper.GetBrush(theme, "AppTextSecondaryColor");
            var disabledBrush = ThemeResourceHelper.GetBrush(theme, "AppTextDisabledColor");
            var activeAccentBrush = ThemeResourceHelper.GetBrush(theme, modePrefix + "AccentColor");
            var activeTextBrush = ThemeResourceHelper.GetBrush(theme, modePrefix + "ForegroundColor");

            foreach (var child in body.Children)
            {
                var iconBrush = !enabled ? disabledBrush
                    : active ? activeAccentBrush : neutralSecondaryBrush;
                switch (child)
                {
                    case TextBlock textBlock:
                        textBlock.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                        textBlock.Foreground = !enabled ? disabledBrush
                            : active ? activeTextBrush : neutralPrimaryBrush;
                        break;
                    case FontIcon icon:
                        icon.Foreground = iconBrush;
                        break;
                    case Viewbox { Child: Canvas vectorCanvas }:
                        foreach (var shape in vectorCanvas.Children.OfType<Shape>())
                        {
                            shape.Stroke = iconBrush;
                        }
                        break;
                }
            }
        }
    }

    private static string GetPerformanceModeTokenPrefix(string? modeKey) =>
        BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(modeKey) switch
        {
            BatteryControlCatalog.Battery => "PerfModeBattery",
            BatteryControlCatalog.Silent => "PerfModeSilent",
            BatteryControlCatalog.Extreme => "PerfModeExtreme",
            _ => "PerfModeSmart"
        };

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

    private sealed class CycleToggleButton : ToggleButton
    {
        private bool _isHandCursor;

        public void SetInteractiveCursor(bool interactive)
        {
            if (_isHandCursor == interactive)
            {
                return;
            }

            _isHandCursor = interactive;
            ProtectedCursor = interactive ? InputSystemCursor.Create(InputSystemCursorShape.Hand) : null;
        }
    }

    private sealed class CycleActionButton : Button
    {
        private bool _isHandCursor;

        public void SetInteractiveCursor(bool interactive)
        {
            if (_isHandCursor == interactive)
            {
                return;
            }

            _isHandCursor = interactive;
            ProtectedCursor = interactive ? InputSystemCursor.Create(InputSystemCursorShape.Hand) : null;
        }
    }

    private sealed class CycleModeCardSlot(
        string key,
        Border card,
        SolidColorBrush cardBackgroundBrush,
        SolidColorBrush cardBorderBrush,
        SolidColorBrush checkCircleFillBrush,
        SolidColorBrush checkCircleStrokeBrush,
        SolidColorBrush checkMarkBrush,
        SolidColorBrush labelBrush,
        SolidColorBrush badgeBgBrush,
        SolidColorBrush badgeBorderBrush,
        SolidColorBrush badgeFgBrush,
        SolidColorBrush moveButtonFgBrush,
        CycleToggleButton toggleButton,
        ShapePath checkMarkPath,
        TextBlock modeLabel,
        Border defaultBadge,
        TextBlock defaultBadgeText,
        CycleActionButton moveLeftButton,
        CycleActionButton moveRightButton)
    {
        public string Key { get; } = key;
        public Border Card { get; } = card;
        public SolidColorBrush CardBackgroundBrush { get; } = cardBackgroundBrush;
        public SolidColorBrush CardBorderBrush { get; } = cardBorderBrush;
        public SolidColorBrush CheckCircleFillBrush { get; } = checkCircleFillBrush;
        public SolidColorBrush CheckCircleStrokeBrush { get; } = checkCircleStrokeBrush;
        public SolidColorBrush CheckMarkBrush { get; } = checkMarkBrush;
        public SolidColorBrush LabelBrush { get; } = labelBrush;
        public SolidColorBrush BadgeBgBrush { get; } = badgeBgBrush;
        public SolidColorBrush BadgeBorderBrush { get; } = badgeBorderBrush;
        public SolidColorBrush BadgeFgBrush { get; } = badgeFgBrush;
        public SolidColorBrush MoveButtonFgBrush { get; } = moveButtonFgBrush;
        public CycleToggleButton ToggleButton { get; } = toggleButton;
        public ShapePath CheckMarkPath { get; } = checkMarkPath;
        public TextBlock ModeLabel { get; } = modeLabel;
        public Border DefaultBadge { get; } = defaultBadge;
        public TextBlock DefaultBadgeText { get; } = defaultBadgeText;
        public CycleActionButton MoveLeftButton { get; } = moveLeftButton;
        public CycleActionButton MoveRightButton { get; } = moveRightButton;
        public bool HasInitializedVisuals { get; set; }
        public bool LastIncluded { get; set; }
        public bool LastDefault { get; set; }
        public bool LastDark { get; set; }
        public bool IsToggleHovered { get; set; }
        public bool IsTogglePressed { get; set; }
    }
}
