using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;

namespace MeowBox.Controller.Controls;

public enum CatDecorationMode
{
    Peek,
    PerformanceSilent,
    PerformanceSmart,
    PerformanceExtreme,
    PerformanceBattery,
    SettingsStretch
}

public sealed partial class InteractiveCatControl : UserControl
{
    private readonly DispatcherQueueTimer _ambientTimer;
    private readonly DispatcherQueueTimer _petRestoreTimer;
    private readonly List<Storyboard> _activeLoopStoryboards = new();
    private Storyboard? _transientStoryboard;
    private Storyboard? _reactionStoryboard;
    private Storyboard? _revealStoryboard;
    private CatDecorationMode _mode = CatDecorationMode.Peek;
    private bool _isActive;
    private bool _isLoaded;
    private bool _isPetted;
    private int _petToggleCount;
    private int _ambientTickCount;

    public InteractiveCatControl()
    {
        InitializeComponent();

        _ambientTimer = DispatcherQueue.CreateTimer();
        _ambientTimer.Interval = TimeSpan.FromMilliseconds(3200);
        _ambientTimer.Tick += OnAmbientTimerTick;

        _petRestoreTimer = DispatcherQueue.CreateTimer();
        _petRestoreTimer.Interval = TimeSpan.FromMilliseconds(950);
        _petRestoreTimer.IsRepeating = false;
        _petRestoreTimer.Tick += OnPetRestoreTimerTick;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
    }

    public CatDecorationMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value)
            {
                return;
            }

            _mode = value;
            ApplyModeAndTheme();
            SyncAnimationState();
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
            {
                return;
            }

            _isActive = value;
            SyncAnimationState();
        }
    }

    public void LookAt(Point pointInControlSpace)
    {
        if (!_isLoaded || !_isActive || _mode != CatDecorationMode.Peek || _isPetted)
        {
            return;
        }

        if (ActualWidth <= 1 || ActualHeight <= 1)
        {
            return;
        }

        // Normalize cursor vector relative to the cat's eye midline inside the control.
        var eyeCenterX = ActualWidth * 0.5;
        var eyeCenterY = ActualHeight * 0.56;
        var dx = pointInControlSpace.X - eyeCenterX;
        var dy = pointInControlSpace.Y - eyeCenterY;
        var distance = Math.Sqrt((dx * dx) + (dy * dy));
        if (distance < 0.001)
        {
            return;
        }

        var strength = Math.Min(1.0, distance / 180.0);
        var nx = (dx / distance) * strength;
        var ny = (dy / distance) * strength;

        var offsetX = Math.Clamp(nx * 2.5, -2.5, 2.5);
        var offsetY = Math.Clamp(ny * 1.7, -1.7, 1.7);

        PeekLeftPupilTransform.X = offsetX;
        PeekLeftPupilTransform.Y = offsetY;
        PeekRightPupilTransform.X = offsetX;
        PeekRightPupilTransform.Y = offsetY;
    }

    public void ResetGaze()
    {
        PeekLeftPupilTransform.X = 0;
        PeekLeftPupilTransform.Y = 0;
        PeekRightPupilTransform.X = 0;
        PeekRightPupilTransform.Y = 0;
    }

    public void Nudge()
    {
        if (!_isLoaded || !_isActive || _mode != CatDecorationMode.Peek)
        {
            return;
        }

        StopTransientStoryboard();
        var sb = new Storyboard();
        var tilt = new DoubleAnimationUsingKeyFrames();
        tilt.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0 });
        tilt.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110)), Value = -3.5 });
        tilt.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), Value = 1.5 });
        tilt.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(380)), Value = 0 });
        Storyboard.SetTarget(tilt, PeekHeadTransform);
        Storyboard.SetTargetProperty(tilt, "Rotation");
        sb.Children.Add(tilt);
        _transientStoryboard = sb;
        sb.Begin();
    }

    public void Pet()
    {
        if (!_isLoaded || !_isActive)
        {
            return;
        }

        _isPetted = true;
        _petToggleCount++;
        var glyph = (_petToggleCount % 2 == 1) ? "♪" : "♡";

        UpdatePetEyesVisibility(happy: true);
        _petRestoreTimer.Stop();
        _petRestoreTimer.Start();

        if (_mode == CatDecorationMode.Peek)
        {
            PlayGentleBounce(PeekHeadTransform, -3.2);
            PlayFloatingReaction(PeekReactionGlyph, PeekReactionTransform, glyph);
        }
        else if (_mode == CatDecorationMode.SettingsStretch)
        {
            PlayGentleBounce(SettingsCatTransform, -2.0);
            PlayFloatingReaction(SettingsReactionGlyph, SettingsReactionTransform, glyph);
        }
        else
        {
            CompositeTransform targetTransform = _mode switch
            {
                CatDecorationMode.PerformanceSilent => SilentBreathTransform,
                CatDecorationMode.PerformanceSmart => SmartTailTransform,
                CatDecorationMode.PerformanceExtreme => ExtremeDashTransform,
                _ => BatteryBreathTransform
            };

            if (_mode == CatDecorationMode.PerformanceSmart)
            {
                PlayTailWag(SmartTailTransform);
            }
            else
            {
                PlayGentleBounce(targetTransform, -2.4);
            }

            PlayFloatingReaction(BatteryReactionGlyph, BatteryReactionTransform, glyph);
        }
    }

    public void PlayToggleReveal(bool show)
    {
        if (_mode != CatDecorationMode.SettingsStretch)
        {
            Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            IsActive = show;
            return;
        }

        StopRevealStoryboard();

        if (show)
        {
            Visibility = Visibility.Visible;
            IsActive = true;
            if (!_isLoaded)
            {
                SettingsCatTransform.TranslateY = 0;
                SettingsCatGroup.Opacity = 1;
                return;
            }

            SettingsCatTransform.TranslateY = 12;
            SettingsCatGroup.Opacity = 0;

            var sb = new Storyboard();
            var slideUp = new DoubleAnimation
            {
                From = 12,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(slideUp, SettingsCatTransform);
            Storyboard.SetTargetProperty(slideUp, "TranslateY");
            sb.Children.Add(slideUp);

            var fadeIn = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(220))
            };
            Storyboard.SetTarget(fadeIn, SettingsCatGroup);
            Storyboard.SetTargetProperty(fadeIn, "Opacity");
            sb.Children.Add(fadeIn);

            _revealStoryboard = sb;
            sb.Begin();

            Pet();
        }
        else
        {
            IsActive = false;
            if (!_isLoaded || Visibility != Visibility.Visible)
            {
                Visibility = Visibility.Collapsed;
                return;
            }

            var sb = new Storyboard();
            var slideDown = new DoubleAnimation
            {
                From = 0,
                To = 10,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            Storyboard.SetTarget(slideDown, SettingsCatTransform);
            Storyboard.SetTargetProperty(slideDown, "TranslateY");
            sb.Children.Add(slideDown);

            var fadeOut = new DoubleAnimation
            {
                From = 1,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(170))
            };
            Storyboard.SetTarget(fadeOut, SettingsCatGroup);
            Storyboard.SetTargetProperty(fadeOut, "Opacity");
            sb.Children.Add(fadeOut);

            sb.Completed += (_, _) =>
            {
                if (!_isActive)
                {
                    Visibility = Visibility.Collapsed;
                    SettingsCatTransform.TranslateY = 0;
                    SettingsCatGroup.Opacity = 1;
                }
            };

            _revealStoryboard = sb;
            sb.Begin();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        ApplyModeAndTheme();
        SyncAnimationState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        StopAllAnimations();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyModeAndTheme();
    }

    private void OnCatTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        Pet();
    }

    private void OnPetRestoreTimerTick(DispatcherQueueTimer sender, object args)
    {
        _isPetted = false;
        UpdatePetEyesVisibility(happy: false);
    }

    private void UpdatePetEyesVisibility(bool happy)
    {
        if (_mode == CatDecorationMode.Peek)
        {
            PeekOpenEyes.Visibility = happy ? Visibility.Collapsed : Visibility.Visible;
            PeekHappyEyes.Visibility = happy ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (_mode == CatDecorationMode.PerformanceSmart)
        {
            SmartOpenEyes.Visibility = happy ? Visibility.Collapsed : Visibility.Visible;
            SmartHappyEyes.Visibility = happy ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (_mode == CatDecorationMode.SettingsStretch)
        {
            SettingsEyeDot.Visibility = happy ? Visibility.Collapsed : Visibility.Visible;
            SettingsHappyEye.Visibility = happy ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ApplyModeAndTheme()
    {
        PeekScene.Visibility = _mode == CatDecorationMode.Peek ? Visibility.Visible : Visibility.Collapsed;
        SettingsScene.Visibility = _mode == CatDecorationMode.SettingsStretch ? Visibility.Visible : Visibility.Collapsed;

        var isBatteryMode = _mode is CatDecorationMode.PerformanceSilent
            or CatDecorationMode.PerformanceSmart
            or CatDecorationMode.PerformanceExtreme
            or CatDecorationMode.PerformanceBattery;
        BatteryScene.Visibility = isBatteryMode ? Visibility.Visible : Visibility.Collapsed;

        SilentCatGroup.Visibility = _mode == CatDecorationMode.PerformanceSilent ? Visibility.Visible : Visibility.Collapsed;
        SmartCatGroup.Visibility = _mode == CatDecorationMode.PerformanceSmart ? Visibility.Visible : Visibility.Collapsed;
        ExtremeCatGroup.Visibility = _mode == CatDecorationMode.PerformanceExtreme ? Visibility.Visible : Visibility.Collapsed;
        BatterySaverCatGroup.Visibility = _mode == CatDecorationMode.PerformanceBattery ? Visibility.Visible : Visibility.Collapsed;

        var dark = ActualTheme == ElementTheme.Dark;
        var strokeColor = dark
            ? ColorHelper.FromArgb(196, 214, 228, 245)
            : ColorHelper.FromArgb(182, 46, 63, 86);
        var softFillColor = dark
            ? ColorHelper.FromArgb(26, 214, 228, 245)
            : ColorHelper.FromArgb(22, 62, 86, 118);
        var ledgeColor = dark
            ? ColorHelper.FromArgb(64, 214, 228, 245)
            : ColorHelper.FromArgb(62, 52, 72, 100);
        var cyanAccent = dark
            ? ColorHelper.FromArgb(190, 90, 214, 232)
            : ColorHelper.FromArgb(175, 24, 146, 178);
        var cyanEarFill = dark
            ? ColorHelper.FromArgb(68, 90, 214, 232)
            : ColorHelper.FromArgb(56, 32, 162, 194);
        var eyeSocketFill = dark
            ? ColorHelper.FromArgb(215, 235, 244, 255)
            : ColorHelper.FromArgb(225, 255, 255, 255);
        var pupilColor = dark
            ? ColorHelper.FromArgb(240, 20, 36, 56)
            : ColorHelper.FromArgb(235, 24, 40, 62);
        var sparkColor = ColorHelper.FromArgb(235, 255, 255, 255);

        var strokeBrush = new SolidColorBrush(strokeColor);
        var softFillBrush = new SolidColorBrush(softFillColor);
        var ledgeBrush = new SolidColorBrush(ledgeColor);
        var cyanAccentBrush = new SolidColorBrush(cyanAccent);
        var cyanEarFillBrush = new SolidColorBrush(cyanEarFill);

        // Peek scene palette
        PeekLedgeLine.Stroke = ledgeBrush;
        PeekHeadPath.Stroke = strokeBrush;
        PeekHeadPath.Fill = softFillBrush;
        PeekLeftEarInner.Fill = cyanEarFillBrush;
        PeekRightEarInner.Fill = cyanEarFillBrush;
        PeekLeftEyeSocket.Stroke = strokeBrush;
        PeekLeftEyeSocket.Fill = new SolidColorBrush(eyeSocketFill);
        PeekRightEyeSocket.Stroke = strokeBrush;
        PeekRightEyeSocket.Fill = new SolidColorBrush(eyeSocketFill);
        PeekLeftPupil.Fill = new SolidColorBrush(pupilColor);
        PeekRightPupil.Fill = new SolidColorBrush(pupilColor);
        PeekLeftSpark.Fill = new SolidColorBrush(sparkColor);
        PeekRightSpark.Fill = new SolidColorBrush(sparkColor);
        PeekHappyLeftEye.Stroke = strokeBrush;
        PeekHappyRightEye.Stroke = strokeBrush;
        PeekNose.Fill = cyanAccentBrush;
        PeekMouth.Stroke = strokeBrush;
        PeekWhiskers.Stroke = ledgeBrush;
        PeekLeftPaw.Stroke = strokeBrush;
        PeekLeftPaw.Fill = softFillBrush;
        PeekLeftPawToes.Stroke = strokeBrush;
        PeekRightPaw.Stroke = strokeBrush;
        PeekRightPaw.Fill = softFillBrush;
        PeekRightPawToes.Stroke = strokeBrush;
        PeekReactionGlyph.Foreground = cyanAccentBrush;

        // Battery modes palette (harmonized with mode accents)
        var silentAccent = ColorHelper.FromArgb(255, 92, 146, 220);
        var smartAccent = ColorHelper.FromArgb(255, 88, 166, 103);
        var extremeAccent = ColorHelper.FromArgb(255, 217, 146, 78);
        var batteryAccent = ColorHelper.FromArgb(255, 68, 178, 134);

        var silentAccentBrush = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)215 : (byte)195, silentAccent.R, silentAccent.G, silentAccent.B));
        var silentSoftFill = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)34 : (byte)26, silentAccent.R, silentAccent.G, silentAccent.B));
        SilentShadow.Fill = silentAccentBrush;
        SilentBodyPath.Stroke = strokeBrush;
        SilentBodyPath.Fill = silentSoftFill;
        SilentHeadPath.Stroke = strokeBrush;
        SilentHeadPath.Fill = softFillBrush;
        SilentEarAccent.Fill = silentAccentBrush;
        SilentClosedEyes.Stroke = strokeBrush;
        SilentSmile.Stroke = strokeBrush;
        SilentTailPath.Stroke = strokeBrush;
        SilentZ1.Foreground = silentAccentBrush;
        SilentZ2.Foreground = silentAccentBrush;

        var smartAccentBrush = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)210 : (byte)185, smartAccent.R, smartAccent.G, smartAccent.B));
        var smartSoftFill = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)32 : (byte)24, smartAccent.R, smartAccent.G, smartAccent.B));
        SmartShadow.Fill = smartAccentBrush;
        SmartTailPath.Stroke = strokeBrush;
        SmartBodyPath.Stroke = strokeBrush;
        SmartBodyPath.Fill = smartSoftFill;
        SmartPawsPath.Stroke = strokeBrush;
        SmartHeadPath.Stroke = strokeBrush;
        SmartHeadPath.Fill = softFillBrush;
        SmartEarAccent.Fill = smartAccentBrush;
        SmartLeftEye.Fill = strokeBrush;
        SmartRightEye.Fill = strokeBrush;
        SmartHappyLeft.Stroke = strokeBrush;
        SmartHappyRight.Stroke = strokeBrush;
        SmartMouth.Stroke = strokeBrush;

        var extremeAccentBrush = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)225 : (byte)205, extremeAccent.R, extremeAccent.G, extremeAccent.B));
        var extremeSoftFill = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)38 : (byte)26, extremeAccent.R, extremeAccent.G, extremeAccent.B));
        ExtremeSpeedLines.Stroke = extremeAccentBrush;
        ExtremeTailPath.Stroke = strokeBrush;
        ExtremeBodyPath.Stroke = strokeBrush;
        ExtremeBodyPath.Fill = extremeSoftFill;
        ExtremeHeadPath.Stroke = strokeBrush;
        ExtremeHeadPath.Fill = softFillBrush;
        ExtremeEarAccent.Fill = extremeAccentBrush;
        ExtremeEye.Fill = extremeAccentBrush;

        var batteryAccentBrush = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)210 : (byte)190, batteryAccent.R, batteryAccent.G, batteryAccent.B));
        var batterySoftFill = new SolidColorBrush(ColorHelper.FromArgb(dark ? (byte)34 : (byte)24, batteryAccent.R, batteryAccent.G, batteryAccent.B));
        BatteryHalo.Fill = batteryAccentBrush;
        BatteryBodyPath.Stroke = strokeBrush;
        BatteryBodyPath.Fill = batterySoftFill;
        BatteryEarsPath.Stroke = strokeBrush;
        BatteryEarAccent.Fill = batteryAccentBrush;
        BatteryEyesPath.Stroke = strokeBrush;
        BatteryMouthPath.Stroke = strokeBrush;
        BatteryTailPath.Stroke = strokeBrush;

        BatteryReactionGlyph.Foreground = _mode switch
        {
            CatDecorationMode.PerformanceSilent => silentAccentBrush,
            CatDecorationMode.PerformanceExtreme => extremeAccentBrush,
            CatDecorationMode.PerformanceBattery => batteryAccentBrush,
            _ => smartAccentBrush
        };

        // Settings stretch cat palette
        SettingsShelfLine.Stroke = ledgeBrush;
        SettingsTailPath.Stroke = strokeBrush;
        SettingsBodyPath.Stroke = strokeBrush;
        SettingsBodyPath.Fill = softFillBrush;
        SettingsHeadPath.Stroke = strokeBrush;
        SettingsHeadPath.Fill = softFillBrush;
        SettingsEarAccent.Fill = cyanEarFillBrush;
        SettingsEyeDot.Fill = strokeBrush;
        SettingsHappyEye.Stroke = strokeBrush;
        SettingsReactionGlyph.Foreground = cyanAccentBrush;
    }

    private void SyncAnimationState()
    {
        StopLoopStoryboards();
        _ambientTimer.Stop();

        if (!_isLoaded || !_isActive)
        {
            return;
        }

        switch (_mode)
        {
            case CatDecorationMode.Peek:
                _ambientTimer.Interval = TimeSpan.FromMilliseconds(3400);
                _ambientTimer.Start();
                break;

            case CatDecorationMode.PerformanceSilent:
                StartContinuousScaleY(SilentBreathTransform, 1.0, 1.045, TimeSpan.FromMilliseconds(2100));
                StartFloatingZLoop(SilentZ1, SilentZ1Transform, TimeSpan.Zero, TimeSpan.FromMilliseconds(2600));
                StartFloatingZLoop(SilentZ2, SilentZ2Transform, TimeSpan.FromMilliseconds(1200), TimeSpan.FromMilliseconds(2600));
                break;

            case CatDecorationMode.PerformanceSmart:
                StartContinuousRotation(SmartTailTransform, -5.5, 7.5, TimeSpan.FromMilliseconds(1800));
                _ambientTimer.Interval = TimeSpan.FromMilliseconds(3600);
                _ambientTimer.Start();
                break;

            case CatDecorationMode.PerformanceExtreme:
                StartContinuousTranslateY(ExtremeDashTransform, 0.0, -2.6, TimeSpan.FromMilliseconds(420));
                StartContinuousOpacity(ExtremeSpeedLines, 0.35, 0.92, TimeSpan.FromMilliseconds(420));
                break;

            case CatDecorationMode.PerformanceBattery:
                StartContinuousScaleY(BatteryBreathTransform, 1.0, 1.032, TimeSpan.FromMilliseconds(2500));
                StartContinuousOpacity(BatteryHalo, 0.10, 0.26, TimeSpan.FromMilliseconds(2500));
                break;

            case CatDecorationMode.SettingsStretch:
                StartContinuousRotation(SettingsTailTransform, -7.0, 9.0, TimeSpan.FromMilliseconds(2000));
                break;
        }
    }

    private void OnAmbientTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (!_isLoaded || !_isActive || _isPetted)
        {
            return;
        }

        _ambientTickCount++;
        if (_mode == CatDecorationMode.Peek)
        {
            if (_ambientTickCount % 3 == 0)
            {
                Nudge();
            }
            else
            {
                PlayBlink(PeekEyesBlinkTransform);
            }
        }
        else if (_mode == CatDecorationMode.PerformanceSmart)
        {
            PlayBlink(SmartBlinkTransform);
        }
    }

    private void PlayBlink(CompositeTransform eyesTransform)
    {
        StopTransientStoryboard();
        var sb = new Storyboard();
        var blink = new DoubleAnimationUsingKeyFrames();
        blink.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 1.0 });
        blink.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70)), Value = 0.08 });
        blink.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150)), Value = 1.0 });
        Storyboard.SetTarget(blink, eyesTransform);
        Storyboard.SetTargetProperty(blink, "ScaleY");
        sb.Children.Add(blink);
        _transientStoryboard = sb;
        sb.Begin();
    }

    private void PlayGentleBounce(CompositeTransform transform, double liftY)
    {
        StopTransientStoryboard();
        var sb = new Storyboard();
        var bounce = new DoubleAnimationUsingKeyFrames();
        bounce.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0 });
        bounce.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)), Value = liftY });
        bounce.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(280)), Value = 0 });
        Storyboard.SetTarget(bounce, transform);
        Storyboard.SetTargetProperty(bounce, "TranslateY");
        sb.Children.Add(bounce);
        _transientStoryboard = sb;
        sb.Begin();
    }

    private void PlayTailWag(CompositeTransform tailTransform)
    {
        StopTransientStoryboard();
        var sb = new Storyboard();
        var wag = new DoubleAnimationUsingKeyFrames();
        wag.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0 });
        wag.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)), Value = 14 });
        wag.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(195)), Value = -10 });
        wag.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(310)), Value = 0 });
        Storyboard.SetTarget(wag, tailTransform);
        Storyboard.SetTargetProperty(wag, "Rotation");
        sb.Children.Add(wag);
        _transientStoryboard = sb;
        sb.Begin();
    }

    private void PlayFloatingReaction(TextBlock glyphText, TranslateTransform transform, string glyph)
    {
        StopReactionStoryboard();
        glyphText.Text = glyph;
        glyphText.Opacity = 0;
        transform.Y = 4;

        var sb = new Storyboard();
        var rise = new DoubleAnimation
        {
            From = 4,
            To = -14,
            Duration = new Duration(TimeSpan.FromMilliseconds(1150)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(rise, transform);
        Storyboard.SetTargetProperty(rise, "Y");
        sb.Children.Add(rise);

        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0 });
        fade.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)), Value = 0.88 });
        fade.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(720)), Value = 0.65 });
        fade.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1150)), Value = 0 });
        Storyboard.SetTarget(fade, glyphText);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);

        _reactionStoryboard = sb;
        sb.Begin();
    }

    private void StartContinuousScaleY(CompositeTransform transform, double from, double to, TimeSpan halfPeriod)
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(halfPeriod),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(anim, transform);
        Storyboard.SetTargetProperty(anim, "ScaleY");
        sb.Children.Add(anim);
        _activeLoopStoryboards.Add(sb);
        sb.Begin();
    }

    private void StartContinuousRotation(CompositeTransform transform, double from, double to, TimeSpan halfPeriod)
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(halfPeriod),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(anim, transform);
        Storyboard.SetTargetProperty(anim, "Rotation");
        sb.Children.Add(anim);
        _activeLoopStoryboards.Add(sb);
        sb.Begin();
    }

    private void StartContinuousTranslateY(CompositeTransform transform, double from, double to, TimeSpan halfPeriod)
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(halfPeriod),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(anim, transform);
        Storyboard.SetTargetProperty(anim, "TranslateY");
        sb.Children.Add(anim);
        _activeLoopStoryboards.Add(sb);
        sb.Begin();
    }

    private void StartContinuousOpacity(UIElement element, double from, double to, TimeSpan halfPeriod)
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(halfPeriod),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(anim, element);
        Storyboard.SetTargetProperty(anim, "Opacity");
        sb.Children.Add(anim);
        _activeLoopStoryboards.Add(sb);
        sb.Begin();
    }

    private void StartFloatingZLoop(TextBlock element, TranslateTransform transform, TimeSpan beginTime, TimeSpan duration)
    {
        var sb = new Storyboard { BeginTime = beginTime, RepeatBehavior = RepeatBehavior.Forever };

        var driftY = new DoubleAnimation
        {
            From = 4,
            To = -11,
            Duration = new Duration(duration),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(driftY, transform);
        Storyboard.SetTargetProperty(driftY, "Y");
        sb.Children.Add(driftY);

        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0 });
        fade.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(500)), Value = 0.72 });
        fade.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1800)), Value = 0.55 });
        fade.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(duration), Value = 0 });
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);

        _activeLoopStoryboards.Add(sb);
        sb.Begin();
    }

    private void StopAllAnimations()
    {
        _ambientTimer.Stop();
        _petRestoreTimer.Stop();
        _isPetted = false;
        UpdatePetEyesVisibility(happy: false);
        StopLoopStoryboards();
        StopTransientStoryboard();
        StopReactionStoryboard();
        StopRevealStoryboard();
        ResetGaze();
    }

    private void StopLoopStoryboards()
    {
        for (var i = 0; i < _activeLoopStoryboards.Count; i++)
        {
            _activeLoopStoryboards[i].Stop();
        }

        _activeLoopStoryboards.Clear();
    }

    private void StopTransientStoryboard()
    {
        _transientStoryboard?.Stop();
        _transientStoryboard = null;
    }

    private void StopReactionStoryboard()
    {
        _reactionStoryboard?.Stop();
        _reactionStoryboard = null;
        PeekReactionGlyph.Opacity = 0;
        BatteryReactionGlyph.Opacity = 0;
        SettingsReactionGlyph.Opacity = 0;
    }

    private void StopRevealStoryboard()
    {
        _revealStoryboard?.Stop();
        _revealStoryboard = null;
    }
}
