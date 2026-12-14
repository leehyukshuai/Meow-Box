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
    private readonly OsdForm _form = new();
    private volatile bool _systemDarkTheme = IsSystemDarkTheme();
    private int _disposed;

    public WorkerOsdService()
    {
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void Show(string title, IconConfiguration icon, OsdPreferences preferences, string themePreference)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _form.ShowOsd(title, icon, preferences, ResolveDarkTheme(themePreference));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _form.Dispose();
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            _systemDarkTheme = IsSystemDarkTheme();
        }
    }

    private bool ResolveDarkTheme(string? themePreference)
    {
        return themePreference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => _systemDarkTheme
        };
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
    private const int BaseCornerRadiusPx = 22;

    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTopmost = 0x00000008;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;
    private const uint UlwAlpha = 0x00000002;

    private const int ShowAnimationDurationMs = 110;
    private const int HideAnimationDurationMs = 140;
    private static readonly IntPtr HwndTopMost = new(-1);

    private readonly Dictionary<(string AssetKey, bool Dark), Bitmap> _iconCache = new();
    private readonly Stopwatch _animationStopwatch = new();
    private readonly System.Windows.Forms.Timer _displayTimer;
    private readonly System.Windows.Forms.Timer _animationTimer;

    private bool _darkTheme = true;
    private AnimationPhase _animationPhase = AnimationPhase.Hidden;
    private int _animationDurationMs;
    private int _animationStartTop;
    private int _animationTargetTop;
    private double _animationStartOpacity;
    private double _animationTargetOpacity;
    private double _currentOpacity;
    private int _currentTop;
    private int _steadyLeft;
    private int _steadyTop;
    private int _showOffsetPx = 10;
    private int _hideOffsetPx = 8;
    private int _bottomMarginPx = BaseBottomMarginPx;
    private int _cornerRadiusPx = BaseCornerRadiusPx;
    private int _backgroundOpacityPercent = RuntimeDefaults.DefaultOsdBackgroundOpacityPercent;
    private int _scaledHorizontalPaddingPx = BaseHorizontalPaddingPx;
    private int _scaledTopPaddingPx = BaseTopPaddingPx;
    private int _scaledBottomPaddingPx = BaseBottomPaddingPx;
    private int _scaledItemSpacingPx = BaseItemSpacingPx;
    private int _scaledStandardIconSizePx = BaseIconSizePx;
    private int _scaledIconOnlyIconSizePx = 132;
    private int _surfaceWidth = BaseBothWidthPx;
    private int _surfaceHeight = BaseBothHeightPx;
    private string _requestedDisplayMode = OsdDisplayMode.IconAndText;
    private string _titleText = string.Empty;
    private Color _contentColor = Color.White;
    private Bitmap? _currentIconBitmap;
    private Rectangle _iconBounds = Rectangle.Empty;
    private Rectangle _titleBounds = Rectangle.Empty;
    private Font _titleFont;
    private float _titleFontSizePx = BaseTitleFontPx;
    private Bitmap? _surfaceBitmap;
    private IntPtr _layeredHBitmap;
    private bool _windowShown;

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
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(BaseBothWidthPx, BaseBothHeightPx);
        ResumeLayout(false);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExLayered | WsExNoActivate | WsExTopmost | WsExToolWindow | WsExTransparent;
            return parameters;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _displayTimer.Stop();
            _animationTimer.Stop();
            _displayTimer.Dispose();
            _animationTimer.Dispose();
            ReleaseLayeredBitmap();
            _surfaceBitmap?.Dispose();
            _surfaceBitmap = null;
            foreach (var bitmap in _iconCache.Values)
            {
                bitmap.Dispose();
            }

            _iconCache.Clear();
            _currentIconBitmap = null;
            _titleFont.Dispose();
        }
        else
        {
            ReleaseLayeredBitmap();
        }

        base.Dispose(disposing);
    }

    public void ShowOsd(string title, IconConfiguration icon, OsdPreferences preferences, bool darkTheme)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        var wasActive = _windowShown && _animationPhase != AnimationPhase.Hidden;

        _darkTheme = darkTheme;
        _backgroundOpacityPercent = OsdPreferences.NormalizeOpacity(preferences.BackgroundOpacityPercent);
        _requestedDisplayMode = preferences.DisplayMode;
        _titleText = title ?? string.Empty;
        _contentColor = GetContentColor(darkTheme);
        _currentIconBitmap = GetOrLoadTintedIcon(icon, darkTheme);

        EnsureHandleReady();

        var targetWindow = ResolveTargetWindowHandle();
        var targetScreen = ResolveTargetScreen(targetWindow);
        ApplyScaledLayout(ResolveScaleFactor(targetWindow), preferences);
        UpdateSteadyPosition(targetScreen.WorkingArea);
        RenderSurfaceToLayeredBitmap();

        var durationMs = OsdPreferences.NormalizeDuration(preferences.DurationMs);
        _displayTimer.Stop();
        _animationTimer.Stop();
        _displayTimer.Interval = durationMs;

        if (wasActive)
        {
            // Coalesce rapid presses in-place: zero opacity-to-0 snap, zero flicker.
            _animationPhase = AnimationPhase.Visible;
            _currentTop = _steadyTop;
            _currentOpacity = 1d;
            PresentLayeredWindow(_steadyLeft, _steadyTop, 1d, ensureVisible: true);
            _displayTimer.Start();
            return;
        }

        var startTop = _steadyTop + _showOffsetPx;
        _currentTop = startTop;
        _currentOpacity = 0.01d;
        PresentLayeredWindow(_steadyLeft, startTop, _currentOpacity, ensureVisible: true);
        StartAnimation(AnimationPhase.Showing, startTop, _steadyTop, _currentOpacity, 1d, ShowAnimationDurationMs);
    }

    private void EnsureHandleReady()
    {
        if (!IsHandleCreated)
        {
            CreateControl();
            _ = Handle;
        }
    }

    private void ApplyScaledLayout(float dpiScaleFactor, OsdPreferences preferences)
    {
        var sizeFactor = OsdPreferences.NormalizeSize(preferences.SizePercent) / 100f;
        var baselineScale = dpiScaleFactor * (RuntimeDefaults.DefaultOsdScalePercent / 100f) * SizeBaselineFactor;
        var scale = baselineScale * sizeFactor;

        _showOffsetPx = Math.Max(4, ScaleValue(10, scale));
        _hideOffsetPx = Math.Max(3, ScaleValue(8, scale));
        _bottomMarginPx = ScaleValue(BaseBottomMarginPx, scale);
        _cornerRadiusPx = Math.Max(10, ScaleValue(BaseCornerRadiusPx, scale));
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

        _surfaceWidth = Math.Max(16, size.Width);
        _surfaceHeight = Math.Max(16, size.Height);
        LayoutContent();
    }

    private void LayoutContent()
    {
        var showIcon = ShouldShowIcon();
        var showText = ShouldShowText();
        _iconBounds = Rectangle.Empty;
        _titleBounds = Rectangle.Empty;

        if (showIcon && showText)
        {
            var iconSize = _scaledStandardIconSizePx;
            var iconLeft = (_surfaceWidth - iconSize) / 2;
            var iconTop = _scaledTopPaddingPx;
            _iconBounds = new Rectangle(iconLeft, iconTop, iconSize, iconSize);

            var titleWidth = Math.Max(120, _surfaceWidth - (_scaledHorizontalPaddingPx * 2));
            var titleHeight = Math.Max(28, _surfaceHeight - _iconBounds.Bottom - _scaledItemSpacingPx - _scaledBottomPaddingPx);
            var titleLeft = (_surfaceWidth - titleWidth) / 2;
            var titleTop = _iconBounds.Bottom + _scaledItemSpacingPx;
            _titleBounds = new Rectangle(titleLeft, titleTop, titleWidth, titleHeight);
            return;
        }

        if (showIcon)
        {
            var iconSize = _scaledIconOnlyIconSizePx;
            var iconLeft = (_surfaceWidth - iconSize) / 2;
            var iconTop = (_surfaceHeight - iconSize) / 2;
            _iconBounds = new Rectangle(iconLeft, iconTop, iconSize, iconSize);
        }

        if (showText)
        {
            var titleWidth = Math.Max(160, _surfaceWidth - (_scaledHorizontalPaddingPx * 2));
            var titleHeight = Math.Max(32, _surfaceHeight - _scaledTopPaddingPx - _scaledBottomPaddingPx);
            var titleLeft = (_surfaceWidth - titleWidth) / 2;
            var titleTop = (_surfaceHeight - titleHeight) / 2;
            _titleBounds = new Rectangle(titleLeft, titleTop, titleWidth, titleHeight);
        }
    }

    private void UpdateSteadyPosition(Rectangle workingArea)
    {
        _steadyLeft = workingArea.Left + (workingArea.Width - _surfaceWidth) / 2;
        _steadyTop = workingArea.Bottom - _surfaceHeight - _bottomMarginPx;
    }

    private void RenderSurfaceToLayeredBitmap()
    {
        if (_surfaceBitmap is null ||
            _surfaceBitmap.Width != _surfaceWidth ||
            _surfaceBitmap.Height != _surfaceHeight)
        {
            _surfaceBitmap?.Dispose();
            _surfaceBitmap = new Bitmap(_surfaceWidth, _surfaceHeight, PixelFormat.Format32bppPArgb);
        }

        using (var graphics = Graphics.FromImage(_surfaceBitmap))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.Clear(Color.Transparent);
            graphics.CompositingMode = CompositingMode.SourceOver;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.CompositingQuality = CompositingQuality.HighQuality;

            DrawCardBackground(graphics);

            if (ShouldShowIcon() && _currentIconBitmap is not null && !_iconBounds.IsEmpty)
            {
                graphics.DrawImage(_currentIconBitmap, _iconBounds);
            }

            if (ShouldShowText() && !_titleBounds.IsEmpty && !string.IsNullOrWhiteSpace(_titleText))
            {
                DrawTitle(graphics);
            }
        }

        ReleaseLayeredBitmap();
        _layeredHBitmap = _surfaceBitmap.GetHbitmap(Color.FromArgb(0));
    }

    private void DrawCardBackground(Graphics graphics)
    {
        if (_backgroundOpacityPercent <= 0)
        {
            return;
        }

        var fillAlpha = Math.Clamp((int)Math.Round(244d * (_backgroundOpacityPercent / 100d)), 1, 255);
        var cardRect = new RectangleF(1.5f, 1.5f, _surfaceWidth - 3f, _surfaceHeight - 3f);
        var radius = Math.Min(_cornerRadiusPx, Math.Min(cardRect.Width, cardRect.Height) / 2f);

        // Subtle ambient rim for Win11 floating depth
        var shadowRect = new RectangleF(0.5f, 0.5f, _surfaceWidth - 1f, _surfaceHeight - 1f);
        var shadowAlpha = Math.Clamp((int)Math.Round(fillAlpha * 0.14d), 8, 36);
        using (var shadowPath = CreateRoundedRectPath(shadowRect, radius + 1f))
        using (var shadowPen = new Pen(Color.FromArgb(shadowAlpha, 0, 0, 0), 1f))
        {
            graphics.DrawPath(shadowPen, shadowPath);
        }

        var fillColor = _darkTheme
            ? Color.FromArgb(fillAlpha, 28, 30, 36)
            : Color.FromArgb(fillAlpha, 248, 249, 252);

        var borderAlpha = _darkTheme
            ? Math.Clamp((int)Math.Round(fillAlpha * 0.18d), 14, 46)
            : Math.Clamp((int)Math.Round(fillAlpha * 0.15d), 12, 38);
        var borderColor = _darkTheme
            ? Color.FromArgb(borderAlpha, 255, 255, 255)
            : Color.FromArgb(borderAlpha, 0, 0, 0);

        using var cardPath = CreateRoundedRectPath(cardRect, radius);
        using var fillBrush = new SolidBrush(fillColor);
        using var borderPen = new Pen(borderColor, 1f);
        graphics.FillPath(fillBrush, cardPath);
        graphics.DrawPath(borderPen, cardPath);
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

        if (_backgroundOpacityPercent == 0)
        {
            var shadowRect = new Rectangle(_titleBounds.X, _titleBounds.Y + 1, _titleBounds.Width, _titleBounds.Height);
            using var shadowBrush = new SolidBrush(Color.FromArgb(140, _darkTheme ? Color.Black : Color.White));
            graphics.DrawString(_titleText, _titleFont, shadowBrush, shadowRect, format);
        }

        using var brush = new SolidBrush(_contentColor);
        graphics.DrawString(_titleText, _titleFont, brush, _titleBounds, format);
    }

    private void PresentLayeredWindow(int left, int top, double opacity, bool ensureVisible)
    {
        if (!IsHandleCreated || _layeredHBitmap == IntPtr.Zero)
        {
            return;
        }

        var alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255d), 0, 255);
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return;
        }

        var memDc = IntPtr.Zero;
        var oldBitmap = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                return;
            }

            oldBitmap = SelectObject(memDc, _layeredHBitmap);
            var size = new NativeSize(_surfaceWidth, _surfaceHeight);
            var srcPoint = new NativePoint(0, 0);
            var dstPoint = new NativePoint(left, top);
            var blend = new BlendFunction
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = alpha,
                AlphaFormat = AcSrcAlpha
            };

            UpdateLayeredWindow(
                Handle,
                screenDc,
                ref dstPoint,
                ref size,
                memDc,
                ref srcPoint,
                0,
                ref blend,
                UlwAlpha);
        }
        finally
        {
            if (memDc != IntPtr.Zero)
            {
                if (oldBitmap != IntPtr.Zero)
                {
                    SelectObject(memDc, oldBitmap);
                }

                DeleteDC(memDc);
            }

            ReleaseDC(IntPtr.Zero, screenDc);
        }

        if (ensureVisible && !_windowShown)
        {
            ShowWindow(Handle, SwShowNoActivate);
            SetWindowPos(
                Handle,
                HwndTopMost,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
            _windowShown = true;
        }
    }

    private void ReleaseLayeredBitmap()
    {
        if (_layeredHBitmap != IntPtr.Zero)
        {
            DeleteObject(_layeredHBitmap);
            _layeredHBitmap = IntPtr.Zero;
        }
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
        if (!_windowShown || _animationPhase is AnimationPhase.Hidden or AnimationPhase.Hiding)
        {
            return;
        }

        StartAnimation(AnimationPhase.Hiding, _currentTop, _steadyTop + _hideOffsetPx, _currentOpacity, 0d, HideAnimationDurationMs);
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

        _currentTop = (int)Math.Round(_animationStartTop + ((_animationTargetTop - _animationStartTop) * eased));
        _currentOpacity = _animationStartOpacity + ((_animationTargetOpacity - _animationStartOpacity) * eased);
        PresentLayeredWindow(_steadyLeft, _currentTop, _currentOpacity, ensureVisible: false);

        if (progress < 1d)
        {
            return;
        }

        switch (_animationPhase)
        {
            case AnimationPhase.Showing:
                _animationPhase = AnimationPhase.Visible;
                _animationTimer.Stop();
                _currentTop = _steadyTop;
                _currentOpacity = 1d;
                PresentLayeredWindow(_steadyLeft, _steadyTop, 1d, ensureVisible: false);
                _displayTimer.Start();
                break;
            case AnimationPhase.Hiding:
                _animationPhase = AnimationPhase.Hidden;
                _animationTimer.Stop();
                _currentOpacity = 0d;
                if (IsHandleCreated)
                {
                    ShowWindow(Handle, SwHide);
                }

                _windowShown = false;
                break;
            default:
                _animationTimer.Stop();
                break;
        }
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

        var result = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        var rect = new Rectangle(0, 0, width, height);
        var srcData = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dstData = result.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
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
                    else if (a == 255)
                    {
                        pixels[idx] = b;
                        pixels[idx + 1] = g;
                        pixels[idx + 2] = r;
                    }
                    else
                    {
                        pixels[idx] = (byte)((b * a + 127) / 255);
                        pixels[idx + 1] = (byte)((g * a + 127) / 255);
                        pixels[idx + 2] = (byte)((r * a + 127) / 255);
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

    private static GraphicsPath CreateRoundedRectPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var diameter = Math.Max(2f, radius * 2f);
        path.AddArc(rect.Left, rect.Top, diameter, diameter, 180f, 90f);
        path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270f, 90f);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0f, 90f);
        path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90f, 90f);
        path.CloseFigure();
        return path;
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

    private static Color GetContentColor(bool darkTheme)
    {
        return darkTheme
            ? Color.FromArgb(245, 248, 250)
            : Color.FromArgb(36, 40, 48);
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

    private static float ResolveScaleFactor(IntPtr targetWindow)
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

        try
        {
            if (Application.OpenForms.Count > 0 && Application.OpenForms[0] is { } openForm)
            {
                return Math.Max(1f, GetDpiForWindow(openForm.Handle) / 96f);
            }
        }
        catch
        {
        }

        return 1f;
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
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize(int cx, int cy)
    {
        public int Cx = cx;
        public int Cy = cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref NativePoint pptDst,
        ref NativeSize psize,
        IntPtr hdcSrc,
        ref NativePoint pptSrc,
        int crKey,
        ref BlendFunction pblend,
        uint dwFlags);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hDc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr hDc, IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);
}
