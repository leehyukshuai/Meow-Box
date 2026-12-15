using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using MeowBox.Controller.Services;
using MeowBox.Controller.ViewModels;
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

    private readonly Dictionary<string, CyclePillVisual> _cyclePillVisuals = new(StringComparer.OrdinalIgnoreCase);
    private bool _isLoading;
    private bool _isActive;
    private bool _isApplyingChargeLimit;
    private bool _isMutatingCycleItems;
    private int? _requestedChargeLimitPercent;
    private string? _draggingCycleModeKey;
    private string? _dragOverCycleModeKey;
    private string? _hoveredCycleModeKey;
    private CancellationTokenSource? _pageLifetimeCts;

    private sealed record CyclePillVisual(
        Border Container,
        PerformanceCycleModeItemViewModel Item,
        bool IsDefault);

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
        Controller.PerformanceCycleModeItems.CollectionChanged += OnPerformanceCycleItemsChanged;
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
        Controller.PerformanceCycleModeItems.CollectionChanged -= OnPerformanceCycleItemsChanged;
        ActualThemeChanged -= OnActualThemeChanged;
        _draggingCycleModeKey = null;
        _dragOverCycleModeKey = null;
        _hoveredCycleModeKey = null;
        _cyclePillVisuals.Clear();
        _pageLifetimeCts?.Cancel();
        _pageLifetimeCts?.Dispose();
        _pageLifetimeCts = null;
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
        BatterySaverActiveBadgeTextBlock.Text = ResourceStringService.GetString("Battery.Performance.BatterySaverActiveBadge", "Battery saver active");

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

        SyncPerformanceModeSelectionUi(Controller.CurrentPerformanceSelectionKey);
        SyncPerformanceCycleStripUi();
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

    private void SyncPerformanceCycleStripUi()
    {
        PerformanceCycleStripGrid.Children.Clear();
        _cyclePillVisuals.Clear();

        var items = Controller.PerformanceCycleModeItems;
        var count = Math.Min(items.Count, 3);
        if (count == 0)
        {
            return;
        }

        var includedCount = items.Count(entry => entry.IsIncluded);
        var firstIncludedIndex = -1;
        for (var i = 0; i < count; i++)
        {
            if (items[i].IsIncluded)
            {
                firstIncludedIndex = i;
                break;
            }
        }

        var dark = ActualTheme == ElementTheme.Dark;
        var dividerBrush = new SolidColorBrush(dark
            ? ColorHelper.FromArgb(140, 120, 130, 146)
            : ColorHelper.FromArgb(140, 168, 158, 144));
        var arrowBrush = new SolidColorBrush(dark
            ? ColorHelper.FromArgb(190, 195, 202, 213)
            : ColorHelper.FromArgb(190, 96, 104, 115));

        for (var i = 0; i < count; i++)
        {
            var item = items[i];
            var isDefault = i == firstIncludedIndex;
            var canMoveLeft = item.IsIncluded && i > 0;
            var canMoveRight = item.IsIncluded && i < includedCount - 1;

            var pill = CreateCycleModePill(item, isDefault, canMoveLeft, canMoveRight, dark);
            Grid.SetColumn(pill, i * 2);
            PerformanceCycleStripGrid.Children.Add(pill);

            _cyclePillVisuals[item.Key] = new CyclePillVisual(pill, item, isDefault);
            ApplyCyclePillSurfaceStyle(item.Key);

            if (i < count - 1)
            {
                var nextItem = items[i + 1];
                FrameworkElement connector;
                if (item.IsIncluded && nextItem.IsIncluded)
                {
                    connector = new FontIcon
                    {
                        FontFamily = new FontFamily("Segoe Fluent Icons"),
                        Glyph = "\uE72A",
                        FontSize = 12,
                        Foreground = arrowBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(2, 0, 2, 0),
                        IsHitTestVisible = false
                    };
                }
                else if (item.IsIncluded && !nextItem.IsIncluded)
                {
                    connector = new Border
                    {
                        Width = 1,
                        Height = 18,
                        Margin = new Thickness(4, 0, 4, 0),
                        CornerRadius = new CornerRadius(1),
                        Background = dividerBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        IsHitTestVisible = false
                    };
                }
                else
                {
                    connector = new Border
                    {
                        Width = 4,
                        IsHitTestVisible = false
                    };
                }

                Grid.SetColumn(connector, i * 2 + 1);
                PerformanceCycleStripGrid.Children.Add(connector);
            }
        }
    }

    private Border CreateCycleModePill(
        PerformanceCycleModeItemViewModel item,
        bool isDefault,
        bool canMoveLeft,
        bool canMoveRight,
        bool dark)
    {
        var accentColor = GetPerformanceModeAccentColor(item.Key);
        var primaryTextBrush = new SolidColorBrush(dark
            ? ColorHelper.FromArgb(255, 243, 246, 250)
            : ColorHelper.FromArgb(255, 34, 38, 45));
        var mutedTextBrush = new SolidColorBrush(dark
            ? ColorHelper.FromArgb(185, 195, 202, 213)
            : ColorHelper.FromArgb(185, 96, 104, 115));

        var pill = new Border
        {
            Tag = item.Key,
            MinHeight = 40,
            Padding = new Thickness(4, 4, 4, 4),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CanDrag = true,
            AllowDrop = true
        };
        pill.DragStarting += OnCyclePillDragStarting;
        pill.DropCompleted += OnCyclePillDropCompleted;
        pill.DragOver += OnCyclePillDragOver;
        pill.DragLeave += OnCyclePillDragLeave;
        pill.Drop += OnCyclePillDrop;
        pill.PointerEntered += OnCyclePillPointerEntered;
        pill.PointerExited += OnCyclePillPointerExited;

        var layout = new Grid
        {
            ColumnSpacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (canMoveLeft)
        {
            var leftButton = CreateCycleMoveButton(
                item.Key,
                "\uE76B",
                ResourceStringService.GetString("Battery.Cycle.MoveLeftTooltip", "Move earlier"),
                "PerformanceCycleMoveLeft_" + item.Key,
                OnCycleMoveLeftClick);
            Grid.SetColumn(leftButton, 0);
            layout.Children.Add(leftButton);
        }

        var centerSurface = new Border
        {
            Tag = item.Key,
            Background = new SolidColorBrush(Colors.Transparent),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 4, 6, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(centerSurface, "PerformanceCyclePill_" + item.Key);
        AutomationProperties.SetName(centerSurface, item.Label);
        centerSurface.Tapped += OnCyclePillCenterTapped;

        var tooltipText = !item.IsIncluded
            ? ResourceStringService.GetString("Battery.Cycle.ClickToEnableTooltip", "Click to include in cycle")
            : !item.CanChangeInclusion
                ? ResourceStringService.GetString("Battery.Cycle.KeepOneTooltip", "At least one mode must remain enabled")
                : ResourceStringService.GetString("Battery.Cycle.ClickToDisableTooltip", "Click to exclude from cycle, or drag to reorder");
        ToolTipService.SetToolTip(centerSurface, tooltipText);

        var centerContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        centerContent.Children.Add(new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            Glyph = GetPerformanceModeGlyph(item.Key),
            FontSize = 13,
            Foreground = item.IsIncluded
                ? new SolidColorBrush(accentColor)
                : mutedTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        });

        centerContent.Children.Add(new TextBlock
        {
            Text = item.Label,
            FontSize = 13,
            FontWeight = item.IsIncluded ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = item.IsIncluded ? primaryTextBrush : mutedTextBrush,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (isDefault)
        {
            var badgeForeground = new SolidColorBrush(dark
                ? BlendColor(accentColor, Colors.White, 0.35)
                : BlendColor(accentColor, Colors.Black, 0.28));
            var defaultBadge = new Border
            {
                Padding = new Thickness(5, 1, 5, 1),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)48 : (byte)32, accentColor.R, accentColor.G, accentColor.B)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = ResourceStringService.GetString("Battery.Cycle.DefaultBadge", "Default"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = badgeForeground,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            centerContent.Children.Add(defaultBadge);
        }
        else if (!item.IsIncluded)
        {
            centerContent.Children.Add(new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons"),
                Glyph = "\uE710",
                FontSize = 10,
                Foreground = mutedTextBrush,
                Opacity = 0.8,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        centerSurface.Child = centerContent;
        Grid.SetColumn(centerSurface, 1);
        layout.Children.Add(centerSurface);

        if (canMoveRight)
        {
            var rightButton = CreateCycleMoveButton(
                item.Key,
                "\uE76C",
                ResourceStringService.GetString("Battery.Cycle.MoveRightTooltip", "Move later"),
                "PerformanceCycleMoveRight_" + item.Key,
                OnCycleMoveRightClick);
            Grid.SetColumn(rightButton, 2);
            layout.Children.Add(rightButton);
        }

        pill.Child = layout;
        return pill;
    }

    private Button CreateCycleMoveButton(
        string modeKey,
        string glyph,
        string tooltip,
        string automationId,
        RoutedEventHandler clickHandler)
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var button = new Button
        {
            Tag = modeKey,
            Width = 22,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            Foreground = new SolidColorBrush(dark
                ? ColorHelper.FromArgb(200, 195, 202, 213)
                : ColorHelper.FromArgb(200, 96, 104, 115)),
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

    private void ApplyCyclePillSurfaceStyle(string modeKey)
    {
        if (!_cyclePillVisuals.TryGetValue(modeKey, out var visual))
        {
            return;
        }

        var dark = ActualTheme == ElementTheme.Dark;
        var accentColor = GetPerformanceModeAccentColor(modeKey);
        var isDragging = string.Equals(_draggingCycleModeKey, modeKey, StringComparison.OrdinalIgnoreCase);
        var isDragOver = string.Equals(_dragOverCycleModeKey, modeKey, StringComparison.OrdinalIgnoreCase);
        var isHovered = string.Equals(_hoveredCycleModeKey, modeKey, StringComparison.OrdinalIgnoreCase);
        var pill = visual.Container;

        if (isDragOver)
        {
            pill.BorderBrush = new SolidColorBrush(accentColor);
            pill.Background = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)56 : (byte)42, accentColor.R, accentColor.G, accentColor.B));
            pill.Opacity = 1.0;
            return;
        }

        if (visual.Item.IsIncluded)
        {
            byte bgAlpha;
            byte borderAlpha;
            if (visual.IsDefault)
            {
                bgAlpha = dark ? (isHovered ? (byte)54 : (byte)42) : (isHovered ? (byte)38 : (byte)28);
                borderAlpha = dark ? (isHovered ? (byte)195 : (byte)165) : (isHovered ? (byte)175 : (byte)145);
            }
            else
            {
                bgAlpha = dark ? (isHovered ? (byte)38 : (byte)24) : (isHovered ? (byte)28 : (byte)18);
                borderAlpha = dark ? (isHovered ? (byte)150 : (byte)108) : (isHovered ? (byte)138 : (byte)100);
            }

            pill.Background = new SolidColorBrush(ColorHelper.FromArgb(bgAlpha, accentColor.R, accentColor.G, accentColor.B));
            pill.BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(borderAlpha, accentColor.R, accentColor.G, accentColor.B));
            pill.Opacity = isDragging ? 0.45 : 1.0;
        }
        else
        {
            pill.Background = new SolidColorBrush(dark
                ? ColorHelper.FromArgb(isHovered ? (byte)115 : (byte)78, 32, 37, 45)
                : ColorHelper.FromArgb(isHovered ? (byte)145 : (byte)105, 232, 224, 212));
            pill.BorderBrush = new SolidColorBrush(dark
                ? ColorHelper.FromArgb(isHovered ? (byte)125 : (byte)85, 92, 102, 118)
                : ColorHelper.FromArgb(isHovered ? (byte)145 : (byte)105, 184, 174, 160));
            pill.Opacity = isDragging ? 0.35 : (isHovered ? 0.78 : 0.56);
        }
    }

    private void OnCyclePillPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string modeKey })
        {
            _hoveredCycleModeKey = modeKey;
            ApplyCyclePillSurfaceStyle(modeKey);
        }
    }

    private void OnCyclePillPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string modeKey } &&
            string.Equals(_hoveredCycleModeKey, modeKey, StringComparison.OrdinalIgnoreCase))
        {
            _hoveredCycleModeKey = null;
            ApplyCyclePillSurfaceStyle(modeKey);
        }
    }

    private void OnCyclePillCenterTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string modeKey })
        {
            e.Handled = true;
            ToggleCycleModeIncluded(modeKey);
        }
    }

    private void OnCycleMoveLeftClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string modeKey })
        {
            MoveCycleMode(modeKey, -1);
        }
    }

    private void OnCycleMoveRightClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string modeKey })
        {
            MoveCycleMode(modeKey, 1);
        }
    }

    private void OnCyclePillDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (_isLoading || Controller.BatteryControlBusy || sender is not FrameworkElement { Tag: string modeKey })
        {
            args.Cancel = true;
            return;
        }

        _draggingCycleModeKey = modeKey;
        args.Data.SetText(modeKey);
        args.Data.RequestedOperation = DataPackageOperation.Move;
        ApplyCyclePillSurfaceStyle(modeKey);
    }

    private void OnCyclePillDropCompleted(UIElement sender, DropCompletedEventArgs args)
    {
        var previousDragging = _draggingCycleModeKey;
        var previousDragOver = _dragOverCycleModeKey;
        _draggingCycleModeKey = null;
        _dragOverCycleModeKey = null;

        if (!string.IsNullOrWhiteSpace(previousDragging))
        {
            ApplyCyclePillSurfaceStyle(previousDragging);
        }

        if (!string.IsNullOrWhiteSpace(previousDragOver))
        {
            ApplyCyclePillSurfaceStyle(previousDragOver);
        }
    }

    private void OnCyclePillDragOver(object sender, DragEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: string targetKey } ||
            string.IsNullOrWhiteSpace(_draggingCycleModeKey) ||
            string.Equals(_draggingCycleModeKey, targetKey, StringComparison.OrdinalIgnoreCase))
        {
            args.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        args.AcceptedOperation = DataPackageOperation.Move;
        args.DragUIOverride.IsCaptionVisible = false;
        args.DragUIOverride.IsGlyphVisible = false;

        if (!string.Equals(_dragOverCycleModeKey, targetKey, StringComparison.OrdinalIgnoreCase))
        {
            var previousTarget = _dragOverCycleModeKey;
            _dragOverCycleModeKey = targetKey;
            if (!string.IsNullOrWhiteSpace(previousTarget))
            {
                ApplyCyclePillSurfaceStyle(previousTarget);
            }

            ApplyCyclePillSurfaceStyle(targetKey);
        }
    }

    private void OnCyclePillDragLeave(object sender, DragEventArgs args)
    {
        if (sender is FrameworkElement { Tag: string targetKey } &&
            string.Equals(_dragOverCycleModeKey, targetKey, StringComparison.OrdinalIgnoreCase))
        {
            _dragOverCycleModeKey = null;
            ApplyCyclePillSurfaceStyle(targetKey);
        }
    }

    private async void OnCyclePillDrop(object sender, DragEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: string targetKey })
        {
            return;
        }

        var sourceKey = _draggingCycleModeKey;
        if (string.IsNullOrWhiteSpace(sourceKey) && args.DataView.Contains(StandardDataFormats.Text))
        {
            try
            {
                sourceKey = await args.DataView.GetTextAsync();
            }
            catch
            {
                sourceKey = null;
            }
        }

        _draggingCycleModeKey = null;
        _dragOverCycleModeKey = null;

        if (!string.IsNullOrWhiteSpace(sourceKey))
        {
            ReorderCycleMode(sourceKey, targetKey);
        }
        else
        {
            SyncPerformanceCycleStripUi();
        }
    }

    private int FindCycleModeIndex(string modeKey)
    {
        for (var i = 0; i < Controller.PerformanceCycleModeItems.Count; i++)
        {
            if (string.Equals(Controller.PerformanceCycleModeItems[i].Key, modeKey, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private void ToggleCycleModeIncluded(string modeKey)
    {
        if (_isLoading || Controller.BatteryControlBusy)
        {
            return;
        }

        var items = Controller.PerformanceCycleModeItems;
        var index = FindCycleModeIndex(modeKey);
        if (index < 0)
        {
            return;
        }

        var item = items[index];
        var includedCount = items.Count(entry => entry.IsIncluded);
        if (item.IsIncluded && includedCount <= 1)
        {
            return;
        }

        _isMutatingCycleItems = true;
        try
        {
            if (item.IsIncluded)
            {
                item.IsIncluded = false;
                var targetIndex = items.Count - 1;
                if (index != targetIndex)
                {
                    items.Move(index, targetIndex);
                }
            }
            else
            {
                item.IsIncluded = true;
                var targetIndex = Math.Min(includedCount, items.Count - 1);
                if (index != targetIndex)
                {
                    items.Move(index, targetIndex);
                }
            }

            Controller.SavePerformanceCycleModeOrder();
        }
        finally
        {
            _isMutatingCycleItems = false;
        }

        SyncPerformanceCycleStripUi();
    }

    private void MoveCycleMode(string modeKey, int delta)
    {
        if (_isLoading || Controller.BatteryControlBusy || delta == 0)
        {
            return;
        }

        var items = Controller.PerformanceCycleModeItems;
        var index = FindCycleModeIndex(modeKey);
        if (index < 0 || !items[index].IsIncluded)
        {
            return;
        }

        var includedCount = items.Count(entry => entry.IsIncluded);
        var targetIndex = index + delta;
        if (targetIndex < 0 || targetIndex >= includedCount)
        {
            return;
        }

        _isMutatingCycleItems = true;
        try
        {
            items.Move(index, targetIndex);
            Controller.SavePerformanceCycleModeOrder();
        }
        finally
        {
            _isMutatingCycleItems = false;
        }

        SyncPerformanceCycleStripUi();
    }

    private void ReorderCycleMode(string sourceKey, string targetKey)
    {
        if (_isLoading || Controller.BatteryControlBusy ||
            string.Equals(sourceKey, targetKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var items = Controller.PerformanceCycleModeItems;
        var sourceIndex = FindCycleModeIndex(sourceKey);
        var targetIndex = FindCycleModeIndex(targetKey);
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return;
        }

        var sourceItem = items[sourceIndex];
        var targetItem = items[targetIndex];
        var includedCount = items.Count(entry => entry.IsIncluded);

        _isMutatingCycleItems = true;
        try
        {
            if (!sourceItem.IsIncluded && targetItem.IsIncluded)
            {
                sourceItem.IsIncluded = true;
                items.Move(sourceIndex, targetIndex);
            }
            else if (sourceItem.IsIncluded && targetItem.IsIncluded)
            {
                items.Move(sourceIndex, targetIndex);
            }
            else if (sourceItem.IsIncluded && !targetItem.IsIncluded)
            {
                var lastIncluded = Math.Max(0, includedCount - 1);
                if (sourceIndex == lastIncluded)
                {
                    return;
                }

                items.Move(sourceIndex, lastIncluded);
            }
            else
            {
                return;
            }

            Controller.SavePerformanceCycleModeOrder();
        }
        finally
        {
            _isMutatingCycleItems = false;
        }

        SyncPerformanceCycleStripUi();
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
        var r = (byte)Math.Clamp((int)Math.Round(baseColor.R + (targetColor.R - baseColor.R) * amount), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(baseColor.G + (targetColor.G - baseColor.G) * amount), 0, 255);
        var b = (byte)Math.Clamp((int)Math.Round(baseColor.B + (targetColor.B - baseColor.B) * amount), 0, 255);
        return ColorHelper.FromArgb(255, r, g, b);
    }

    private void SyncPerformanceModeSelectionUi(string modeKey)
    {
        var normalized = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(modeKey);
        var isBatterySaverActive = string.Equals(normalized, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase);

        if (isBatterySaverActive)
        {
            ApplyPerformanceModeButtonSelectionState(PerformanceSilentButton, selected: false);
            ApplyPerformanceModeButtonSelectionState(PerformanceSmartButton, selected: false);
            ApplyPerformanceModeButtonSelectionState(PerformanceExtremeButton, selected: false);

            ApplyBatterySaverBadgeTheme();
            BatterySaverActiveBadge.Visibility = Visibility.Visible;
            PerformanceModeDescriptionTextBlock.Text = ResourceStringService.GetString(
                "Battery.Performance.BatterySaverActiveHint",
                "Battery saver is currently active to extend battery life and lower background power use. Select any regular mode on the left to switch back.");
            SetPerformanceCatArt(BatteryControlCatalog.Battery);
            return;
        }

        BatterySaverActiveBadge.Visibility = Visibility.Collapsed;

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

        BatterySaverActiveBadge.Background = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)42 : (byte)28, accent.R, accent.G, accent.B));
        BatterySaverActiveBadge.BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)135 : (byte)115, accent.R, accent.G, accent.B));
        BatterySaverActiveBadgeIcon.Foreground = foreground;
        BatterySaverActiveBadgeTextBlock.Foreground = foreground;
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
