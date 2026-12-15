using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Controller.ViewModels;

public sealed class TouchpadConfigurationViewModel : ObservableObject
{
    private bool _enabled;
    private int _lightPressThreshold;
    private int _lightPressReleaseThreshold;
    private int _deepPressThreshold;
    private int _deepPressReleaseThreshold;
    private int _longPressDurationMs;
    private int _feedbackStrength;
    private int _deepPressFeedbackStrength;
    private TouchpadTriggerActionEditorViewModel? _selectedActionEditor;

    public TouchpadConfigurationViewModel(TouchpadConfiguration? model = null)
    {
        model ??= new TouchpadConfiguration();
        _enabled = model.Enabled;
        var pressThresholds = TouchpadHardwareSettings.NormalizeAutomaticPressThresholds(
            model.LightPressThreshold,
            model.DeepPressThreshold);
        _lightPressThreshold = pressThresholds.LightStart;
        _lightPressReleaseThreshold = pressThresholds.LightRelease;
        _deepPressThreshold = pressThresholds.DeepStart;
        _deepPressReleaseThreshold = pressThresholds.DeepRelease;
        _longPressDurationMs = model.LongPressDurationMs <= 0
            ? RuntimeDefaults.DefaultTouchpadCornerLongPressDurationMs
            : model.LongPressDurationMs;
        var feedbackStrengths = TouchpadHardwareSettings.NormalizeFeedbackStrengths(
            model.FeedbackStrength, model.DeepPressFeedbackStrength);
        _feedbackStrength = feedbackStrengths.Normal;
        _deepPressFeedbackStrength = feedbackStrengths.DeepPress;

        MainRegionDeepPress = new TouchpadTriggerActionEditorViewModel(
            ResourceStringService.GetString("Touchpad.Trigger.MainDeepPress.Title", "Deep press · Main region"),
            ResourceStringService.GetString("Touchpad.Trigger.MainDeepPress.Description", "Runs once when a touch in the main region reaches the built-in deep press level. L, R, LT, and RT are excluded."),
            null,
            model.DeepPressAction);
        FiveFingerPinchIn = new TouchpadTriggerActionEditorViewModel(
            ResourceStringService.GetString("Touchpad.Trigger.FiveFingerPinchIn.Title", "Five-finger gesture · Pinch in"),
            ResourceStringService.GetString("Touchpad.Trigger.FiveFingerPinchIn.Description", "Runs once when five contacts move inward together far enough, then stays latched until all fingers are lifted."),
            null,
            model.FiveFingerPinchInAction);
        FiveFingerPinchOut = new TouchpadTriggerActionEditorViewModel(
            ResourceStringService.GetString("Touchpad.Trigger.FiveFingerPinchOut.Title", "Five-finger gesture · Pinch out"),
            ResourceStringService.GetString("Touchpad.Trigger.FiveFingerPinchOut.Description", "Runs once when five contacts spread outward together far enough, then stays latched until all fingers are lifted."),
            null,
            model.FiveFingerPinchOutAction);
        LeftEdgeSlide = new TouchpadTriggerActionEditorViewModel(
            ResourceStringService.GetString("Touchpad.Trigger.LeftSlide.Title", "Slide adjust · Left side"),
            ResourceStringService.GetString("Touchpad.Trigger.LeftSlide.Description", "Choose what vertical dragging in the left edge region controls."),
            null,
            model.LeftEdgeSlideAction,
            simpleEdgeSlideMapping: true);
        RightEdgeSlide = new TouchpadTriggerActionEditorViewModel(
            ResourceStringService.GetString("Touchpad.Trigger.RightSlide.Title", "Slide adjust · Right side"),
            ResourceStringService.GetString("Touchpad.Trigger.RightSlide.Description", "Choose what vertical dragging in the right edge region controls."),
            null,
            model.RightEdgeSlideAction,
            simpleEdgeSlideMapping: true);
        LeftTopCorner = new TouchpadCornerRegionViewModel(
            TouchpadCornerRegionId.LeftTop,
            model.LeftTopCorner);
        RightTopCorner = new TouchpadCornerRegionViewModel(
            TouchpadCornerRegionId.RightTop,
            model.RightTopCorner);
        GuidanceLines =
        [
            ResourceStringService.GetString("Touchpad.Guidance.MainExcludesCorners", "Main-region deep press excludes L, R, LT, and RT."),
            ResourceStringService.GetString("Touchpad.Guidance.FiveFingerPinchIn", "Five-finger pinch-in fires once per touch session after the group contracts enough."),
            ResourceStringService.GetString("Touchpad.Guidance.FiveFingerPinchOut", "Five-finger pinch-out also fires once per touch session after the group expands enough."),
            ResourceStringService.GetString("Touchpad.Guidance.EdgeSlideMapping", "Left-side and right-side drag can each be mapped to volume or brightness."),
            ResourceStringService.GetString("Touchpad.Guidance.CornerActions", "LT and RT can each run separate deep-press and long-press actions."),
            ResourceStringService.GetString("Touchpad.Guidance.LongPressAdjustable", "Long-press timing can be adjusted from the touchpad settings panel.")
        ];

        CornerRegions = [LeftTopCorner, RightTopCorner];
        AllActionEditors =
        [
            FiveFingerPinchIn,
            FiveFingerPinchOut,
            MainRegionDeepPress,
            LeftTopCorner.DeepPress,
            RightTopCorner.DeepPress,
            LeftTopCorner.LongPress,
            RightTopCorner.LongPress,
            LeftEdgeSlide,
            RightEdgeSlide
        ];
        SelectedActionEditor = AllActionEditors.FirstOrDefault();

        foreach (var editor in AllActionEditors)
        {
            editor.Action.PropertyChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(HasAnyAssignedAction));
            };
        }
    }

    public bool Enabled
    {
        get => _enabled;
        set => SetProperty(ref _enabled, value);
    }

    public int DeepPressThreshold
    {
        get => _deepPressThreshold;
        set
        {
            var thresholds = TouchpadHardwareSettings.NormalizeAutomaticPressThresholds(
                LightPressThreshold,
                value);
            if (SetProperty(ref _deepPressThreshold, thresholds.DeepStart))
            {
                DeepPressReleaseThreshold = thresholds.DeepRelease;
            }
        }
    }

    public int DeepPressReleaseThreshold
    {
        get => _deepPressReleaseThreshold;
        set => SetProperty(ref _deepPressReleaseThreshold, TouchpadHardwareSettings.NormalizePressThresholds(
            LightPressThreshold,
            LightPressReleaseThreshold,
            DeepPressThreshold,
            value).DeepRelease);
    }

    public int LightPressThreshold
    {
        get => _lightPressThreshold;
        set
        {
            var thresholds = TouchpadHardwareSettings.NormalizeAutomaticPressThresholds(
                value,
                DeepPressThreshold);
            if (SetProperty(ref _lightPressThreshold, thresholds.LightStart))
            {
                LightPressReleaseThreshold = thresholds.LightRelease;
            }
        }
    }

    public int LightPressReleaseThreshold
    {
        get => _lightPressReleaseThreshold;
        set => SetProperty(ref _lightPressReleaseThreshold, TouchpadHardwareSettings.NormalizePressThresholds(
            LightPressThreshold,
            value,
            DeepPressThreshold,
            DeepPressReleaseThreshold).LightRelease);
    }

    public int LongPressDurationMs
    {
        get => _longPressDurationMs;
        set => SetProperty(ref _longPressDurationMs, Math.Clamp(value, 200, 3000));
    }

    public int FeedbackStrength
    {
        get => _feedbackStrength;
        set => SetProperty(ref _feedbackStrength, TouchpadHardwareSettings.NormalizeFeedbackStrengths(
            value, DeepPressFeedbackStrength).Normal);
    }

    public int DeepPressFeedbackStrength
    {
        get => _deepPressFeedbackStrength;
        set => SetProperty(ref _deepPressFeedbackStrength, TouchpadHardwareSettings.NormalizeFeedbackStrengths(
            FeedbackStrength,
            value).DeepPress);
    }

    public TouchpadTriggerActionEditorViewModel? SelectedActionEditor
    {
        get => _selectedActionEditor;
        set => SetProperty(ref _selectedActionEditor, value);
    }

    public int SurfaceWidth => RuntimeDefaults.DefaultTouchpadSurfaceWidth;

    public int SurfaceHeight => RuntimeDefaults.DefaultTouchpadSurfaceHeight;

    public bool HasAnyAssignedAction => AllActionEditors.Any(item => item.Action.HasAssignedAction);

    public TouchpadTriggerActionEditorViewModel MainRegionDeepPress { get; }

    public ActionDefinitionViewModel DeepPressAction => MainRegionDeepPress.Action;

    public TouchpadTriggerActionEditorViewModel FiveFingerPinchIn { get; }

    public TouchpadTriggerActionEditorViewModel FiveFingerPinchOut { get; }

    public TouchpadTriggerActionEditorViewModel LeftEdgeSlide { get; }

    public TouchpadTriggerActionEditorViewModel RightEdgeSlide { get; }

    public TouchpadCornerRegionViewModel LeftTopCorner { get; }

    public TouchpadCornerRegionViewModel RightTopCorner { get; }

    public IReadOnlyList<string> GuidanceLines { get; }

    public IReadOnlyList<TouchpadCornerRegionViewModel> CornerRegions { get; }

    public IReadOnlyList<TouchpadTriggerActionEditorViewModel> AllActionEditors { get; }

    public TouchpadConfiguration ToConfiguration()
    {
        return new TouchpadConfiguration
        {
            Enabled = HasAnyAssignedAction,
            LightPressThreshold = LightPressThreshold,
            DeepPressThreshold = DeepPressThreshold,
            LongPressDurationMs = LongPressDurationMs,
            FeedbackStrength = FeedbackStrength,
            DeepPressFeedbackStrength = DeepPressFeedbackStrength,
            DeepPressAction = MainRegionDeepPress.Action.ToConfiguration(),
            FiveFingerPinchInAction = FiveFingerPinchIn.Action.ToConfiguration(),
            FiveFingerPinchOutAction = FiveFingerPinchOut.Action.ToConfiguration(),
            LeftEdgeSlideAction = LeftEdgeSlide.Action.ToConfiguration(),
            RightEdgeSlideAction = RightEdgeSlide.Action.ToConfiguration(),
            LeftTopCorner = LeftTopCorner.ToConfiguration(),
            RightTopCorner = RightTopCorner.ToConfiguration()
        };
    }
}
