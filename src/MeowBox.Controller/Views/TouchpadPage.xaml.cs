using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MeowBox.Controller.Services;
using MeowBox.Controller.ViewModels;
using MeowBox.Core.Models;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;
using MeowBox.Core.Services;

namespace MeowBox.Controller.Views;

public sealed partial class TouchpadPage : Page
{
    private const double PressureScaleMax = 2500d;
    private const double RedPressureThreshold = 800d;
    private const double PreviewStrokeThickness = 1.15d;
    private const double CompactLayoutThresholdDip = 860d;
    private const double RegularListWidthDip = 300d;
    private const double CompactListWidthDip = 260d;
    private double _displayPressure;
    private DateTimeOffset _lastDisplayPressureAt;
    private double _pressureDescriptionValue;
    private DateTimeOffset _lastPressureDescriptionAt;
    private bool _renderPending;
    private bool _touchpadStateRefreshPending;
    private bool _touchpadPreferencesLoading;
    private bool _isPageLoaded;
    private CancellationTokenSource? _pressSensitivityApplyCts;
    private CancellationTokenSource? _feedbackApplyCts;
    private CancellationTokenSource? _longPressApplyCts;
    private int? _pendingLongPressDurationMs;
    private TouchpadPressThresholds? _pendingPressThresholds;
    private TouchpadPressThresholds? _inFlightPressThresholds;
    private TouchpadFeedbackStrengths? _pendingFeedbackStrengths;
    private TouchpadFeedbackStrengths? _inFlightFeedbackStrengths;
    private static readonly SemaphoreSlim TouchpadHardwareGate = new(1, 1);
    private readonly Dictionary<int, SmoothedContactState> _smoothedContacts = new();
    private readonly List<ContactVisualSlot> _contactPool = new();
    private StaticLayerSignature? _renderedStaticLayer;
    private TouchpadConfigurationViewModel? _subscribedTouchpadVm;

    public MeowBoxController Controller => App.Controller;

    public ObservableCollection<TouchpadLiveContactViewModel> VisibleContacts { get; } = new();

    public TouchpadPage()
    {
        InitializeComponent();
        DataContext = Controller;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnPageSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isPageLoaded = true;
        _pendingLongPressDurationMs = null;
        _pendingPressThresholds = null;
        _pendingFeedbackStrengths = null;
        Controller.PropertyChanged += OnControllerPropertyChanged;
        App.ThemeService.ResolvedThemeChanged += OnResolvedThemeChanged;
        SubscribeTouchpadState();
        SubscribeTouchpadActionEditors();
        SyncTouchpadPreferenceControls();
        UpdateResponsiveLayout(ActualWidth);
        UpdateTouchpadPawSource();
        ScheduleTouchpadStateRefresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isPageLoaded = false;
        FlushPendingTouchpadChanges();
        Controller.FlushPendingSaves();
        Controller.PropertyChanged -= OnControllerPropertyChanged;
        App.ThemeService.ResolvedThemeChanged -= OnResolvedThemeChanged;
        UnsubscribeTouchpadState();
        UnsubscribeTouchpadActionEditors();
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var targetListWidth = width < CompactLayoutThresholdDip ? CompactListWidthDip : RegularListWidthDip;
        if (Math.Abs(TouchpadActionListColumn.Width.Value - targetListWidth) > 0.5d)
        {
            TouchpadActionListColumn.Width = new GridLength(targetListWidth);
        }
    }

    private void OnResolvedThemeChanged(object? sender, ElementTheme e)
    {
        UpdateTouchpadPawSource();
        RequestRender();
    }

    private void SubscribeTouchpadState()
    {
        Controller.TouchpadLive.PropertyChanged += OnTouchpadLivePropertyChanged;
        Controller.TouchpadLive.Contacts.CollectionChanged += OnTouchpadContactsChanged;
    }

    private void UnsubscribeTouchpadState()
    {
        Controller.TouchpadLive.PropertyChanged -= OnTouchpadLivePropertyChanged;
        Controller.TouchpadLive.Contacts.CollectionChanged -= OnTouchpadContactsChanged;
    }

    private void SubscribeTouchpadActionEditors()
    {
        _subscribedTouchpadVm = Controller.Touchpad;
        _subscribedTouchpadVm.PropertyChanged += OnTouchpadVmPropertyChanged;
        foreach (var editor in _subscribedTouchpadVm.AllActionEditors)
        {
            editor.Action.PropertyChanged += OnTouchpadActionPropertyChanged;
        }
    }

    private void UnsubscribeTouchpadActionEditors()
    {
        if (_subscribedTouchpadVm is null)
        {
            return;
        }

        _subscribedTouchpadVm.PropertyChanged -= OnTouchpadVmPropertyChanged;
        foreach (var editor in _subscribedTouchpadVm.AllActionEditors)
        {
            editor.Action.PropertyChanged -= OnTouchpadActionPropertyChanged;
        }

        _subscribedTouchpadVm = null;
    }

    private void OnTouchpadVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TouchpadConfigurationViewModel.SelectedActionEditor))
        {
            if (Controller.Touchpad.SelectedActionEditor is { } selected)
            {
                TouchpadActionListView.ScrollIntoView(selected);
            }

            RequestRender();
        }
    }

    private void OnTouchpadActionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Controller.IsReloadingConfiguration)
        {
            return;
        }

        if (e.PropertyName is nameof(ActionDefinitionViewModel.Type) or
            nameof(ActionDefinitionViewModel.PrimaryKey) or
            nameof(ActionDefinitionViewModel.PrimaryKeyGroup) or
            nameof(ActionDefinitionViewModel.ModifierSelectionSignature) or
            nameof(ActionDefinitionViewModel.Target) or
            nameof(ActionDefinitionViewModel.Arguments))
        {
            TrySaveTouchpadConfigurationAsync();
        }
    }

    private async void OnChooseTouchpadActionClick(object sender, RoutedEventArgs e)
    {
        var editor = GetActionEditor(sender);
        if (editor is null)
        {
            return;
        }

        var actionType = await ActionEditorDialogService.PickActionTypeAsync(Content.XamlRoot, editor.Action.Type);
        if (string.IsNullOrWhiteSpace(actionType))
        {
            return;
        }

        editor.Action.Type = actionType;
        TrySaveTouchpadConfigurationAsync();
    }

    private void OnClearTouchpadActionClick(object sender, RoutedEventArgs e)
    {
        var editor = GetActionEditor(sender);
        if (editor is null)
        {
            return;
        }

        editor.Action.ClearAssignment();
        TrySaveTouchpadConfigurationAsync();
    }

    private void OnTouchpadEditorLostFocus(object sender, RoutedEventArgs e)
    {
        if (!Controller.IsReloadingConfiguration)
        {
            Controller.FlushPendingSaves();
        }
    }

    private async void OnPickInstalledAppClick(object sender, RoutedEventArgs e)
    {
        var editor = GetActionEditor(sender);
        if (editor is null)
        {
            return;
        }

        var apps = await Controller.GetInstalledAppsAsync();
        var target = await ActionEditorDialogService.PickInstalledAppTargetAsync(Content.XamlRoot, apps);
        if (!string.IsNullOrWhiteSpace(target))
        {
            editor.Action.Target = target;
            TrySaveTouchpadConfigurationAsync();
        }
    }

    private async void OnBrowseExecutableClick(object sender, RoutedEventArgs e)
    {
        var editor = GetActionEditor(sender);
        if (editor is null)
        {
            return;
        }

        var path = await ActionEditorDialogService.PickLaunchPathAsync(new[] { ".exe", ".lnk", ".bat", "*" });
        if (!string.IsNullOrWhiteSpace(path))
        {
            editor.Action.Target = path;
            TrySaveTouchpadConfigurationAsync();
        }
    }

    private void OnTouchpadLongPressSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_touchpadPreferencesLoading || Controller.IsReloadingConfiguration)
        {
            return;
        }

        var longPressDurationMs = GetSelectedIntValue(TouchpadLongPressComboBox, Controller.TouchpadLongPressDurationMs);
        CancelPendingDebounce(ref _longPressApplyCts);
        if (longPressDurationMs == Controller.TouchpadLongPressDurationMs)
        {
            _pendingLongPressDurationMs = null;
            return;
        }

        _pendingLongPressDurationMs = longPressDurationMs;
        ScheduleDebouncedTouchpadAction(ref _longPressApplyCts, () =>
        {
            if (_pendingLongPressDurationMs is not int pendingDurationMs)
            {
                return Task.CompletedTask;
            }

            _pendingLongPressDurationMs = null;
            CommitLongPressDuration(pendingDurationMs);
            return Task.CompletedTask;
        });
    }

    private void OnTouchpadPressThresholdSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_touchpadPreferencesLoading || Controller.IsReloadingConfiguration)
        {
            return;
        }

        var deepPressThreshold = IsSelectedNever(TouchpadDeepPressThresholdComboBox)
            ? TouchpadHardwareSettings.DeepPressNeverThreshold
            : GetSelectedIntValue(TouchpadDeepPressThresholdComboBox, Controller.TouchpadDeepPressThreshold);
        var thresholds = TouchpadHardwareSettings.NormalizeAutomaticPressThresholds(
            GetSelectedIntValue(TouchpadLightPressThresholdComboBox, Controller.TouchpadLightPressThreshold),
            deepPressThreshold);
        CancelPendingDebounce(ref _pressSensitivityApplyCts);
        var baseline = _inFlightPressThresholds ?? new TouchpadPressThresholds(
            Controller.TouchpadLightPressThreshold,
            Controller.TouchpadLightPressReleaseThreshold,
            Controller.TouchpadDeepPressThreshold,
            Controller.TouchpadDeepPressReleaseThreshold);
        var thresholdsChanged = thresholds != baseline;
        if (!thresholdsChanged)
        {
            _pendingPressThresholds = null;
            return;
        }

        _pendingPressThresholds = thresholds;
        ScheduleDebouncedTouchpadAction(ref _pressSensitivityApplyCts, async () =>
        {
            if (_pendingPressThresholds is not { } pendingThresholds)
            {
                return;
            }

            _pendingPressThresholds = null;
            await CommitPressThresholdsAsync(pendingThresholds);
        });
    }

    private void OnTouchpadFeedbackSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_touchpadPreferencesLoading || Controller.IsReloadingConfiguration)
        {
            return;
        }

        var strengths = TouchpadHardwareSettings.NormalizeFeedbackStrengths(
            GetSelectedIntValue(TouchpadFeedbackStrengthComboBox, Controller.TouchpadFeedbackStrength),
            GetSelectedIntValue(TouchpadDeepPressFeedbackStrengthComboBox, Controller.TouchpadDeepPressFeedbackStrength));
        CancelPendingDebounce(ref _feedbackApplyCts);
        var baseline = _inFlightFeedbackStrengths ?? new TouchpadFeedbackStrengths(
            Controller.TouchpadFeedbackStrength,
            Controller.TouchpadDeepPressFeedbackStrength);
        if (strengths == baseline)
        {
            _pendingFeedbackStrengths = null;
            return;
        }

        _pendingFeedbackStrengths = strengths;
        ScheduleDebouncedTouchpadAction(ref _feedbackApplyCts, async () =>
        {
            if (_pendingFeedbackStrengths is not { } pendingStrengths)
            {
                return;
            }

            _pendingFeedbackStrengths = null;
            await CommitFeedbackStrengthsAsync(pendingStrengths);
        });
    }

    private void FlushPendingTouchpadChanges()
    {
        CancelPendingDebounce(ref _longPressApplyCts);
        CancelPendingDebounce(ref _pressSensitivityApplyCts);
        CancelPendingDebounce(ref _feedbackApplyCts);

        if (_pendingLongPressDurationMs is int pendingLongPress)
        {
            _pendingLongPressDurationMs = null;
            CommitLongPressDuration(pendingLongPress);
        }

        if (_pendingPressThresholds is { } pendingPress)
        {
            _pendingPressThresholds = null;
            _ = CommitPressThresholdsAsync(pendingPress);
        }

        if (_pendingFeedbackStrengths is { } pendingFeedback)
        {
            _pendingFeedbackStrengths = null;
            _ = CommitFeedbackStrengthsAsync(pendingFeedback);
        }
    }

    private void CommitLongPressDuration(int longPressDurationMs)
    {
        if (longPressDurationMs == Controller.TouchpadLongPressDurationMs)
        {
            return;
        }

        Controller.ApplyTouchpadPreferences(
            Controller.TouchpadLightPressThreshold,
            Controller.TouchpadLightPressReleaseThreshold,
            Controller.TouchpadDeepPressThreshold,
            Controller.TouchpadDeepPressReleaseThreshold,
            longPressDurationMs);
    }

    private async Task CommitPressThresholdsAsync(TouchpadPressThresholds thresholds)
    {
        _inFlightPressThresholds = thresholds;
        await RunTouchpadHardwareActionAsync(async () =>
        {
            try
            {
                if (thresholds.LightStart == Controller.TouchpadLightPressThreshold &&
                    thresholds.LightRelease == Controller.TouchpadLightPressReleaseThreshold &&
                    thresholds.DeepStart == Controller.TouchpadDeepPressThreshold &&
                    thresholds.DeepRelease == Controller.TouchpadDeepPressReleaseThreshold)
                {
                    return;
                }

                await Controller.SetTouchpadHardwarePressAsync(
                    thresholds.LightStart,
                    thresholds.LightRelease,
                    thresholds.DeepStart,
                    thresholds.DeepRelease);
            }
            finally
            {
                if (_inFlightPressThresholds == thresholds)
                {
                    _inFlightPressThresholds = null;
                }
            }
        });
    }

    private async Task CommitFeedbackStrengthsAsync(TouchpadFeedbackStrengths strengths)
    {
        _inFlightFeedbackStrengths = strengths;
        await RunTouchpadHardwareActionAsync(async () =>
        {
            try
            {
                if (strengths.Normal == Controller.TouchpadFeedbackStrength &&
                    strengths.DeepPress == Controller.TouchpadDeepPressFeedbackStrength)
                {
                    return;
                }

                await Controller.SetTouchpadHardwareVibrationAsync(
                    strengths.Normal,
                    strengths.DeepPress);
            }
            finally
            {
                if (_inFlightFeedbackStrengths == strengths)
                {
                    _inFlightFeedbackStrengths = null;
                }
            }
        });
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(MeowBoxController.Touchpad) or
                                   nameof(MeowBoxController.TouchpadLightPressThreshold) or
                                   nameof(MeowBoxController.TouchpadLightPressReleaseThreshold) or
                                   nameof(MeowBoxController.TouchpadDeepPressThreshold) or
                                   nameof(MeowBoxController.TouchpadDeepPressReleaseThreshold) or
                                   nameof(MeowBoxController.TouchpadLongPressDurationMs) or
                                   nameof(MeowBoxController.TouchpadFeedbackStrength) or
                                   nameof(MeowBoxController.TouchpadDeepPressFeedbackStrength) or
                                   nameof(MeowBoxController.TouchpadDeepPressHapticsEnabled) or
                                   nameof(MeowBoxController.ShowEasterEggs)))
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isPageLoaded)
            {
                return;
            }

            if (e.PropertyName == nameof(MeowBoxController.Touchpad))
            {
                UnsubscribeTouchpadActionEditors();
                SubscribeTouchpadActionEditors();
            }

            if (e.PropertyName != nameof(MeowBoxController.ShowEasterEggs))
            {
                SyncTouchpadPreferenceControls();
                ScheduleTouchpadStateRefresh();
            }

            RequestRender();
        });
    }

    private void SyncTouchpadPreferenceControls()
    {
        var lightPressThreshold = _pendingPressThresholds?.LightStart ?? Controller.TouchpadLightPressThreshold;
        var deepPressThreshold = _pendingPressThresholds?.DeepStart ?? Controller.TouchpadDeepPressThreshold;
        var feedbackStrength = _pendingFeedbackStrengths?.Normal ?? Controller.TouchpadFeedbackStrength;
        var deepFeedbackStrength = _pendingFeedbackStrengths?.DeepPress ?? Controller.TouchpadDeepPressFeedbackStrength;
        var longPressDurationMs = _pendingLongPressDurationMs ?? Controller.TouchpadLongPressDurationMs;

        _touchpadPreferencesLoading = true;
        SetSelectedIntValue(TouchpadLightPressThresholdComboBox, lightPressThreshold);
        if (deepPressThreshold >= TouchpadHardwareSettings.DeepPressNeverThreshold)
        {
            SetSelectedNever(TouchpadDeepPressThresholdComboBox);
        }
        else
        {
            SetSelectedIntValue(TouchpadDeepPressThresholdComboBox, deepPressThreshold);
        }

        SetSelectedIntValue(TouchpadFeedbackStrengthComboBox, feedbackStrength);
        SetSelectedIntValue(TouchpadDeepPressFeedbackStrengthComboBox, deepFeedbackStrength);
        SetSelectedIntValue(TouchpadLongPressComboBox, longPressDurationMs);
        _touchpadPreferencesLoading = false;
    }

    private static bool IsSelectedNever(ComboBox comboBox)
    {
        return comboBox.SelectedItem is ComboBoxItem item &&
            string.Equals(item.Tag?.ToString(), "never", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetSelectedIntValue(ComboBox comboBox, int fallback)
    {
        if (comboBox.SelectedItem is ComboBoxItem item &&
            int.TryParse(item.Tag?.ToString(), out var value))
        {
            return value;
        }

        return fallback;
    }

    private static void SetSelectedIntValue(ComboBox comboBox, int value)
    {
        ComboBoxItem? closestItem = null;
        var closestDistance = int.MaxValue;

        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (!int.TryParse(item.Tag?.ToString(), out var itemValue))
            {
                continue;
            }

            var distance = Math.Abs(itemValue - value);
            if (distance < closestDistance)
            {
                closestDistance = distance;
                closestItem = item;
            }
        }

        if (closestItem is not null)
        {
            comboBox.SelectedItem = closestItem;
        }
    }

    private static void SetSelectedNever(ComboBox comboBox)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), "never", StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }
    }

    private static void CancelPendingDebounce(ref CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        var previous = cts;
        cts = null;
        previous.Cancel();
    }

    private void ScheduleDebouncedTouchpadAction(ref CancellationTokenSource? cts, Func<Task> action)
    {
        CancelPendingDebounce(ref cts);
        var nextCts = new CancellationTokenSource();
        cts = nextCts;
        _ = RunDebouncedTouchpadActionAsync(nextCts, action);
    }

    private async Task RunDebouncedTouchpadActionAsync(CancellationTokenSource cts, Func<Task> action)
    {
        var token = cts.Token;
        try
        {
            await Task.Delay(180, token);
            if (token.IsCancellationRequested || !_isPageLoaded)
            {
                return;
            }

            await action();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_longPressApplyCts, cts))
            {
                _longPressApplyCts = null;
            }
            else if (ReferenceEquals(_pressSensitivityApplyCts, cts))
            {
                _pressSensitivityApplyCts = null;
            }
            else if (ReferenceEquals(_feedbackApplyCts, cts))
            {
                _feedbackApplyCts = null;
            }

            cts.Dispose();
        }
    }

    private async Task RunTouchpadHardwareActionAsync(Func<Task> action)
    {
        await TouchpadHardwareGate.WaitAsync();
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            if (_isPageLoaded)
            {
                SyncTouchpadPreferenceControls();
                await ShowTouchpadErrorAsync(exception.Message);
            }
        }
        finally
        {
            TouchpadHardwareGate.Release();
        }
    }

    private async Task ShowTouchpadErrorAsync(string message)
    {
        if (!_isPageLoaded || Content?.XamlRoot is null)
        {
            return;
        }

        await ActionEditorDialogService.ShowMessageAsync(
            Content.XamlRoot,
            ResourceStringService.GetString("Touchpad.SettingsFailed.Title", "Touchpad settings failed"),
            message);
    }

    private void OnTouchpadLivePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        ScheduleTouchpadStateRefresh();
    }

    private void OnTouchpadContactsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ScheduleTouchpadStateRefresh();
    }

    private void RefreshVisibleContacts()
    {
        if (!Controller.ServiceRunning || Controller.TouchpadLive.IsVisualizerEmpty)
        {
            VisibleContacts.Clear();
            _smoothedContacts.Clear();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var activeSlots = new HashSet<int>();
        var orderedContacts = Controller.TouchpadLive.Contacts.ToList();
        for (var index = 0; index < orderedContacts.Count; index++)
        {
            var contact = orderedContacts[index];
            activeSlots.Add(contact.SlotIndex);

            var smoothed = GetSmoothedContact(contact, now);
            var snapshot = new TouchpadLiveContactSnapshot
            {
                SlotIndex = contact.SlotIndex,
                Tip = contact.Tip,
                Confidence = contact.Confidence,
                ContactId = contact.ContactId,
                X = (int)Math.Round(smoothed.X),
                Y = (int)Math.Round(smoothed.Y),
                Pressure = (int)Math.Round(smoothed.Pressure)
            };

            var viewModel = index < VisibleContacts.Count
                ? VisibleContacts[index]
                : new TouchpadLiveContactViewModel();
            viewModel.Update(snapshot);
            if (index >= VisibleContacts.Count)
            {
                VisibleContacts.Add(viewModel);
            }
        }

        while (VisibleContacts.Count > orderedContacts.Count)
        {
            VisibleContacts.RemoveAt(VisibleContacts.Count - 1);
        }

        foreach (var staleSlot in _smoothedContacts.Keys.Except(activeSlots).ToList())
        {
            _smoothedContacts.Remove(staleSlot);
        }
    }

    private SmoothedContactState GetSmoothedContact(TouchpadLiveContactViewModel contact, DateTimeOffset now)
    {
        if (!_smoothedContacts.TryGetValue(contact.SlotIndex, out var state))
        {
            state = new SmoothedContactState(contact.X, contact.Y, contact.Pressure, now);
            _smoothedContacts[contact.SlotIndex] = state;
            return state;
        }

        var elapsedMs = Math.Max(16d, (now - state.UpdatedAt).TotalMilliseconds);
        var blend = Math.Clamp(elapsedMs / 120d, 0.18d, 0.45d);

        state.X += (contact.X - state.X) * blend;
        state.Y += (contact.Y - state.Y) * blend;
        state.Pressure += (contact.Pressure - state.Pressure) * blend;
        state.UpdatedAt = now;
        _smoothedContacts[contact.SlotIndex] = state;
        return state;
    }

    private void OnTouchpadPreviewPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var preview = TouchpadPreviewCoordinateSpace.Create(
            TouchpadPreviewCoordinateSpace.FixedStageWidthDip,
            TouchpadPreviewCoordinateSpace.FixedStageHeightDip,
            Controller.Touchpad.SurfaceWidth,
            Controller.Touchpad.SurfaceHeight);
        if (preview is null)
        {
            return;
        }

        var point = e.GetCurrentPoint(TouchpadPreviewHost).Position;
        if (point.X < preview.PadLeft || point.X > preview.PadLeft + preview.PadWidth ||
            point.Y < preview.PadTop || point.Y > preview.PadTop + preview.PadHeight)
        {
            return;
        }

        var surfaceX = (point.X - preview.PadLeft) / preview.PadWidth * Controller.Touchpad.SurfaceWidth;
        var surfaceY = (point.Y - preview.PadTop) / preview.PadHeight * Controller.Touchpad.SurfaceHeight;

        TouchpadTriggerActionEditorViewModel targetEditor;
        if (TouchpadCornerRegionMath.ContainsPoint(Controller.Touchpad.LeftTopCorner.RegionId, Controller.Touchpad.LeftTopCorner.Bounds, surfaceX, surfaceY))
        {
            targetEditor = ReferenceEquals(Controller.Touchpad.SelectedActionEditor, Controller.Touchpad.LeftTopCorner.DeepPress)
                ? Controller.Touchpad.LeftTopCorner.LongPress
                : Controller.Touchpad.LeftTopCorner.DeepPress;
        }
        else if (TouchpadCornerRegionMath.ContainsPoint(Controller.Touchpad.RightTopCorner.RegionId, Controller.Touchpad.RightTopCorner.Bounds, surfaceX, surfaceY))
        {
            targetEditor = ReferenceEquals(Controller.Touchpad.SelectedActionEditor, Controller.Touchpad.RightTopCorner.DeepPress)
                ? Controller.Touchpad.RightTopCorner.LongPress
                : Controller.Touchpad.RightTopCorner.DeepPress;
        }
        else if (point.X <= preview.PadLeft + preview.EdgeOverlayWidth)
        {
            targetEditor = Controller.Touchpad.LeftEdgeSlide;
        }
        else if (point.X >= preview.PadLeft + preview.PadWidth - preview.EdgeOverlayWidth)
        {
            targetEditor = Controller.Touchpad.RightEdgeSlide;
        }
        else
        {
            targetEditor = Controller.Touchpad.MainRegionDeepPress;
        }

        Controller.Touchpad.SelectedActionEditor = targetEditor;
    }

    private void RenderTouchpadVisualization()
    {
        _renderPending = false;

        var preview = TouchpadPreviewCoordinateSpace.Create(
            TouchpadPreviewCoordinateSpace.FixedStageWidthDip,
            TouchpadPreviewCoordinateSpace.FixedStageHeightDip,
            Controller.Touchpad.SurfaceWidth,
            Controller.Touchpad.SurfaceHeight);
        if (preview is null)
        {
            return;
        }

        TouchpadCanvasEmptyStatePanel.Visibility = Visibility.Collapsed;

        var isLight = App.ThemeService.GetResolvedTheme() == ElementTheme.Light;
        var palette = GetTouchpadPalette();
        var selectedZone = ResolveSelectedZoneKey();
        var signature = new StaticLayerSignature(
            Controller.Touchpad.SurfaceWidth,
            Controller.Touchpad.SurfaceHeight,
            isLight,
            Controller.ShowEasterEggs,
            selectedZone);

        if (_renderedStaticLayer != signature)
        {
            TouchpadSurfaceCanvas.Children.Clear();
            TouchpadGuideCanvas.Children.Clear();

            // Layer 0 (Bottom): Opaque pad surface + subtle inner grid lines
            var padShape = new ShapePath
            {
                Data = preview.CreatePadClipGeometry(),
                Fill = CreateBrush(palette.PadFill)
            };
            TouchpadSurfaceCanvas.Children.Add(padShape);
            AddGridLines(preview, palette);

            // Layer 1 (Independent watermark layer): Centered cat paw
            if (Controller.ShowEasterEggs)
            {
                AddPawTexture(preview);
            }
            else
            {
                TouchpadPawImage.Visibility = Visibility.Collapsed;
            }

            // Layer 2 (Middle -> Top): L/R edges strictly below LT/RT arcs, then 100% opaque LT/RT corners on top
            AddEdgeSlideOverlays(preview, palette, selectedZone);
            AddCornerOverlays(preview, palette, selectedZone);

            // Outer pad perimeter stroke
            var isMainSelected = string.Equals(selectedZone, "MAIN", StringComparison.Ordinal);
            var padOutline = new ShapePath
            {
                Data = preview.CreatePadClipGeometry(),
                Stroke = CreateBrush(isMainSelected ? palette.SelectedOverlayStroke : palette.OverlayStroke),
                StrokeThickness = isMainSelected ? 1.6d : PreviewStrokeThickness
            };
            TouchpadGuideCanvas.Children.Add(padOutline);

            _renderedStaticLayer = signature;
        }

        var state = Controller.TouchpadLive;
        if (state.IsVisualizerEmpty)
        {
            HideAllPooledContacts();
            _displayPressure = 0;
            _lastDisplayPressureAt = default;
            _pressureDescriptionValue = 0;
            _lastPressureDescriptionAt = default;
            if (state.ServiceAvailable)
            {
                UpdatePressureDescriptionText(0);
            }
            else
            {
                TouchpadPressureTextBlock.Text = state.StatusText;
            }

            return;
        }

        var displayPressure = GetDisplayedPressure(state);
        UpdatePressureDescriptionText(GetPressureDescriptionValue(state));
        UpdatePooledContacts(displayPressure, preview, palette);
    }

    private string ResolveSelectedZoneKey()
    {
        var selected = Controller.Touchpad.SelectedActionEditor;
        if (selected is null)
        {
            return string.Empty;
        }

        if (ReferenceEquals(selected, Controller.Touchpad.LeftTopCorner.DeepPress) ||
            ReferenceEquals(selected, Controller.Touchpad.LeftTopCorner.LongPress))
        {
            return "LT";
        }

        if (ReferenceEquals(selected, Controller.Touchpad.RightTopCorner.DeepPress) ||
            ReferenceEquals(selected, Controller.Touchpad.RightTopCorner.LongPress))
        {
            return "RT";
        }

        if (ReferenceEquals(selected, Controller.Touchpad.LeftEdgeSlide))
        {
            return "L";
        }

        if (ReferenceEquals(selected, Controller.Touchpad.RightEdgeSlide))
        {
            return "R";
        }

        if (ReferenceEquals(selected, Controller.Touchpad.MainRegionDeepPress))
        {
            return "MAIN";
        }

        return string.Empty;
    }

    private void AddPawTexture(TouchpadPreviewCoordinateSpace preview)
    {
        // GP4 mist-line paw (viewBox 228x206): baked low-contrast fill-opacity (0.065/0.06) + stroke-opacity (0.22/0.20)
        var width = Math.Min(preview.PadWidth * 0.44d, preview.PadHeight * 0.62d);
        var height = width * (206d / 228d);
        TouchpadPawImage.Width = width;
        TouchpadPawImage.Height = height;
        TouchpadPawImage.Opacity = 1.0d;
        TouchpadPawImage.Visibility = Visibility.Visible;

        Canvas.SetLeft(TouchpadPawImage, preview.PadLeft + ((preview.PadWidth - width) / 2d));
        Canvas.SetTop(TouchpadPawImage, preview.PadTop + ((preview.PadHeight - height) * 0.48d));
    }

    private async void UpdateTouchpadPawSource()
    {
        var theme = App.ThemeService.GetResolvedTheme();
        var fill = ThemeResourceHelper.GetHexColor(theme, "AppTouchpadPawTintColor");

        var source = await SvgAssetTintService.CreateTintedImageSourceAsync("cat-paw.svg", fill);
        if (App.ThemeService.GetResolvedTheme() == theme)
        {
            TouchpadPawImage.Source = source;
        }
    }

    private void AddCornerOverlays(TouchpadPreviewCoordinateSpace preview, TouchpadVisualizerPalette palette, string selectedZone)
    {
        var regions = new[]
        {
            (ViewModel: Controller.Touchpad.LeftTopCorner, Label: "LT"),
            (ViewModel: Controller.Touchpad.RightTopCorner, Label: "RT")
        };

        foreach (var region in regions)
        {
            var isSelected = string.Equals(selectedZone, region.Label, StringComparison.Ordinal);
            var overlayInfo = preview.DescribeCorner(region.ViewModel.RegionId, region.ViewModel.Bounds);
            var overlay = new ShapePath
            {
                Data = overlayInfo.Geometry,
                Fill = CreateBrush(isSelected ? palette.SelectedOverlayFill : palette.OverlayFill)
            };
            TouchpadGuideCanvas.Children.Add(overlay);

            var stroke = new ShapePath
            {
                Data = overlayInfo.StrokeGeometry,
                Stroke = CreateBrush(isSelected ? palette.SelectedOverlayStroke : palette.OverlayStroke),
                StrokeThickness = isSelected ? 1.6d : PreviewStrokeThickness
            };
            TouchpadGuideCanvas.Children.Add(stroke);

            var label = new TextBlock
            {
                Text = region.Label,
                Foreground = CreateBrush(isSelected ? palette.SelectedOverlayLabel : palette.OverlayLabel),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            };
            TouchpadGuideCanvas.Children.Add(label);
            label.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));

            Canvas.SetLeft(label, overlayInfo.LabelCenter.X - (label.DesiredSize.Width / 2));
            Canvas.SetTop(label, overlayInfo.LabelCenter.Y - (label.DesiredSize.Height / 2));
        }
    }

    private void AddEdgeSlideOverlays(TouchpadPreviewCoordinateSpace preview, TouchpadVisualizerPalette palette, string selectedZone)
    {
        var leftOverlay = preview.DescribeEdge(
            leftSide: true,
            Controller.Touchpad.LeftTopCorner.RegionId,
            Controller.Touchpad.LeftTopCorner.Bounds);
        AddEdgeOverlay(leftOverlay, "L", palette, string.Equals(selectedZone, "L", StringComparison.Ordinal));

        var rightOverlay = preview.DescribeEdge(
            leftSide: false,
            Controller.Touchpad.RightTopCorner.RegionId,
            Controller.Touchpad.RightTopCorner.Bounds);
        AddEdgeOverlay(rightOverlay, "R", palette, string.Equals(selectedZone, "R", StringComparison.Ordinal));
    }

    private void AddEdgeOverlay(TouchpadPreviewEdgeOverlay overlay, string labelText, TouchpadVisualizerPalette palette, bool isSelected)
    {
        if (overlay.Height <= 1d || overlay.Width <= 1d)
        {
            return;
        }

        var shape = new ShapePath
        {
            Data = overlay.Geometry,
            Fill = CreateBrush(isSelected ? palette.SelectedOverlayFill : palette.OverlayFill)
        };
        TouchpadGuideCanvas.Children.Add(shape);

        var stroke = new ShapePath
        {
            Data = overlay.StrokeGeometry,
            Stroke = CreateBrush(isSelected ? palette.SelectedOverlayStroke : palette.OverlayStroke),
            StrokeThickness = isSelected ? 1.6d : PreviewStrokeThickness
        };
        TouchpadGuideCanvas.Children.Add(stroke);

        var label = new TextBlock
        {
            Text = labelText,
            Foreground = CreateBrush(isSelected ? palette.SelectedOverlayLabel : palette.OverlayLabel),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        TouchpadGuideCanvas.Children.Add(label);
        label.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(label, overlay.LabelCenter.X - (label.DesiredSize.Width / 2));
        Canvas.SetTop(label, overlay.LabelCenter.Y - (label.DesiredSize.Height / 2));
    }

    private void AddGridLines(TouchpadPreviewCoordinateSpace preview, TouchpadVisualizerPalette palette)
    {
        var horizontalInset = Math.Max(14d, preview.EdgeOverlayWidth + 8d);
        for (var index = 1; index < 4; index++)
        {
            var vertical = new Line
            {
                X1 = preview.PadLeft + (preview.PadWidth * index / 4d),
                Y1 = preview.PadTop + 14,
                X2 = preview.PadLeft + (preview.PadWidth * index / 4d),
                Y2 = preview.PadTop + preview.PadHeight - 14,
                Stroke = CreateBrush(palette.Grid),
                StrokeThickness = 1
            };
            TouchpadSurfaceCanvas.Children.Add(vertical);

            var horizontal = new Line
            {
                X1 = preview.PadLeft + horizontalInset,
                Y1 = preview.PadTop + (preview.PadHeight * index / 4d),
                X2 = preview.PadLeft + preview.PadWidth - horizontalInset,
                Y2 = preview.PadTop + (preview.PadHeight * index / 4d),
                Stroke = CreateBrush(palette.Grid),
                StrokeThickness = 1
            };
            TouchpadSurfaceCanvas.Children.Add(horizontal);
        }
    }

    private void UpdatePooledContacts(double displayPressure, TouchpadPreviewCoordinateSpace preview, TouchpadVisualizerPalette palette)
    {
        var showHalo = displayPressure >= Controller.Touchpad.LightPressThreshold;
        var color = GetPressureColor(displayPressure, palette);
        var haloColor = ColorHelper.FromArgb(palette.ContactHaloAlpha, color.R, color.G, color.B);

        var count = VisibleContacts.Count;
        EnsureContactPoolSize(count);

        for (var i = 0; i < count; i++)
        {
            var contact = VisibleContacts[i];
            var slot = _contactPool[i];
            var point = preview.MapContact(contact.X, contact.Y);
            var ratio = Math.Clamp(contact.Pressure / PressureScaleMax, 0d, 1d);
            var radius = 9 + (ratio * 12);

            if (showHalo)
            {
                var haloSize = (radius * 2) + 14;
                slot.Halo.Width = haloSize;
                slot.Halo.Height = haloSize;
                slot.HaloBrush.Color = haloColor;
                slot.Halo.Visibility = Visibility.Visible;
                Canvas.SetLeft(slot.Halo, point.X - (haloSize / 2));
                Canvas.SetTop(slot.Halo, point.Y - (haloSize / 2));
            }
            else
            {
                slot.Halo.Visibility = Visibility.Collapsed;
            }

            var diameter = radius * 2;
            slot.Circle.Width = diameter;
            slot.Circle.Height = diameter;
            slot.CircleBrush.Color = contact.Tip ? color : palette.ContactInactive;
            slot.CircleStrokeBrush.Color = palette.ContactStroke;
            slot.Circle.Visibility = Visibility.Visible;
            Canvas.SetLeft(slot.Circle, point.X - radius);
            Canvas.SetTop(slot.Circle, point.Y - radius);

            slot.Label.Text = contact.Label;
            slot.LabelBrush.Color = palette.ContactLabel;
            slot.Label.Visibility = Visibility.Visible;
            slot.Label.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(slot.Label, point.X - (slot.Label.DesiredSize.Width / 2));
            Canvas.SetTop(slot.Label, point.Y - (slot.Label.DesiredSize.Height / 2));
        }

        for (var i = count; i < _contactPool.Count; i++)
        {
            var slot = _contactPool[i];
            slot.Halo.Visibility = Visibility.Collapsed;
            slot.Circle.Visibility = Visibility.Collapsed;
            slot.Label.Visibility = Visibility.Collapsed;
        }
    }

    private void EnsureContactPoolSize(int requiredCount)
    {
        while (_contactPool.Count < requiredCount)
        {
            var haloBrush = new SolidColorBrush(Colors.Transparent);
            var circleBrush = new SolidColorBrush(Colors.Transparent);
            var strokeBrush = new SolidColorBrush(Colors.Transparent);
            var labelBrush = new SolidColorBrush(Colors.Transparent);

            var halo = new Ellipse
            {
                Fill = haloBrush,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            var circle = new Ellipse
            {
                Fill = circleBrush,
                Stroke = strokeBrush,
                StrokeThickness = 1.5,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            var label = new TextBlock
            {
                Foreground = labelBrush,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };

            TouchpadCanvas.Children.Add(halo);
            TouchpadCanvas.Children.Add(circle);
            TouchpadCanvas.Children.Add(label);
            _contactPool.Add(new ContactVisualSlot(halo, circle, label, haloBrush, circleBrush, strokeBrush, labelBrush));
        }
    }

    private void HideAllPooledContacts()
    {
        for (var i = 0; i < _contactPool.Count; i++)
        {
            var slot = _contactPool[i];
            slot.Halo.Visibility = Visibility.Collapsed;
            slot.Circle.Visibility = Visibility.Collapsed;
            slot.Label.Visibility = Visibility.Collapsed;
        }
    }

    private double GetDisplayedPressure(TouchpadLiveStateViewModel state)
    {
        var target = Math.Clamp(state.Pressure, 0d, PressureScaleMax);
        if (!state.HasInteraction && !state.ButtonPressed && target <= 0d)
        {
            _displayPressure = 0d;
            _lastDisplayPressureAt = state.Timestamp != default ? state.Timestamp : DateTimeOffset.UtcNow;
            return 0d;
        }

        var now = state.Timestamp != default ? state.Timestamp : DateTimeOffset.UtcNow;
        if (_lastDisplayPressureAt == default)
        {
            _displayPressure = target;
            _lastDisplayPressureAt = now;
            return _displayPressure;
        }

        var elapsedMs = Math.Max(16d, (now - _lastDisplayPressureAt).TotalMilliseconds);
        _lastDisplayPressureAt = now;

        var blend = Math.Clamp(elapsedMs / 140d, 0.18d, 0.52d);
        _displayPressure += (target - _displayPressure) * blend;

        if (Math.Abs(target - _displayPressure) < 1.5d || (!state.HasInteraction && target <= 0d && _displayPressure < 4d))
        {
            _displayPressure = target;
        }

        return _displayPressure;
    }

    private double GetPressureDescriptionValue(TouchpadLiveStateViewModel state)
    {
        var target = Math.Clamp(state.Pressure, 0d, PressureScaleMax);
        if (!state.HasInteraction && !state.ButtonPressed && target <= 0d)
        {
            _pressureDescriptionValue = 0d;
            _lastPressureDescriptionAt = state.Timestamp != default ? state.Timestamp : DateTimeOffset.UtcNow;
            return 0d;
        }

        var now = state.Timestamp != default ? state.Timestamp : DateTimeOffset.UtcNow;
        if (_lastPressureDescriptionAt == default)
        {
            _pressureDescriptionValue = target;
            _lastPressureDescriptionAt = now;
            return _pressureDescriptionValue;
        }

        var elapsedMs = Math.Max(16d, (now - _lastPressureDescriptionAt).TotalMilliseconds);
        _lastPressureDescriptionAt = now;

        var blend = Math.Clamp(elapsedMs / 220d, 0.08d, 0.18d);
        _pressureDescriptionValue += (target - _pressureDescriptionValue) * blend;

        if (Math.Abs(target - _pressureDescriptionValue) < 1.2d || (!state.HasInteraction && target <= 0d && _pressureDescriptionValue < 3d))
        {
            _pressureDescriptionValue = target;
        }

        return _pressureDescriptionValue;
    }

    private Windows.UI.Color GetPressureColor(double pressure, TouchpadVisualizerPalette palette)
    {
        pressure = Math.Clamp(pressure, 0d, PressureScaleMax);
        var thresholds = TouchpadHardwareSettings.NormalizePressThresholds(
            Controller.Touchpad.LightPressThreshold,
            Controller.Touchpad.LightPressReleaseThreshold,
            Controller.Touchpad.DeepPressThreshold,
            Controller.Touchpad.DeepPressReleaseThreshold);
        var lightPressThreshold = thresholds.LightStart;
        var deepPressThreshold = thresholds.DeepStart;
        var redPressureThreshold = Math.Max(RedPressureThreshold, deepPressThreshold + 300d);

        if (pressure <= 0d)
        {
            return palette.ContactInactive;
        }

        if (pressure <= lightPressThreshold)
        {
            return LerpColor(palette.ContactInactive, palette.PressureLight, pressure / lightPressThreshold);
        }

        if (pressure <= deepPressThreshold)
        {
            return LerpColor(
                palette.PressureLight,
                palette.PressureMedium,
                (pressure - lightPressThreshold) / (deepPressThreshold - lightPressThreshold));
        }

        if (pressure <= redPressureThreshold)
        {
            return LerpColor(
                palette.PressureMedium,
                palette.PressureHigh,
                (pressure - deepPressThreshold) / (redPressureThreshold - deepPressThreshold));
        }

        return palette.PressureHigh;
    }

    private static SolidColorBrush CreateBrush(Windows.UI.Color color) => new(color);

    private static TouchpadVisualizerPalette GetTouchpadPalette()
    {
        var theme = App.ThemeService.GetResolvedTheme();
        var isLight = theme == ElementTheme.Light;
        return new TouchpadVisualizerPalette(
            PadFill: ThemeResourceHelper.GetColor(theme, "AppTouchpadPadFillColor"),
            OverlayFill: ThemeResourceHelper.GetColor(theme, "AppTouchpadZoneFillColor"),
            OverlayStroke: ThemeResourceHelper.GetColor(theme, "AppTouchpadZoneStrokeColor"),
            SelectedOverlayFill: ThemeResourceHelper.GetColor(theme, "AppTouchpadSelectedFillColor"),
            SelectedOverlayStroke: ThemeResourceHelper.GetColor(theme, "SystemAccentColor"),
            SelectedOverlayLabel: ThemeResourceHelper.GetColor(theme, "AppAccentTextColor"),
            Grid: ThemeResourceHelper.GetColor(theme, "AppTouchpadGridColor"),
            OverlayLabel: ThemeResourceHelper.GetColor(theme, "AppTouchpadZoneLabelColor"),
            ContactInactive: ThemeResourceHelper.GetColor(theme, "AppTouchpadContactInactiveColor"),
            ContactStroke: ThemeResourceHelper.GetColor(theme, "AppTouchpadContactStrokeColor"),
            ContactLabel: ThemeResourceHelper.GetColor(theme, "TextOnAccentFillColorPrimaryBrush"),
            PressureLight: ThemeResourceHelper.GetColor(theme, "SystemAccentColor"),
            PressureMedium: ThemeResourceHelper.GetColor(theme, "SemanticWarningColor"),
            PressureHigh: ThemeResourceHelper.GetColor(theme, "SemanticDangerColor"),
            ContactHaloAlpha: isLight ? (byte)42 : (byte)52);
    }

    private void UpdatePressureDescriptionText(double pressure)
    {
        TouchpadPressureTextBlock.Text = string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            ResourceStringService.GetString("Touchpad.Pressure.Format", "Pressure: {0}"),
            (int)Math.Round(pressure));
    }

    private static Windows.UI.Color LerpColor(Windows.UI.Color from, Windows.UI.Color to, double t)
    {
        t = Math.Clamp(t, 0d, 1d);
        return ColorHelper.FromArgb(
            (byte)(from.A + ((to.A - from.A) * t)),
            (byte)(from.R + ((to.R - from.R) * t)),
            (byte)(from.G + ((to.G - from.G) * t)),
            (byte)(from.B + ((to.B - from.B) * t)));
    }

    private void RequestRender()
    {
        if (_renderPending)
        {
            return;
        }

        _renderPending = true;
        DispatcherQueue.TryEnqueue(RenderTouchpadVisualization);
    }

    private void ScheduleTouchpadStateRefresh()
    {
        if (_touchpadStateRefreshPending)
        {
            return;
        }

        _touchpadStateRefreshPending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _touchpadStateRefreshPending = false;
            RefreshVisibleContacts();
            RequestRender();
        });
    }

    private async void TrySaveTouchpadConfigurationAsync()
    {
        if (Controller.IsReloadingConfiguration)
        {
            return;
        }

        try
        {
            Controller.ScheduleSaveTouchpadConfiguration();
        }
        catch (Exception exception)
        {
            await ActionEditorDialogService.ShowMessageAsync(
                Content.XamlRoot,
                ResourceStringService.GetString("Mappings.Messages.SaveFailed.Title", "Could not save mapping"),
                exception.Message);
        }
    }

    private static TouchpadTriggerActionEditorViewModel? GetActionEditor(object sender)
    {
        return (sender as FrameworkElement)?.DataContext as TouchpadTriggerActionEditorViewModel;
    }

    private sealed record ContactVisualSlot(
        Ellipse Halo,
        Ellipse Circle,
        TextBlock Label,
        SolidColorBrush HaloBrush,
        SolidColorBrush CircleBrush,
        SolidColorBrush CircleStrokeBrush,
        SolidColorBrush LabelBrush);

    private readonly record struct StaticLayerSignature(
        int SurfaceWidth,
        int SurfaceHeight,
        bool IsLight,
        bool ShowEasterEggs,
        string SelectedZone);

    private struct SmoothedContactState(double x, double y, double pressure, DateTimeOffset updatedAt)
    {
        public double X { get; set; } = x;
        public double Y { get; set; } = y;
        public double Pressure { get; set; } = pressure;
        public DateTimeOffset UpdatedAt { get; set; } = updatedAt;
    }

    private readonly record struct TouchpadVisualizerPalette(
        Windows.UI.Color PadFill,
        Windows.UI.Color OverlayFill,
        Windows.UI.Color OverlayStroke,
        Windows.UI.Color SelectedOverlayFill,
        Windows.UI.Color SelectedOverlayStroke,
        Windows.UI.Color SelectedOverlayLabel,
        Windows.UI.Color Grid,
        Windows.UI.Color OverlayLabel,
        Windows.UI.Color ContactInactive,
        Windows.UI.Color ContactStroke,
        Windows.UI.Color ContactLabel,
        Windows.UI.Color PressureLight,
        Windows.UI.Color PressureMedium,
        Windows.UI.Color PressureHigh,
        byte ContactHaloAlpha);
}
