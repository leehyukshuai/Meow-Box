using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed class WorkerOsdService : IDisposable
{
    private const uint WmQuit = 0x0012;
    private const int GracefulExitJoinMs = 250;
    private const int ForceQuitJoinMs = 550;

    private readonly Thread _thread;
    private readonly OsdForm _form;
    private readonly Action<string> _reportError;
    private uint _nativeThreadId;
    private volatile bool _systemDarkTheme = IsSystemDarkTheme();
    private int _disposed;

    public WorkerOsdService(Action<string> reportError)
    {
        _reportError = reportError;
        // Keep the form and its animation timers off the tray's menu message loop.
        var ready = new TaskCompletionSource<OsdForm>(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() =>
        {
            try
            {
                _nativeThreadId = GetCurrentThreadId();
                using var form = new OsdForm();
                _ = form.Handle;
                ready.SetResult(form);
                Application.Run();
            }
            catch (Exception exception)
            {
                if (!ready.TrySetException(exception))
                {
                    reportError(exception.Message);
                }
            }
        }) { IsBackground = true, Name = "MeowBox OSD" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _form = ready.Task.GetAwaiter().GetResult();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void Show(string title, IconConfiguration icon, OsdPreferences preferences, string themePreference)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var darkTheme = ResolveDarkTheme(themePreference);
        _form.BeginInvoke(() =>
        {
            try
            {
                _form.ShowOsd(title, icon, preferences, darkTheme);
            }
            catch (Exception exception)
            {
                _reportError(exception.Message);
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        if (!_thread.IsAlive)
        {
            return;
        }

        try
        {
            if (!_form.IsDisposed && _form.IsHandleCreated)
            {
                _form.BeginInvoke(() =>
                {
                    try
                    {
                        _form.Close();
                    }
                    catch
                    {
                    }

                    Application.ExitThread();
                });
            }
        }
        catch
        {
        }

        if (_thread.Join(GracefulExitJoinMs))
        {
            return;
        }

        var nativeThreadId = _nativeThreadId;
        if (nativeThreadId != 0)
        {
            _ = PostThreadMessage(nativeThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        if (!_thread.Join(ForceQuitJoinMs))
        {
            _reportError("OSD thread did not stop before the shutdown deadline.");
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    public bool ResolveDarkTheme(string? themePreference)
    {
        return themePreference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => _systemDarkTheme
        };
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            _systemDarkTheme = IsSystemDarkTheme();
        }
    }

    private static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int intValue && intValue == 0;
        }
        catch
        {
            return true;
        }
    }
}

internal sealed class OsdForm : Form
{
    private const float SizeBaselineFactor = 0.7f;
    private const int BaseIconOnlySizePx = 220;
    private const int BaseTextOnlyWidthPx = 360;
    private const int BaseTextOnlyHeightPx = 96;
    private const int BaseBothWidthPx = 320;
    private const int BaseBothHeightPx = 194;
    private const int BaseIconSizePx = 92;
    private const int BaseTitleFontPx = 26;
    private const int BaseHorizontalPaddingPx = 20;
    private const int BaseTopPaddingPx = 18;
    private const int BaseBottomPaddingPx = 18;
    private const int BaseItemSpacingPx = 8;
    private const int BaseBottomMarginPx = 54;
    private const int FallbackCornerRadiusPx = 24;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtTransientWindow = 3;
    internal const int BpbfTopDownDib = 2;
    private const int WcaAccentPolicy = 19;
    private const int AccentEnableAcrylicBlurBehind = 4;

    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTopmost = 0x00000008;
    private const int WsExNoActivate = 0x08000000;
    private const int SwShowNoActivate = 4;
    private const uint SwpNoActivate = 0x0010;
    private const int SwHide = 0;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const int ShowAnimationDurationMs = 110;
    private const int HideAnimationDurationMs = 140;
    private static readonly IntPtr HwndTopMost = new(-1);

    private readonly Dictionary<(string AssetKey, bool Dark), Bitmap> _iconCache = new();
    private readonly Stopwatch _animationStopwatch = new();
    private readonly System.Windows.Forms.Timer _displayTimer;
    private readonly System.Windows.Forms.Timer _animationTimer;

    private bool _darkTheme = true;
    private bool? _appliedMaterialDark;
    private bool _acrylicEnabled;
    private AnimationPhase _animationPhase = AnimationPhase.Hidden;
    private int _animationDurationMs;
    private int _animationStartTop;
    private int _animationTargetTop;
    private double _animationStartOpacity;
    private double _animationTargetOpacity;
    private int _steadyLeft;
    private int _steadyTop;
    private int _showOffsetPx = 10;
    private int _hideOffsetPx = 8;
    private int _bottomMarginPx = BaseBottomMarginPx;
    private int _scaledHorizontalPaddingPx = BaseHorizontalPaddingPx;
    private int _scaledTopPaddingPx = BaseTopPaddingPx;
    private int _scaledBottomPaddingPx = BaseBottomPaddingPx;
    private int _scaledItemSpacingPx = BaseItemSpacingPx;
    private int _scaledStandardIconSizePx = BaseIconSizePx;
    private int _scaledIconOnlyIconSizePx = 132;
    private string _requestedDisplayMode = OsdDisplayMode.IconAndText;
    private string _titleText = string.Empty;
    private Color _contentColor = Color.White;
    private Bitmap? _currentIconBitmap;
    private Rectangle _iconBounds = Rectangle.Empty;
    private Rectangle _titleBounds = Rectangle.Empty;
    private Font _titleFont;
    private float _titleFontSizePx = BaseTitleFontPx;

    public OsdForm()
    {
        SuspendLayout();

        _titleFont = CreateTitleFont(BaseTitleFontPx);

        _displayTimer = new System.Windows.Forms.Timer();
        _displayTimer.Tick += (_, _) =>
        {
            _displayTimer.Stop();
            BeginHideAnimation();
        };

        _animationTimer = new System.Windows.Forms.Timer
        {
            Interval = 15
        };
        _animationTimer.Tick += (_, _) => AdvanceAnimation();

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);

        ClientSize = new Size(BaseBothWidthPx, BaseBothHeightPx);
        ResumeLayout(false);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExNoActivate | WsExTopmost | WsExToolWindow | WsExTransparent;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BufferedPaintInit();
        ApplyWindowMaterial(force: true);
        ApplyFallbackRoundedRegionIfNeeded();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        BufferedPaintUnInit();
        base.OnHandleDestroyed(e);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyFallbackRoundedRegionIfNeeded();
        LayoutContent();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _displayTimer.Stop();
            _animationTimer.Stop();
            _displayTimer.Dispose();
            _animationTimer.Dispose();
            foreach (var bitmap in _iconCache.Values)
            {
                bitmap.Dispose();
            }

            _iconCache.Clear();
            _currentIconBitmap = null;
            _titleFont.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // OnPaint owns both the glass buffer and the solid fallback.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // Paint directly into the DIB so WinForms never copies an RGB-only buffer over glass.
        if (_acrylicEnabled)
        {
            var dc = e.Graphics.GetHdc();
            try
            {
                if (TryPaintGlass(dc))
                {
                    return;
                }
            }
            finally
            {
                e.Graphics.ReleaseHdc(dc);
            }
        }

        e.Graphics.Clear(Color.FromArgb(255, ResolveAcrylicTint(_darkTheme)));
        DrawContent(e.Graphics);
    }

    internal bool TryPaintGlass(IntPtr dc)
    {
        var bounds = ClientRectangle;
        var buffer = BeginBufferedPaint(dc, ref bounds, BpbfTopDownDib, IntPtr.Zero, out _);
        if (buffer == IntPtr.Zero)
        {
            return false;
        }

        var painted = false;
        int result;
        try
        {
            if (GetBufferedPaintBits(buffer, out var pixels, out var stride) != 0)
            {
                return false;
            }

            using var bitmap = new Bitmap(bounds.Width, bounds.Height, stride * 4, PixelFormat.Format32bppPArgb, pixels);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.FromArgb(0, 0, 0, 0));
            DrawContent(graphics);
            painted = true;
        }
        finally
        {
            result = EndBufferedPaint(buffer, painted);
        }

        return result == 0;
    }

    private void DrawContent(Graphics graphics)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.CompositingQuality = CompositingQuality.HighQuality;

        var diameter = Math.Min(CornerDiameter, Math.Min(ClientSize.Width, ClientSize.Height) - 1);
        if (diameter > 0)
        {
            var right = ClientSize.Width - diameter - 0.5f;
            var bottom = ClientSize.Height - diameter - 0.5f;
            using var outline = new GraphicsPath();
            outline.AddArc(0.5f, 0.5f, diameter, diameter, 180, 90);
            outline.AddArc(right, 0.5f, diameter, diameter, 270, 90);
            outline.AddArc(right, bottom, diameter, diameter, 0, 90);
            outline.AddArc(0.5f, bottom, diameter, diameter, 90, 90);
            outline.CloseFigure();
            using var pen = new Pen(ResolveBorderColor(_darkTheme));
            graphics.DrawPath(pen, outline);
        }

        if (ShouldShowIcon() && _currentIconBitmap is not null && !_iconBounds.IsEmpty)
        {
            graphics.DrawImage(_currentIconBitmap, _iconBounds);
        }

        if (ShouldShowText() && !_titleBounds.IsEmpty && !string.IsNullOrWhiteSpace(_titleText))
        {
            DrawTitle(graphics);
        }
    }

    public void ShowOsd(string title, IconConfiguration icon, OsdPreferences preferences, bool darkTheme)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        var wasActive = _animationPhase != AnimationPhase.Hidden;

        _darkTheme = darkTheme;
        _requestedDisplayMode = preferences.DisplayMode;
        _titleText = title ?? string.Empty;
        _contentColor = GetContentColor(darkTheme);
        _currentIconBitmap = GetOrLoadTintedIcon(icon, darkTheme);

        var targetWindow = ResolveTargetWindowHandle();
        var targetScreen = ResolveTargetScreen(targetWindow);
        ApplyScaledLayout(ResolveScaleFactor(targetWindow), preferences);
        UpdateSteadyPosition(targetScreen.WorkingArea);
        ApplyWindowMaterial(force: false);

        var durationMs = OsdPreferences.NormalizeDuration(preferences.DurationMs);
        _displayTimer.Stop();
        _animationTimer.Stop();
        _displayTimer.Interval = durationMs;

        if (wasActive)
        {
            // Coalesce rapid presses in-place: zero opacity-to-0 snap, zero flicker.
            _animationPhase = AnimationPhase.Visible;
            PresentTopmostWindow(_steadyTop, 1d);
            Invalidate();
            Update();
            _displayTimer.Start();
            return;
        }

        var startTop = _steadyTop + _showOffsetPx;
        PresentTopmostWindow(startTop, 0.01d);
        Invalidate();
        Update();
        StartAnimation(AnimationPhase.Showing, startTop, _steadyTop, 0.01d, 1d, ShowAnimationDurationMs);
    }

    private void PresentTopmostWindow(int top, double opacity)
    {
        if (!IsHandleCreated)
        {
            return;
        }

        var clampedOpacity = Math.Clamp(opacity, 0d, 1d);
        // Changing Form.Opacity toggles WS_EX_LAYERED and interrupts the system backdrop.
        if (!_acrylicEnabled && Math.Abs(Opacity - clampedOpacity) > 0.002d)
        {
            Opacity = clampedOpacity;
        }

        Location = new Point(_steadyLeft, top);
        if (_animationPhase == AnimationPhase.Hidden)
        {
            ShowWindow(Handle, SwShowNoActivate);
        }

        SetWindowPos(Handle, HwndTopMost, 0, 0, 0, 0,
            SwpNoActivate | SwpNoOwnerZOrder | SwpNoMove | SwpNoSize);
    }

    private void ApplyScaledLayout(float dpiScaleFactor, OsdPreferences preferences)
    {
        var sizeFactor = OsdPreferences.NormalizeSize(preferences.SizePercent) / 100f;
        var baselineScale = dpiScaleFactor * (RuntimeDefaults.DefaultOsdScalePercent / 100f) * SizeBaselineFactor;
        var scale = baselineScale * sizeFactor;

        _showOffsetPx = Math.Max(4, ScaleValue(10, scale));
        _hideOffsetPx = Math.Max(3, ScaleValue(8, scale));
        _bottomMarginPx = ScaleValue(BaseBottomMarginPx, scale);
        _scaledHorizontalPaddingPx = ScaleValue(BaseHorizontalPaddingPx, scale);
        _scaledTopPaddingPx = ScaleValue(BaseTopPaddingPx, scale);
        _scaledBottomPaddingPx = ScaleValue(BaseBottomPaddingPx, scale);
        _scaledItemSpacingPx = ScaleValue(BaseItemSpacingPx, scale);
        _scaledStandardIconSizePx = ScaleValue(BaseIconSizePx, scale);
        _scaledIconOnlyIconSizePx = Math.Min(
            ScaleValue(132, scale),
            Math.Max(ScaleValue(84, scale), ScaleValue(BaseIconOnlySizePx, scale) - ScaleValue(36, scale)));

        var fontPixelSize = Math.Max(12, ScaleValue(Math.Max(19, ScaleValue(BaseTitleFontPx, baselineScale)), sizeFactor));
        if (Math.Abs(_titleFontSizePx - fontPixelSize) > 0.1f)
        {
            _titleFont.Dispose();
            _titleFont = CreateTitleFont(fontPixelSize);
            _titleFontSizePx = fontPixelSize;
        }

        var displayMode = ResolveEffectiveDisplayMode();
        var measuredTitleWidth = displayMode == OsdDisplayMode.IconOnly
            ? 0
            : Math.Min(
                ScaleValue(520, scale),
                Math.Max(
                    ScaleValue(160, scale),
                    TextRenderer.MeasureText(_titleText, _titleFont).Width + ScaleValue(16, scale)));

        var size = displayMode switch
        {
            OsdDisplayMode.IconOnly => new Size(
                ScaleValue(BaseIconOnlySizePx, scale),
                ScaleValue(BaseIconOnlySizePx, scale)),
            OsdDisplayMode.TextOnly => new Size(
                Math.Max(ScaleValue(BaseTextOnlyWidthPx, scale), measuredTitleWidth + (_scaledHorizontalPaddingPx * 2)),
                ScaleValue(BaseTextOnlyHeightPx, scale)),
            _ => new Size(
                Math.Max(ScaleValue(BaseBothWidthPx, scale), measuredTitleWidth + (_scaledHorizontalPaddingPx * 2)),
                ScaleValue(BaseBothHeightPx, scale))
        };

        if (ClientSize != size)
        {
            ClientSize = size;
        }

        LayoutContent();
    }

    private void LayoutContent()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        var showIcon = ShouldShowIcon();
        var showText = ShouldShowText();
        _iconBounds = Rectangle.Empty;
        _titleBounds = Rectangle.Empty;

        if (showIcon && showText)
        {
            var iconSize = _scaledStandardIconSizePx;
            var iconLeft = (ClientSize.Width - iconSize) / 2;
            var iconTop = _scaledTopPaddingPx;
            _iconBounds = new Rectangle(iconLeft, iconTop, iconSize, iconSize);

            var titleWidth = Math.Max(120, ClientSize.Width - (_scaledHorizontalPaddingPx * 2));
            var titleHeight = Math.Max(28, ClientSize.Height - _iconBounds.Bottom - _scaledItemSpacingPx - _scaledBottomPaddingPx);
            var titleLeft = (ClientSize.Width - titleWidth) / 2;
            var titleTop = _iconBounds.Bottom + _scaledItemSpacingPx;
            _titleBounds = new Rectangle(titleLeft, titleTop, titleWidth, titleHeight);
            return;
        }

        if (showIcon)
        {
            var iconSize = _scaledIconOnlyIconSizePx;
            var iconLeft = (ClientSize.Width - iconSize) / 2;
            var iconTop = (ClientSize.Height - iconSize) / 2;
            _iconBounds = new Rectangle(iconLeft, iconTop, iconSize, iconSize);
        }

        if (showText)
        {
            var titleWidth = Math.Max(160, ClientSize.Width - (_scaledHorizontalPaddingPx * 2));
            var titleHeight = Math.Max(32, ClientSize.Height - _scaledTopPaddingPx - _scaledBottomPaddingPx);
            var titleLeft = (ClientSize.Width - titleWidth) / 2;
            var titleTop = (ClientSize.Height - titleHeight) / 2;
            _titleBounds = new Rectangle(titleLeft, titleTop, titleWidth, titleHeight);
        }
    }

    private void UpdateSteadyPosition(Rectangle workingArea)
    {
        _steadyLeft = workingArea.Left + (workingArea.Width - Width) / 2;
        _steadyTop = workingArea.Bottom - Height - _bottomMarginPx;
    }

    private void ApplyWindowMaterial(bool force)
    {
        if (!IsHandleCreated)
        {
            return;
        }

        if (!force && _acrylicEnabled && _appliedMaterialDark == _darkTheme)
        {
            return;
        }

        // A faded fallback leaves a transparent layered HWND, incompatible with DWM glass.
        Opacity = 1d;
        AllowTransparency = false;
        _appliedMaterialDark = _darkTheme;
        _acrylicEnabled = false;

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            try
            {
                var dark = _darkTheme ? 1 : 0;
                _ = DwmSetWindowAttribute(Handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

                var corner = DwmwcpRound;
                _ = DwmSetWindowAttribute(Handle, DwmwaWindowCornerPreference, ref corner, sizeof(int));

                var borderColor = -2; // DWMWA_COLOR_NONE
                _ = DwmSetWindowAttribute(Handle, DwmwaBorderColor, ref borderColor, sizeof(int));

                var margins = new Margins(-1, -1, -1, -1);
                _ = DwmExtendFrameIntoClientArea(Handle, ref margins);
            }
            catch
            {
            }
        }

        // A no-activate popup can get a solid inactive material even when DWM accepts TransientWindow.
        _acrylicEnabled = TryEnableAcrylicBlurBehind();
        if (!_acrylicEnabled && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
        {
            var backdrop = DwmsbtTransientWindow;
            _acrylicEnabled = DwmSetWindowAttribute(Handle, DwmwaSystemBackdropType, ref backdrop, sizeof(int)) == 0;
        }
    }

    private bool TryEnableAcrylicBlurBehind()
    {
        try
        {
            var tintColor = ResolveAcrylicTint(_darkTheme);

            var accent = new AccentPolicy
            {
                AccentState = AccentEnableAcrylicBlurBehind,
                AccentFlags = 0,
                GradientColor = ToAbgr(tintColor)
            };

            var size = Marshal.SizeOf<AccentPolicy>();
            var accentPtr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, accentPtr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WcaAccentPolicy,
                    Data = accentPtr,
                    SizeOfData = size
                };
                return SetWindowCompositionAttribute(Handle, ref data) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(accentPtr);
            }
        }
        catch
        {
            return false;
        }
    }

    private int CornerDiameter => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        ? LogicalToDeviceUnits(16)
        : ScaleValue(FallbackCornerRadiusPx * 2, Math.Max(Width / (float)BaseBothWidthPx, Height / (float)BaseBothHeightPx));

    private void ApplyFallbackRoundedRegionIfNeeded()
    {
        // On Windows 11 (>= 22000), native DWMWA_WINDOW_CORNER_PREFERENCE provides hardware anti-aliased
        // rounded corners + drop shadow without 1-bit GDI region stair-stepping.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || Width <= 0 || Height <= 0)
        {
            return;
        }

        var cornerDiameter = CornerDiameter;
        var regionHandle = CreateRoundRectRgn(0, 0, Width + 1, Height + 1, cornerDiameter, cornerDiameter);
        Region?.Dispose();
        Region = Region.FromHrgn(regionHandle);
        DeleteObject(regionHandle);
    }

    private void StartAnimation(AnimationPhase phase, int startTop, int targetTop, double startOpacity, double targetOpacity, int durationMs)
    {
        _animationPhase = phase;
        _animationDurationMs = Math.Max(1, durationMs);
        _animationStartTop = startTop;
        _animationTargetTop = targetTop;
        _animationStartOpacity = startOpacity;
        _animationTargetOpacity = targetOpacity;
        _animationStopwatch.Restart();
        _animationTimer.Start();
    }

    private void BeginHideAnimation()
    {
        if (_animationPhase is AnimationPhase.Hidden or AnimationPhase.Hiding)
        {
            return;
        }

        StartAnimation(AnimationPhase.Hiding, Top, _steadyTop + _hideOffsetPx, Opacity, 0d, HideAnimationDurationMs);
    }

    private void AdvanceAnimation()
    {
        if (_animationPhase == AnimationPhase.Hidden)
        {
            _animationTimer.Stop();
            return;
        }

        var progress = Math.Clamp(_animationStopwatch.Elapsed.TotalMilliseconds / _animationDurationMs, 0d, 1d);
        var eased = _animationPhase == AnimationPhase.Showing ? EaseOutCubic(progress) : EaseInCubic(progress);

        var nextTop = (int)Math.Round(_animationStartTop + ((_animationTargetTop - _animationStartTop) * eased));
        var nextOpacity = _animationStartOpacity + ((_animationTargetOpacity - _animationStartOpacity) * eased);

        Top = nextTop;
        if (!_acrylicEnabled)
        {
            Opacity = Math.Clamp(nextOpacity, 0d, 1d);
        }

        if (progress < 1d)
        {
            return;
        }

        switch (_animationPhase)
        {
            case AnimationPhase.Showing:
                _animationPhase = AnimationPhase.Visible;
                _animationTimer.Stop();
                PresentTopmostWindow(_steadyTop, 1d);
                _displayTimer.Start();
                break;
            case AnimationPhase.Hiding:
                _animationPhase = AnimationPhase.Hidden;
                _animationTimer.Stop();
                ShowWindow(Handle, SwHide);
                break;
            default:
                _animationTimer.Stop();
                break;
        }
    }

    private void DrawTitle(Graphics graphics)
    {
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisWord
        };
        format.FormatFlags = StringFormatFlags.LineLimit;

        if (_darkTheme)
        {
            using var shadowBrush = new SolidBrush(Color.FromArgb(60, 0, 0, 0));
            var shadowBounds = new Rectangle(_titleBounds.X, _titleBounds.Y + 1, _titleBounds.Width, _titleBounds.Height);
            graphics.DrawString(_titleText, _titleFont, shadowBrush, shadowBounds, format);
        }

        using var brush = new SolidBrush(_contentColor);
        graphics.DrawString(_titleText, _titleFont, brush, _titleBounds, format);
    }

    private Bitmap? GetOrLoadTintedIcon(IconConfiguration icon, bool darkTheme)
    {
        var assetKey = Path.GetFileNameWithoutExtension(icon.Path);
        if (string.IsNullOrWhiteSpace(assetKey))
        {
            return null;
        }

        var cacheKey = (assetKey.ToLowerInvariant(), darkTheme);
        if (_iconCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var path = ResolvePngPath(BuiltInAssetResolver.ResolveOsdAssetPath(assetKey));
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var tinted = LoadAndTintBitmapLockBits(path, GetContentColor(darkTheme));
        _iconCache[cacheKey] = tinted;
        return tinted;
    }

    private static Bitmap LoadAndTintBitmapLockBits(string path, Color tintColor)
    {
        using var stream = File.OpenRead(path);
        using var loaded = Image.FromStream(stream);
        var width = loaded.Width;
        var height = loaded.Height;

        using var source = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(source))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(loaded, 0, 0, width, height);
        }

        var result = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, width, height);
        var srcData = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dstData = result.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var byteCount = Math.Abs(srcData.Stride) * height;
            var pixels = new byte[byteCount];
            Marshal.Copy(srcData.Scan0, pixels, 0, byteCount);

            var r = tintColor.R;
            var g = tintColor.G;
            var b = tintColor.B;
            var stride = Math.Abs(srcData.Stride);

            for (var y = 0; y < height; y++)
            {
                var rowOffset = y * stride;
                for (var x = 0; x < width; x++)
                {
                    var idx = rowOffset + (x * 4);
                    var a = pixels[idx + 3];
                    if (a == 0)
                    {
                        pixels[idx] = 0;
                        pixels[idx + 1] = 0;
                        pixels[idx + 2] = 0;
                    }
                    else
                    {
                        pixels[idx] = b;
                        pixels[idx + 1] = g;
                        pixels[idx + 2] = r;
                    }
                }
            }

            Marshal.Copy(pixels, 0, dstData.Scan0, byteCount);
        }
        finally
        {
            source.UnlockBits(srcData);
            result.UnlockBits(dstData);
        }

        return result;
    }

    private static string? ResolvePngPath(string? path)
    {
        return !string.IsNullOrWhiteSpace(path) &&
               string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase)
            ? path
            : null;
    }

    private static Font CreateTitleFont(float pixelSize)
    {
        try
        {
            return new Font("Segoe UI Variable Text", pixelSize, FontStyle.Regular, GraphicsUnit.Pixel);
        }
        catch
        {
            return new Font("Segoe UI", pixelSize, FontStyle.Regular, GraphicsUnit.Pixel);
        }
    }

    internal static Color ResolveAcrylicTint(bool darkTheme)
    {
        // Keep base tints neutral and mid-40% alpha so Win11 Acrylic stays genuinely frosted and airy
        // instead of stacking into a near-opaque slab, while preserving crisp foreground contrast.
        return darkTheme
            ? Color.FromArgb(118, 34, 39, 48)
            : Color.FromArgb(112, 245, 247, 250);
    }

    internal static Color ResolveBorderColor(bool darkTheme)
    {
        return darkTheme
            ? Color.FromArgb(44, 255, 255, 255)
            : Color.FromArgb(34, 15, 23, 42);
    }

    internal static Color GetContentColor(bool darkTheme)
    {
        return darkTheme
            ? Color.FromArgb(247, 249, 252)
            : Color.FromArgb(21, 25, 34);
    }

    private string ResolveEffectiveDisplayMode()
    {
        var hasIcon = _currentIconBitmap is not null;
        var hasText = !string.IsNullOrWhiteSpace(_titleText);

        return _requestedDisplayMode switch
        {
            OsdDisplayMode.IconOnly when hasIcon => OsdDisplayMode.IconOnly,
            OsdDisplayMode.TextOnly when hasText => OsdDisplayMode.TextOnly,
            OsdDisplayMode.IconAndText when hasIcon && hasText => OsdDisplayMode.IconAndText,
            _ when hasIcon && hasText => OsdDisplayMode.IconAndText,
            _ when hasIcon => OsdDisplayMode.IconOnly,
            _ => OsdDisplayMode.TextOnly
        };
    }

    private bool ShouldShowIcon()
    {
        if (_currentIconBitmap is null)
        {
            return false;
        }

        var displayMode = ResolveEffectiveDisplayMode();
        return displayMode is OsdDisplayMode.IconOnly or OsdDisplayMode.IconAndText;
    }

    private bool ShouldShowText()
    {
        if (string.IsNullOrWhiteSpace(_titleText))
        {
            return false;
        }

        var displayMode = ResolveEffectiveDisplayMode();
        return displayMode is OsdDisplayMode.TextOnly or OsdDisplayMode.IconAndText;
    }

    private float ResolveScaleFactor(IntPtr targetWindow)
    {
        try
        {
            if (targetWindow != IntPtr.Zero)
            {
                return Math.Max(1f, GetDpiForWindow(targetWindow) / 96f);
            }
        }
        catch
        {
        }

        return DeviceDpi / 96f;
    }

    private static Screen ResolveTargetScreen(IntPtr targetWindow)
    {
        try
        {
            if (targetWindow != IntPtr.Zero)
            {
                return Screen.FromHandle(targetWindow);
            }
        }
        catch
        {
        }

        return Screen.FromPoint(Cursor.Position);
    }

    private IntPtr ResolveTargetWindowHandle()
    {
        try
        {
            var foregroundWindow = GetForegroundWindow();
            return foregroundWindow != Handle ? foregroundWindow : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static int ScaleValue(int value, float scaleFactor) =>
        (int)Math.Round(value * scaleFactor);

    private static int ToAbgr(Color color) =>
        (color.A << 24) | (color.B << 16) | (color.G << 8) | color.R;

    private static double EaseOutCubic(double value)
    {
        var inverse = 1d - value;
        return 1d - (inverse * inverse * inverse);
    }

    private static double EaseInCubic(double value)
    {
        return value * value * value;
    }

    private enum AnimationPhase
    {
        Hidden,
        Showing,
        Visible,
        Hiding
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Margins(int Left, int Right, int Top, int Bottom);

    [DllImport("uxtheme.dll")]
    private static extern int BufferedPaintInit();

    [DllImport("uxtheme.dll")]
    private static extern int BufferedPaintUnInit();

    [DllImport("uxtheme.dll")]
    internal static extern IntPtr BeginBufferedPaint(IntPtr dc, ref Rectangle bounds, int format, IntPtr parameters, out IntPtr bufferDc);

    [DllImport("uxtheme.dll")]
    internal static extern int GetBufferedPaintBits(IntPtr buffer, out IntPtr pixels, out int pixelsPerRow);

    [DllImport("uxtheme.dll")]
    internal static extern int EndBufferedPaint(IntPtr buffer, bool update);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
}
