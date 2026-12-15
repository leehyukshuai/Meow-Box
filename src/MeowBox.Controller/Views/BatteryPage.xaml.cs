using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using MeowBox.Controller.Services;
using MeowBox.Controller.ViewModels;
using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Controller.Views;

public sealed partial class BatteryPage : Page
{
    private const double CompactOverviewThresholdDip = 600d;
    private const string PerformanceCatLightFill = "#4F463E";
    private const string PerformanceCatDarkFill = "#D6DEE9";
    private const double PerformanceCatLightOpacity = 0.22;
    private const double PerformanceCatDarkOpacity = 0.28;
    private const int PowerStatusRefreshIntervalSeconds = 15;
    private const int PowerChangeWorkerSyncDebounceMs = 450;

    private bool _isLoading;
    private bool _isActive;
    private bool _isApplyingChargeLimit;
    private bool _isMutatingCycleItems;
    private bool _isSyncingCycleCards;
    private int? _requestedChargeLimitPercent;
    private CancellationTokenSource? _pageLifetimeCts;
    private CancellationTokenSource? _powerSyncDebounceCts;
    private IDisposable? _powerStatusSubscription;
    private DispatcherQueueTimer? _powerRefreshTimer;

    private readonly Dictionary<string, CycleModeCardSlot> _cycleCardSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FontIcon> _cycleConnectorIcons = new();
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
        Controller.PerformanceCycleModeItems.CollectionChanged += OnPerformanceCycleItemsChanged;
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

    private void OnPerformanceCycleItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isActive && !_isMutatingCycleItems)
        {
            DispatcherQueue.TryEnqueue(() => SyncPerformanceCycleStripUi(animateChanges: false));
        }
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
        var batterySaverBadgeLabel = ResourceStringService.GetString("Battery.Performance.BatterySaverActiveBadge", "Battery saver active");
        BatterySaverActiveBadgeTextBlock.Text = batterySaverBadgeLabel;
        ExitBatterySaverButton.Content = ResourceStringService.GetString("Battery.Performance.ExitSaver", "Exit battery saver");
        BatterySaverCardActiveBadgeTextBlock.Text = batterySaverBadgeLabel;

        BatterySaverPillNever.Content = ResourceStringService.GetString("SwitchToBatteryModeOnDcNeverItem.Content", "Never");
        BatterySaverPillAlways.Content = ResourceStringService.GetString("SwitchToBatteryModeOnDcAlwaysItem.Content", "Always");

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
        PerformanceSilentButton.IsEnabled = controlsEnabled;
        PerformanceSmartButton.IsEnabled = controlsEnabled;
        PerformanceExtremeButton.IsEnabled = controlsEnabled;
        ExitBatterySaverButton.IsEnabled = controlsEnabled;

        SyncPerformanceModeSelectionUi(canShowBatteryControls
            ? Controller.CurrentPerformanceSelectionKey
            : BatteryControlCatalog.Smart);
        SyncPerformanceCycleStripUi(animateChanges: false);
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

        ExitBatterySaverButton.IsEnabled = false;
        var response = await new WorkerPipeClient().SendAsync(
            new WorkerRequest { Command = WorkerCommandType.ExitBatterySaver }, 2500);
        if (!_isActive)
        {
            return;
        }

        if (response is { Success: true, Battery: { } battery })
        {
            SyncPerformanceModeSelectionUi(battery.SelectedPerformanceModeKey);
            ScheduleSilentWorkerBatteryRefresh();
        }
        else
        {
            SyncState();
            await ShowMessageAsync(
                ResourceStringService.GetString("Battery.Error.CouldNotChangePerformance", "Could not change performance mode"),
                response?.Error ?? ResourceStringService.GetString("Battery.Status.CouldNotChangePerformance", "Could not change the performance mode."));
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

    private void EnsureCycleCardsCreated(IReadOnlyList<PerformanceCycleModeItemViewModel> items, bool dark)
    {
        var count = Math.Min(items.Count, 3);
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
            var slot = CreateCycleModeCardSlot(item, dark);
            _cycleCardSlots[item.Key] = slot;
            Grid.SetColumn(slot.Card, i * 2);
            PerformanceCycleStripGrid.Children.Add(slot.Card);

            if (i < count - 1)
            {
                var connector = new FontIcon
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons"),
                    Glyph = "\uE72A",
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 2, 0),
                    IsHitTestVisible = false
                };
                Grid.SetColumn(connector, (i * 2) + 1);
                PerformanceCycleStripGrid.Children.Add(connector);
                _cycleConnectorIcons.Add(connector);
            }
        }
    }

    private void SyncPerformanceCycleStripUi(bool animateChanges)
    {
        var items = Controller.PerformanceCycleModeItems;
        var count = Math.Min(items.Count, 3);
        if (count == 0)
        {
            return;
        }

        var dark = ActualTheme == ElementTheme.Dark;
        EnsureCycleCardsCreated(items, dark);

        var firstIncludedIndex = -1;
        for (var i = 0; i < count; i++)
        {
            if (items[i].IsIncluded)
            {
                firstIncludedIndex = i;
                break;
            }
        }

        var arrowBrush = new SolidColorBrush(dark
            ? ColorHelper.FromArgb(165, 195, 202, 213)
            : ColorHelper.FromArgb(165, 96, 104, 115));
        for (var i = 0; i < _cycleConnectorIcons.Count; i++)
        {
            _cycleConnectorIcons[i].Foreground = arrowBrush;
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
                var targetColumn = i * 2;
                if (Grid.GetColumn(slot.Card) != targetColumn)
                {
                    Grid.SetColumn(slot.Card, targetColumn);
                }

                UpdateCycleCardSlot(slot, item, isDefault, dark, animateChanges);
            }
        }
        finally
        {
            _isSyncingCycleCards = false;
        }
    }

    private CycleModeCardSlot CreateCycleModeCardSlot(PerformanceCycleModeItemViewModel item, bool dark)
    {
        var accentColor = GetPerformanceModeAccentColor(item.Key);
        var cardBgBrush = new SolidColorBrush(Colors.Transparent);
        var cardBorderBrush = new SolidColorBrush(Colors.Transparent);
        var iconBrush = new SolidColorBrush(accentColor);
        var labelBrush = new SolidColorBrush(dark
            ? ColorHelper.FromArgb(255, 243, 246, 250)
            : ColorHelper.FromArgb(255, 34, 38, 45));
        var badgeBgBrush = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)48 : (byte)32, accentColor.R, accentColor.G, accentColor.B));
        var badgeFgBrush = new SolidColorBrush(dark
            ? BlendColor(accentColor, Colors.White, 0.35)
            : BlendColor(accentColor, Colors.Black, 0.28));
        var moveButtonFgBrush = new SolidColorBrush(dark
            ? ColorHelper.FromArgb(210, 195, 202, 213)
            : ColorHelper.FromArgb(210, 96, 104, 115));

        var card = new Border
        {
            Tag = item.Key,
            MinHeight = 42,
            Padding = new Thickness(8, 5, 6, 5),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = cardBgBrush,
            BorderBrush = cardBorderBrush,
            Opacity = item.IsIncluded ? 1.0 : 0.58,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        ElementCompositionPreview.SetIsTranslationEnabled(card, true);
        AutomationProperties.SetAutomationId(card, "PerformanceCycleCard_" + item.Key);

        var layout = new Grid
        {
            ColumnSpacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var checkBox = new CheckBox
        {
            Tag = item.Key,
            IsChecked = item.IsIncluded,
            IsEnabled = item.CanChangeInclusion,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(checkBox, "PerformanceCycleCheckBox_" + item.Key);
        AutomationProperties.SetName(checkBox, item.Label);
        checkBox.Checked += OnCycleCheckBoxChanged;
        checkBox.Unchecked += OnCycleCheckBoxChanged;
        Grid.SetColumn(checkBox, 0);
        layout.Children.Add(checkBox);

        var centerContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        var modeIcon = new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            Glyph = GetPerformanceModeGlyph(item.Key),
            FontSize = 13,
            Foreground = iconBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        centerContent.Children.Add(modeIcon);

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
        centerContent.Children.Add(modeLabel);

        var defaultBadgeText = new TextBlock
        {
            Text = ResourceStringService.GetString("Battery.Cycle.DefaultBadge", "Default"),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = badgeFgBrush,
            VerticalAlignment = VerticalAlignment.Center
        };

        var defaultBadge = new Border
        {
            Padding = new Thickness(5, 1, 5, 1),
            CornerRadius = new CornerRadius(4),
            Background = badgeBgBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            Child = defaultBadgeText
        };
        centerContent.Children.Add(defaultBadge);

        Grid.SetColumn(centerContent, 1);
        layout.Children.Add(centerContent);

        var moveButtonsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };

        var moveLeftButton = CreateCycleMoveButton(
            item.Key,
            "\uE76B",
            ResourceStringService.GetString("Battery.Cycle.MoveLeftTooltip", "Move earlier"),
            "PerformanceCycleMoveLeft_" + item.Key,
            moveButtonFgBrush,
            item.CanMoveUp,
            OnCycleMoveLeftClick);

        var moveRightButton = CreateCycleMoveButton(
            item.Key,
            "\uE76C",
            ResourceStringService.GetString("Battery.Cycle.MoveRightTooltip", "Move later"),
            "PerformanceCycleMoveRight_" + item.Key,
            moveButtonFgBrush,
            item.CanMoveDown,
            OnCycleMoveRightClick);

        moveButtonsPanel.Children.Add(moveLeftButton);
        moveButtonsPanel.Children.Add(moveRightButton);

        Grid.SetColumn(moveButtonsPanel, 2);
        layout.Children.Add(moveButtonsPanel);

        card.Child = layout;

        return new CycleModeCardSlot(
            item.Key,
            card,
            cardBgBrush,
            cardBorderBrush,
            iconBrush,
            labelBrush,
            badgeBgBrush,
            badgeFgBrush,
            moveButtonFgBrush,
            checkBox,
            modeLabel,
            defaultBadge,
            defaultBadgeText,
            moveLeftButton,
            moveRightButton);
    }

    private void UpdateCycleCardSlot(
        CycleModeCardSlot slot,
        PerformanceCycleModeItemViewModel item,
        bool isDefault,
        bool dark,
        bool animate)
    {
        var accentColor = GetPerformanceModeAccentColor(item.Key);
        var primaryTextColor = dark
            ? ColorHelper.FromArgb(255, 243, 246, 250)
            : ColorHelper.FromArgb(255, 34, 38, 45);
        var mutedTextColor = dark
            ? ColorHelper.FromArgb(185, 195, 202, 213)
            : ColorHelper.FromArgb(185, 96, 104, 115);

        Windows.UI.Color targetBg;
        Windows.UI.Color targetBorder;
        if (item.IsIncluded)
        {
            var bgAlpha = isDefault ? (dark ? (byte)38 : (byte)26) : (dark ? (byte)22 : (byte)16);
            var borderAlpha = isDefault ? (dark ? (byte)165 : (byte)145) : (dark ? (byte)105 : (byte)95);
            targetBg = ColorHelper.FromArgb(bgAlpha, accentColor.R, accentColor.G, accentColor.B);
            targetBorder = ColorHelper.FromArgb(borderAlpha, accentColor.R, accentColor.G, accentColor.B);
        }
        else
        {
            targetBg = dark
                ? ColorHelper.FromArgb(78, 32, 37, 45)
                : ColorHelper.FromArgb(115, 232, 237, 244);
            targetBorder = dark
                ? ColorHelper.FromArgb(85, 92, 102, 118)
                : ColorHelper.FromArgb(120, 178, 188, 202);
        }

        var targetOpacity = item.IsIncluded ? 1.0 : 0.58;
        var targetIconColor = item.IsIncluded ? accentColor : mutedTextColor;
        var targetLabelColor = item.IsIncluded ? primaryTextColor : mutedTextColor;

        // Only mutate properties that actually changed so untouched cards never flicker!
        if (slot.IncludeCheckBox.IsChecked != item.IsIncluded)
        {
            slot.IncludeCheckBox.IsChecked = item.IsIncluded;
        }

        if (slot.IncludeCheckBox.IsEnabled != item.CanChangeInclusion)
        {
            slot.IncludeCheckBox.IsEnabled = item.CanChangeInclusion;
            ToolTipService.SetToolTip(
                slot.IncludeCheckBox,
                item.CanChangeInclusion
                    ? null
                    : ResourceStringService.GetString("Battery.Cycle.KeepOneTooltip", "At least one mode must remain enabled"));
        }

        slot.ModeLabel.Text = item.Label;
        slot.ModeLabel.FontWeight = item.IsIncluded ? FontWeights.SemiBold : FontWeights.Normal;
        slot.DefaultBadgeText.Text = ResourceStringService.GetString("Battery.Cycle.DefaultBadge", "Default");
        slot.BadgeBgBrush.Color = ColorHelper.FromArgb(dark ? (byte)48 : (byte)32, accentColor.R, accentColor.G, accentColor.B);
        slot.BadgeFgBrush.Color = dark
            ? BlendColor(accentColor, Colors.White, 0.35)
            : BlendColor(accentColor, Colors.Black, 0.28);
        slot.MoveButtonFgBrush.Color = dark
            ? ColorHelper.FromArgb(210, 195, 202, 213)
            : ColorHelper.FromArgb(210, 96, 104, 115);

        slot.MoveLeftButton.IsEnabled = item.CanMoveUp;
        slot.MoveLeftButton.Opacity = item.CanMoveUp ? 1.0 : 0.28;
        slot.MoveRightButton.IsEnabled = item.CanMoveDown;
        slot.MoveRightButton.Opacity = item.CanMoveDown ? 1.0 : 0.28;

        var visualStateChanged = !slot.HasInitializedVisuals ||
            slot.LastIncluded != item.IsIncluded ||
            slot.LastDefault != isDefault ||
            slot.LastDark != dark;

        if (!visualStateChanged)
        {
            return;
        }

        var shouldAnimate = animate && slot.HasInitializedVisuals && slot.LastDark == dark;
        slot.HasInitializedVisuals = true;
        slot.LastIncluded = item.IsIncluded;
        slot.LastDefault = isDefault;
        slot.LastDark = dark;

        slot.ActiveStateStoryboard?.Stop();
        slot.ActiveStateStoryboard = null;

        if (!shouldAnimate)
        {
            slot.Card.Opacity = targetOpacity;
            slot.CardBackgroundBrush.Color = targetBg;
            slot.CardBorderBrush.Color = targetBorder;
            slot.IconBrush.Color = targetIconColor;
            slot.LabelBrush.Color = targetLabelColor;
            slot.DefaultBadge.Visibility = isDefault ? Visibility.Visible : Visibility.Collapsed;
            slot.DefaultBadge.Opacity = isDefault ? 1.0 : 0.0;
            return;
        }

        // Smooth 200ms CubicEase transition for opacity, tint background, border, icon, label, and default badge.
        var duration = new Duration(TimeSpan.FromMilliseconds(200));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var storyboard = new Storyboard();

        var opacityAnim = new DoubleAnimation
        {
            To = targetOpacity,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(opacityAnim, slot.Card);
        Storyboard.SetTargetProperty(opacityAnim, nameof(UIElement.Opacity));
        storyboard.Children.Add(opacityAnim);

        AddColorAnimation(storyboard, slot.CardBackgroundBrush, targetBg, duration, ease);
        AddColorAnimation(storyboard, slot.CardBorderBrush, targetBorder, duration, ease);
        AddColorAnimation(storyboard, slot.IconBrush, targetIconColor, duration, ease);
        AddColorAnimation(storyboard, slot.LabelBrush, targetLabelColor, duration, ease);

        if (isDefault)
        {
            slot.DefaultBadge.Visibility = Visibility.Visible;
            var badgeIn = new DoubleAnimation
            {
                To = 1.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(badgeIn, slot.DefaultBadge);
            Storyboard.SetTargetProperty(badgeIn, nameof(UIElement.Opacity));
            storyboard.Children.Add(badgeIn);
        }
        else if (slot.DefaultBadge.Visibility == Visibility.Visible)
        {
            var badgeOut = new DoubleAnimation
            {
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(160)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(badgeOut, slot.DefaultBadge);
            Storyboard.SetTargetProperty(badgeOut, nameof(UIElement.Opacity));
            storyboard.Children.Add(badgeOut);
            storyboard.Completed += (_, _) =>
            {
                if (!slot.LastDefault)
                {
                    slot.DefaultBadge.Visibility = Visibility.Collapsed;
                }
            };
        }

        slot.ActiveStateStoryboard = storyboard;
        storyboard.Begin();
    }

    private static void AddColorAnimation(
        Storyboard storyboard,
        SolidColorBrush targetBrush,
        Windows.UI.Color toColor,
        Duration duration,
        EasingFunctionBase ease)
    {
        var anim = new ColorAnimation
        {
            To = toColor,
            Duration = duration,
            EasingFunction = ease,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(anim, targetBrush);
        Storyboard.SetTargetProperty(anim, nameof(SolidColorBrush.Color));
        storyboard.Children.Add(anim);
    }

    private void AnimateCycleCardReorder(string movedKey, Action reorderAction)
    {
        var items = Controller.PerformanceCycleModeItems;
        var count = Math.Min(items.Count, 3);
        if (count == 0)
        {
            return;
        }

        // FLIP Step 1 (First): capture pure layout column X offsets via ActualOffset.X (never polluted by transforms)
        // plus any in-flight Composition Translation.X so rapid consecutive clicks glide smoothly from current visual X.
        var oldIndexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var oldVisualXByKey = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var columnXByIndex = new float[count];

        for (var i = 0; i < count; i++)
        {
            var key = items[i].Key;
            oldIndexByKey[key] = i;

            if (_cycleCardSlots.TryGetValue(key, out var slot))
            {
                var layoutX = slot.Card.ActualOffset.X;
                columnXByIndex[i] = layoutX;

                var visual = ElementCompositionPreview.GetElementVisual(slot.Card);
                var currentTx = 0f;
                if (visual.Properties.TryGetVector3("Translation", out var currentTranslation) == Microsoft.UI.Composition.CompositionGetValueStatus.Succeeded)
                {
                    currentTx = currentTranslation.X;
                }

                oldVisualXByKey[key] = layoutX + currentTx;
            }
        }

        // FLIP Step 2 (Last): mutate order and update Grid.Column & slot visuals in place without racing UpdateLayout().
        _isMutatingCycleItems = true;
        try
        {
            reorderAction();
        }
        finally
        {
            _isMutatingCycleItems = false;
        }

        SyncPerformanceCycleStripUi(animateChanges: true);

        // FLIP Step 3 & 4 (Invert & Play): animate GPU Composition "Translation.X" deterministically for every moved card.
        var updatedItems = Controller.PerformanceCycleModeItems;
        var updatedCount = Math.Min(updatedItems.Count, 3);
        var fallbackStep = PerformanceCycleStripGrid.ActualWidth > 0
            ? (float)(PerformanceCycleStripGrid.ActualWidth / Math.Max(1, updatedCount))
            : 220f;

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

            // All 3 equal '*' columns share deterministic slot X positions; compute exact delta without TransformToVisual drift.
            var targetX = columnXByIndex[newIndex];
            var startX = oldVisualXByKey.TryGetValue(key, out var capturedVisualX)
                ? capturedVisualX
                : columnXByIndex[oldIndex];
            var deltaX = startX - targetX;
            if (Math.Abs(deltaX) < 1f)
            {
                deltaX = (oldIndex - newIndex) * fallbackStep;
            }

            Canvas.SetZIndex(slot.Card, string.Equals(key, movedKey, StringComparison.OrdinalIgnoreCase) ? 2 : 1);

            var visual = ElementCompositionPreview.GetElementVisual(slot.Card);
            var compositor = visual.Compositor;
            visual.StopAnimation("Translation.X");
            visual.Properties.InsertVector3("Translation", new Vector3(deltaX, 0f, 0f));

            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
            var slideAnimation = compositor.CreateScalarKeyFrameAnimation();
            slideAnimation.Duration = TimeSpan.FromMilliseconds(240);
            slideAnimation.InsertKeyFrame(0f, deltaX);
            slideAnimation.InsertKeyFrame(1f, 0f, ease);
            visual.StartAnimation("Translation.X", slideAnimation);
        }
    }

    private static Button CreateCycleMoveButton(
        string modeKey,
        string glyph,
        string tooltip,
        string automationId,
        SolidColorBrush foregroundBrush,
        bool isEnabled,
        RoutedEventHandler clickHandler)
    {
        var button = new Button
        {
            Tag = modeKey,
            Width = 22,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            Foreground = foregroundBrush,
            IsEnabled = isEnabled,
            Opacity = isEnabled ? 1.0 : 0.28,
            VerticalAlignment = VerticalAlignment.Center,
            UseSystemFocusVisuals = false,
            Content = new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons"),
                Glyph = glyph,
                FontSize = 10
            }
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, tooltip);
        ToolTipService.SetToolTip(button, tooltip);
        button.Click += clickHandler;
        return button;
    }

    private void OnCycleCheckBoxChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isMutatingCycleItems || _isSyncingCycleCards || Controller.BatteryControlBusy ||
            sender is not CheckBox { Tag: string modeKey } checkBox)
        {
            return;
        }

        _isMutatingCycleItems = true;
        try
        {
            Controller.SetPerformanceCycleModeIncluded(modeKey, checkBox.IsChecked == true);
        }
        finally
        {
            _isMutatingCycleItems = false;
        }

        SyncPerformanceCycleStripUi(animateChanges: true);
    }

    private void OnCycleMoveLeftClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isMutatingCycleItems || Controller.BatteryControlBusy ||
            sender is not FrameworkElement { Tag: string modeKey })
        {
            return;
        }

        AnimateCycleCardReorder(modeKey, () => Controller.MovePerformanceCycleModeUp(modeKey));
    }

    private void OnCycleMoveRightClick(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isMutatingCycleItems || Controller.BatteryControlBusy ||
            sender is not FrameworkElement { Tag: string modeKey })
        {
            return;
        }

        AnimateCycleCardReorder(modeKey, () => Controller.MovePerformanceCycleModeDown(modeKey));
    }

    private static string GetPerformanceModeGlyph(string? modeKey)
    {
        var normalized = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(modeKey);
        return normalized switch
        {
            var key when string.Equals(key, BatteryControlCatalog.Silent, StringComparison.OrdinalIgnoreCase) => "\uE708",
            var key when string.Equals(key, BatteryControlCatalog.Extreme, StringComparison.OrdinalIgnoreCase) => "\uE945",
            var key when string.Equals(key, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase) => "\uEBB5",
            _ => "\uF1BA"
        };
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
        var isBatterySaverActive = string.Equals(normalized, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase);

        ExitBatterySaverButton.Visibility = isBatterySaverActive ? Visibility.Visible : Visibility.Collapsed;
        if (isBatterySaverActive)
        {
            ApplyPerformanceModeButtonSelectionState(PerformanceSilentButton, selected: false);
            ApplyPerformanceModeButtonSelectionState(PerformanceSmartButton, selected: false);
            ApplyPerformanceModeButtonSelectionState(PerformanceExtremeButton, selected: false);

            ApplyBatterySaverBadgeTheme();
            BatterySaverActiveBadge.Visibility = Visibility.Visible;
            BatterySaverCardActiveBadge.Visibility = Visibility.Visible;
            PerformanceModeDescriptionTextBlock.Text = ResourceStringService.GetString(
                "Battery.Performance.BatterySaverActiveHint",
                "Choose a mode or exit to pause battery saver until you plug in.");
            SetPerformanceCatArt(BatteryControlCatalog.Battery);
            return;
        }

        BatterySaverActiveBadge.Visibility = Visibility.Collapsed;
        BatterySaverCardActiveBadge.Visibility = Visibility.Collapsed;

        var selectedButton = normalized switch
        {
            var key when string.Equals(key, BatteryControlCatalog.Silent, StringComparison.OrdinalIgnoreCase) => PerformanceSilentButton,
            var key when string.Equals(key, BatteryControlCatalog.Extreme, StringComparison.OrdinalIgnoreCase) => PerformanceExtremeButton,
            _ => PerformanceSmartButton
        };

        ApplyPerformanceModeButtonSelectionState(PerformanceSilentButton, ReferenceEquals(selectedButton, PerformanceSilentButton));
        ApplyPerformanceModeButtonSelectionState(PerformanceSmartButton, ReferenceEquals(selectedButton, PerformanceSmartButton));
        ApplyPerformanceModeButtonSelectionState(PerformanceExtremeButton, ReferenceEquals(selectedButton, PerformanceExtremeButton));

        var messageKey = normalized switch
        {
            var key when string.Equals(key, BatteryControlCatalog.Silent, StringComparison.OrdinalIgnoreCase) => "PerformanceSilentInfoBar.Message",
            var key when string.Equals(key, BatteryControlCatalog.Extreme, StringComparison.OrdinalIgnoreCase) => "PerformanceExtremeInfoBar.Message",
            _ => "PerformanceSmartInfoBar.Message"
        };

        PerformanceModeDescriptionTextBlock.Text = ResourceStringService.GetString(messageKey, string.Empty);
        SetPerformanceCatArt(normalized);
    }

    private void ApplyBatterySaverBadgeTheme()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var accent = GetPerformanceModeAccentColor(BatteryControlCatalog.Battery);
        var foreground = new SolidColorBrush(dark
            ? BlendColor(accent, Colors.White, 0.32)
            : BlendColor(accent, Colors.Black, 0.28));
        var background = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)42 : (byte)28, accent.R, accent.G, accent.B));
        var border = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)135 : (byte)115, accent.R, accent.G, accent.B));

        BatterySaverActiveBadge.Background = background;
        BatterySaverActiveBadge.BorderBrush = border;
        BatterySaverActiveBadgeIcon.Foreground = foreground;
        BatterySaverActiveBadgeTextBlock.Foreground = foreground;

        BatterySaverCardActiveBadge.Background = background;
        BatterySaverCardActiveBadge.BorderBrush = border;
        BatterySaverCardActiveBadgeIcon.Foreground = foreground;
        BatterySaverCardActiveBadgeTextBlock.Foreground = foreground;
    }

    private void SetPerformanceCatArt(string? normalizedModeKey)
    {
        PerformanceSilentCatCanvas.Visibility = Visibility.Collapsed;
        PerformanceSmartCatCanvas.Visibility = Visibility.Collapsed;
        PerformanceExtremeCatCanvas.Visibility = Visibility.Collapsed;
        PerformanceBatteryCatCanvas.Visibility = Visibility.Collapsed;

        if (!Controller.ShowEasterEggs || string.IsNullOrWhiteSpace(normalizedModeKey))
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

        PerformanceSmartCatCanvas.Visibility = Visibility.Visible;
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
        var accent = GetPerformanceModeAccentColor(BatteryControlCatalog.Battery);
        var matchedPreset = false;

        foreach (var button in _batterySaverPillButtons)
        {
            var value = ParseIntTag(button.Tag, BatteryControlCatalog.AutoSwitchNeverThreshold);
            var selected = value == thresholdPercent;
            if (selected)
            {
                matchedPreset = true;
            }

            button.IsEnabled = enabled;
            var pillAccent = value == BatteryControlCatalog.AutoSwitchNeverThreshold
                ? ColorHelper.FromArgb(255, 92, 146, 220)
                : accent;
            ApplySegmentedPillVisualState(button, selected, enabled, pillAccent);
        }

        if (!matchedPreset && thresholdPercent > 0)
        {
            BatterySaverCustomValueTextBlock.Text = thresholdPercent.ToString(CultureInfo.CurrentCulture) + "%";
            BatterySaverCustomValuePill.Visibility = Visibility.Visible;
        }
        else
        {
            BatterySaverCustomValuePill.Visibility = Visibility.Collapsed;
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

    private sealed class CycleModeCardSlot(
        string key,
        Border card,
        SolidColorBrush cardBackgroundBrush,
        SolidColorBrush cardBorderBrush,
        SolidColorBrush iconBrush,
        SolidColorBrush labelBrush,
        SolidColorBrush badgeBgBrush,
        SolidColorBrush badgeFgBrush,
        SolidColorBrush moveButtonFgBrush,
        CheckBox includeCheckBox,
        TextBlock modeLabel,
        Border defaultBadge,
        TextBlock defaultBadgeText,
        Button moveLeftButton,
        Button moveRightButton)
    {
        public string Key { get; } = key;
        public Border Card { get; } = card;
        public SolidColorBrush CardBackgroundBrush { get; } = cardBackgroundBrush;
        public SolidColorBrush CardBorderBrush { get; } = cardBorderBrush;
        public SolidColorBrush IconBrush { get; } = iconBrush;
        public SolidColorBrush LabelBrush { get; } = labelBrush;
        public SolidColorBrush BadgeBgBrush { get; } = badgeBgBrush;
        public SolidColorBrush BadgeFgBrush { get; } = badgeFgBrush;
        public SolidColorBrush MoveButtonFgBrush { get; } = moveButtonFgBrush;
        public CheckBox IncludeCheckBox { get; } = includeCheckBox;
        public TextBlock ModeLabel { get; } = modeLabel;
        public Border DefaultBadge { get; } = defaultBadge;
        public TextBlock DefaultBadgeText { get; } = defaultBadgeText;
        public Button MoveLeftButton { get; } = moveLeftButton;
        public Button MoveRightButton { get; } = moveRightButton;
        public bool HasInitializedVisuals { get; set; }
        public bool LastIncluded { get; set; }
        public bool LastDefault { get; set; }
        public bool LastDark { get; set; }
        public Storyboard? ActiveStateStoryboard { get; set; }
    }
}
