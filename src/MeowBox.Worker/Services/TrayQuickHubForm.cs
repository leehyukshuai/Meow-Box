using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed record TrayQuickHubState(
    bool IsListening,
    bool DarkTheme,
    BatteryControlState? Battery);

internal sealed class TrayQuickHubForm : Form
{
    private const int WidthDip = 356;
    private const int HeightDip = 269;
    private const int OuterPaddingDip = 16;
    private const int MarginFromEdgeDip = 12;
    private const int DeactivateDebounceMs = 250;

    private const int WsExToolWindow = 0x00000080;
    private const int WsExTopmost = 0x00000008;
    private const int WmDpiChanged = 0x02E0;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtTransientWindow = 3;
    private const int WcaAccentPolicy = 19;
    private const int AccentEnableAcrylicBlurBehind = 4;
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;

    private static readonly (string ModeKey, string ResKey, string Fallback)[] PerformanceButtonsSpec =
    [
        (BatteryControlCatalog.Silent, "QuickHub.Mode.Silent", "Silent"),
        (BatteryControlCatalog.Smart, "QuickHub.Mode.Smart", "Smart"),
        (BatteryControlCatalog.Extreme, "QuickHub.Mode.Extreme", "Extreme"),
        (BatteryControlCatalog.Battery, "QuickHub.Mode.BatterySaver", "Saver")
    ];

    private static readonly int[] ChargeLimitPresets = [60, 80, 90, 100];

    private readonly Action _openControllerAction;
    private readonly Action<string> _selectPerformanceModeAction;
    private readonly Action<int> _selectChargeLimitAction;
    private readonly Action _toggleListeningAction;

    private readonly HubTileButton _openControllerButton;
    private readonly HubTileButton[] _performanceButtons;
    private readonly HubTileButton[] _chargeButtons;
    private readonly HubTileButton _pauseToggleButton;

    private TrayQuickHubState _state = new(true, true, null);
    private HubPalette _palette = HubPalette.Dark;
    private float _dpiScale = 1f;
    private long _lastDeactivatedTicks;
    private bool _suppressDeactivateHide;
    private bool _acrylicEnabled;

    private Font _brandFont = null!;
    private Font _statusFont = null!;
    private Font _sectionFont = null!;
    private Font _buttonFont = null!;
    private Font _smallButtonFont = null!;

    public TrayQuickHubForm(
        Action openControllerAction,
        Action<string> selectPerformanceModeAction,
        Action<int> selectChargeLimitAction,
        Action toggleListeningAction)
    {
        _openControllerAction = openControllerAction;
        _selectPerformanceModeAction = selectPerformanceModeAction;
        _selectChargeLimitAction = selectChargeLimitAction;
        _toggleListeningAction = toggleListeningAction;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        Text = "Meow Box Quick Hub";
        AccessibleName = "Meow Box Quick Hub";

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);

        _openControllerButton = CreateTileButton(HubButtonRole.SubtleHeader, () =>
        {
            HideHub(recordDeactivate: false);
            _openControllerAction();
        });
        Controls.Add(_openControllerButton);

        _performanceButtons = new HubTileButton[PerformanceButtonsSpec.Length];
        for (var i = 0; i < PerformanceButtonsSpec.Length; i++)
        {
            var modeKey = PerformanceButtonsSpec[i].ModeKey;
            var button = CreateTileButton(HubButtonRole.Segment, () => _selectPerformanceModeAction(modeKey));
            _performanceButtons[i] = button;
            Controls.Add(button);
        }

        _chargeButtons = new HubTileButton[ChargeLimitPresets.Length];
        for (var i = 0; i < ChargeLimitPresets.Length; i++)
        {
            var percent = ChargeLimitPresets[i];
            var button = CreateTileButton(HubButtonRole.Segment, () => _selectChargeLimitAction(percent));
            button.Text = percent.ToString(CultureInfo.InvariantCulture) + "%";
            _chargeButtons[i] = button;
            Controls.Add(button);
        }

        _pauseToggleButton = CreateTileButton(HubButtonRole.Footer, () => _toggleListeningAction());
        Controls.Add(_pauseToggleButton);

        RebuildFonts(1f);
        ApplyPalette(darkTheme: true);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExToolWindow | WsExTopmost;
            return cp;
        }
    }

    public void ToggleFromTray(TrayQuickHubState state)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        if (Visible)
        {
            HideHub(recordDeactivate: false);
            return;
        }

        if (_lastDeactivatedTicks != 0)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_lastDeactivatedTicks).TotalMilliseconds;
            if (elapsedMs < DeactivateDebounceMs)
            {
                return;
            }
        }

        ShowAtWorkingAreaCorner(state, Cursor.Position);
    }

    public void ShowAtWorkingAreaCorner(TrayQuickHubState state, Point? anchorPoint = null)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        var point = anchorPoint ?? Cursor.Position;
        var screen = Screen.FromPoint(point);
        var targetScale = ResolveMonitorScale(point);

        if (!IsHandleCreated)
        {
            CreateControl();
            _ = Handle;
        }

        UpdateScaleAndLayout(targetScale);
        ApplyState(state);
        PositionAtBottomRight(screen.WorkingArea);

        _suppressDeactivateHide = true;
        try
        {
            if (!Visible)
            {
                Show();
            }

            ApplyDwmChrome(_state.DarkTheme);
            Activate();
            _ = SetForegroundWindow(Handle);
        }
        finally
        {
            _suppressDeactivateHide = false;
        }

        Invalidate(true);
    }

    public void HideHub(bool recordDeactivate = false)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        if (recordDeactivate)
        {
            _lastDeactivatedTicks = Stopwatch.GetTimestamp();
        }

        if (Visible)
        {
            Hide();
        }
    }

    public void ApplyState(TrayQuickHubState state)
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        _state = state;
        ApplyPalette(state.DarkTheme);

        _openControllerButton.Text = ResourceStringService.GetString("QuickHub.OpenController", "Open App ↗");
        _openControllerButton.AccessibleName = _openControllerButton.Text;

        var battery = state.Battery;
        var hardwareSupported = battery is { Supported: true };
        var activeModeKey = hardwareSupported
            ? BatteryControlCatalog.ResolveSelectedPerformanceModeKey(battery!.PerformanceModeKey, battery.SelectedPerformanceModeKey)
            : null;
        var activeChargeLimit = hardwareSupported ? battery!.ChargeLimitPercent : -1;

        for (var i = 0; i < PerformanceButtonsSpec.Length; i++)
        {
            var spec = PerformanceButtonsSpec[i];
            var button = _performanceButtons[i];
            button.Text = ResourceStringService.GetString(spec.ResKey, spec.Fallback);
            button.AccessibleName = button.Text;
            button.Enabled = hardwareSupported;
            button.IsSelected = hardwareSupported &&
                string.Equals(activeModeKey, spec.ModeKey, StringComparison.OrdinalIgnoreCase);
        }

        for (var i = 0; i < ChargeLimitPresets.Length; i++)
        {
            var percent = ChargeLimitPresets[i];
            var button = _chargeButtons[i];
            button.Text = percent.ToString(CultureInfo.InvariantCulture) + "%";
            button.AccessibleName = percent >= 100
                ? ResourceStringService.GetString("QuickHub.ChargeLimitOff", "100% (Off)")
                : string.Format(
                    CultureInfo.CurrentUICulture,
                    ResourceStringService.GetString("QuickHub.ChargeLimitFormat", "Limit {0}%"),
                    percent);
            button.Enabled = hardwareSupported;
            button.IsSelected = hardwareSupported && activeChargeLimit == percent;
        }

        _pauseToggleButton.Text = state.IsListening
            ? ResourceStringService.GetString("QuickHub.PauseButton", "Pause remapping")
            : ResourceStringService.GetString("QuickHub.ResumeButton", "Resume remapping");
        _pauseToggleButton.AccessibleName = _pauseToggleButton.Text;
        _pauseToggleButton.IsSelected = !state.IsListening;
        _pauseToggleButton.Enabled = true;

        if (IsHandleCreated)
        {
            ApplyDwmChrome(state.DarkTheme);
        }

        Invalidate(true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDwmChrome(_state.DarkTheme);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!_suppressDeactivateHide)
        {
            HideHub(recordDeactivate: true);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            HideHub(recordDeactivate: false);
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmDpiChanged && m.WParam != IntPtr.Zero)
        {
            var dpi = (int)(m.WParam.ToInt64() & 0xFFFF);
            if (dpi >= 96)
            {
                UpdateScaleAndLayout(dpi / 96f);
                var screen = Screen.FromHandle(Handle);
                PositionAtBottomRight(screen.WorkingArea);
            }
        }

        base.WndProc(ref m);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (!_acrylicEnabled)
        {
            base.OnPaintBackground(e);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(_acrylicEnabled ? Color.Transparent : _palette.SurfaceBackground);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        var pad = S(OuterPaddingDip);
        var contentWidth = ClientSize.Width - (pad * 2);

        // Row 1: Status dot + Brand + Status label
        var headerTop = pad;
        var headerHeight = S(28);
        var dotSize = S(8);
        var dotY = headerTop + ((headerHeight - dotSize) / 2);
        var dotColor = _state.IsListening ? _palette.StatusRunningDot : _palette.StatusPausedDot;
        using (var dotBrush = new SolidBrush(dotColor))
        {
            g.FillEllipse(dotBrush, pad, dotY, dotSize, dotSize);
        }

        using var leftFormat = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        using var rightFormat = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };

        var brandText = "Meow Box";
        var brandX = pad + dotSize + S(8);
        var brandMeasured = g.MeasureString(brandText, _brandFont, contentWidth, leftFormat);
        using (var brandBrush = new SolidBrush(_palette.PrimaryText))
        {
            g.DrawString(brandText, _brandFont, brandBrush, new RectangleF(brandX, headerTop, MathF.Ceiling(brandMeasured.Width) + S(2), headerHeight), leftFormat);
        }

        var statusText = _state.IsListening
            ? ResourceStringService.GetString("Tray.Status.Running", "Running")
            : ResourceStringService.GetString("Tray.Status.Paused", "Paused");
        var statusX = brandX + (int)MathF.Ceiling(brandMeasured.Width) + S(8);
        var statusWidth = Math.Max(S(24), _openControllerButton.Left - statusX - S(6));
        var statusColor = _state.IsListening ? _palette.SecondaryText : _palette.StatusPausedText;
        using (var statusBrush = new SolidBrush(statusColor))
        {
            g.DrawString(statusText, _statusFont, statusBrush, new RectangleF(statusX, headerTop + S(1), statusWidth, headerHeight), leftFormat);
        }

        // Divider 1
        var divider1Y = headerTop + headerHeight + S(11);
        using (var dividerPen = new Pen(_palette.Divider, 1f))
        {
            g.DrawLine(dividerPen, pad, divider1Y, pad + contentWidth, divider1Y);
        }

        // Section 1 header: Performance + live power telemetry
        var perfHeaderY = divider1Y + S(10);
        var sectionHeaderHeight = S(18);
        var perfTitle = ResourceStringService.GetString("QuickHub.PerformanceSection", "Performance");
        using (var secondaryBrush = new SolidBrush(_palette.SecondaryText))
        {
            g.DrawString(perfTitle, _sectionFont, secondaryBrush, new RectangleF(pad, perfHeaderY, contentWidth / 2f, sectionHeaderHeight), leftFormat);

            var powerRightText = BuildPowerSummaryText(_state.Battery);
            if (!string.IsNullOrEmpty(powerRightText))
            {
                g.DrawString(
                    powerRightText,
                    _sectionFont,
                    secondaryBrush,
                    new RectangleF(pad + (contentWidth / 3f), perfHeaderY, contentWidth - (contentWidth / 3f), sectionHeaderHeight),
                    rightFormat);
            }

            // Section 2 header: Smart charging + current charge limit
            var chargeHeaderY = perfHeaderY + sectionHeaderHeight + S(6) + S(36) + S(12);
            var chargeTitle = ResourceStringService.GetString("QuickHub.ChargingSection", "Smart charging");
            g.DrawString(chargeTitle, _sectionFont, secondaryBrush, new RectangleF(pad, chargeHeaderY, contentWidth / 2f, sectionHeaderHeight), leftFormat);

            var chargeRightText = BuildChargeLimitSummaryText(_state.Battery);
            g.DrawString(
                chargeRightText,
                _sectionFont,
                secondaryBrush,
                new RectangleF(pad + (contentWidth / 3f), chargeHeaderY, contentWidth - (contentWidth / 3f), sectionHeaderHeight),
                rightFormat);

            // Divider 2
            var divider2Y = chargeHeaderY + sectionHeaderHeight + S(6) + S(34) + S(12);
            using var dividerPen2 = new Pen(_palette.Divider, 1f);
            g.DrawLine(dividerPen2, pad, divider2Y, pad + contentWidth, divider2Y);
        }

        // Subtle inner frame fallback when DWM border attribute is unavailable
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            using var borderPen = new Pen(_palette.Border, 1f);
            g.DrawRectangle(borderPen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeFonts();
        }

        base.Dispose(disposing);
    }

    private HubTileButton CreateTileButton(HubButtonRole role, Action onClick)
    {
        var button = new HubTileButton(role);
        button.Click += (_, _) => onClick();
        return button;
    }

    private void UpdateScaleAndLayout(float scale)
    {
        var clampedScale = Math.Clamp(scale, 1f, 3.5f);
        if (Math.Abs(_dpiScale - clampedScale) > 0.01f)
        {
            _dpiScale = clampedScale;
            RebuildFonts(clampedScale);
        }

        var width = S(WidthDip);
        var height = S(HeightDip);
        if (ClientSize.Width != width || ClientSize.Height != height)
        {
            ClientSize = new Size(width, height);
        }

        var pad = S(OuterPaddingDip);
        var contentWidth = width - (pad * 2);
        var cornerRadius = S(7);

        // Header Open App button
        var headerHeight = S(28);
        var openWidth = S(104);
        _openControllerButton.Bounds = new Rectangle(width - pad - openWidth, pad, openWidth, headerHeight);
        _openControllerButton.Font = _smallButtonFont;
        _openControllerButton.CornerRadius = S(6);

        // Performance 4-tile row
        var divider1Y = pad + headerHeight + S(11);
        var perfHeaderY = divider1Y + S(10);
        var sectionHeaderHeight = S(18);
        var perfRowY = perfHeaderY + sectionHeaderHeight + S(6);
        var perfRowHeight = S(36);
        LayoutEqualRow(_performanceButtons, pad, perfRowY, contentWidth, perfRowHeight, S(6), cornerRadius, _buttonFont);

        // Charge limit 4-pill row
        var chargeHeaderY = perfRowY + perfRowHeight + S(12);
        var chargeRowY = chargeHeaderY + sectionHeaderHeight + S(6);
        var chargeRowHeight = S(34);
        LayoutEqualRow(_chargeButtons, pad, chargeRowY, contentWidth, chargeRowHeight, S(6), cornerRadius, _buttonFont);

        // Footer Pause/Resume button
        var divider2Y = chargeRowY + chargeRowHeight + S(12);
        var footerY = divider2Y + S(10);
        var footerHeight = S(36);
        _pauseToggleButton.Bounds = new Rectangle(pad, footerY, contentWidth, footerHeight);
        _pauseToggleButton.Font = _buttonFont;
        _pauseToggleButton.CornerRadius = cornerRadius;
    }

    private static void LayoutEqualRow(
        HubTileButton[] buttons,
        int left,
        int top,
        int totalWidth,
        int height,
        int gap,
        int cornerRadius,
        Font font)
    {
        var count = buttons.Length;
        var totalGaps = gap * (count - 1);
        var baseWidth = (totalWidth - totalGaps) / count;
        var remainder = (totalWidth - totalGaps) % count;

        var x = left;
        for (var i = 0; i < count; i++)
        {
            var w = baseWidth + (i < remainder ? 1 : 0);
            buttons[i].Bounds = new Rectangle(x, top, w, height);
            buttons[i].Font = font;
            buttons[i].CornerRadius = cornerRadius;
            x += w + gap;
        }
    }

    private void PositionAtBottomRight(Rectangle workingArea)
    {
        var margin = S(MarginFromEdgeDip);
        var desiredLeft = workingArea.Right - Width - margin;
        var desiredTop = workingArea.Bottom - Height - margin;

        var minLeft = workingArea.Left + S(8);
        var maxLeft = Math.Max(minLeft, workingArea.Right - Width - S(8));
        var minTop = workingArea.Top + S(8);
        var maxTop = Math.Max(minTop, workingArea.Bottom - Height - S(8));

        Location = new Point(
            Math.Clamp(desiredLeft, minLeft, maxLeft),
            Math.Clamp(desiredTop, minTop, maxTop));
    }

    private void ApplyPalette(bool darkTheme)
    {
        _palette = darkTheme ? HubPalette.Dark : HubPalette.Light;
        BackColor = _acrylicEnabled ? Color.Black : _palette.SurfaceBackground;
        _openControllerButton.Palette = _palette;
        _openControllerButton.AcrylicBackdrop = _acrylicEnabled;
        foreach (var button in _performanceButtons)
        {
            button.Palette = _palette;
            button.AcrylicBackdrop = _acrylicEnabled;
        }

        foreach (var button in _chargeButtons)
        {
            button.Palette = _palette;
            button.AcrylicBackdrop = _acrylicEnabled;
        }

        _pauseToggleButton.Palette = _palette;
        _pauseToggleButton.AcrylicBackdrop = _acrylicEnabled;
    }

    private void ApplyDwmChrome(bool darkTheme)
    {
        if (!IsHandleCreated)
        {
            return;
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            try
            {
                var dark = darkTheme ? 1 : 0;
                _ = DwmSetWindowAttribute(Handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

                var backdrop = DwmsbtTransientWindow;
                _ = DwmSetWindowAttribute(Handle, DwmwaSystemBackdropType, ref backdrop, sizeof(int));

                var round = DwmwcpRound;
                _ = DwmSetWindowAttribute(Handle, DwmwaWindowCornerPreference, ref round, sizeof(int));

                var borderColor = ToColorRef(_palette.Border);
                _ = DwmSetWindowAttribute(Handle, DwmwaBorderColor, ref borderColor, sizeof(int));
            }
            catch
            {
            }
        }

        // Use real-time Acrylic blur-behind so frosted translucency stays active reliably
        // (including across tray/IPC activation without falling back to flat inactive gray).
        _acrylicEnabled = TryEnableAcrylicBlurBehind(darkTheme);
        ApplyPalette(darkTheme);
    }

    private bool TryEnableAcrylicBlurBehind(bool darkTheme)
    {
        try
        {
            var tint = darkTheme
                ? Color.FromArgb(140, 18, 20, 26)
                : Color.FromArgb(175, 244, 246, 250);
            var accent = new AccentPolicy
            {
                AccentState = AccentEnableAcrylicBlurBehind,
                AccentFlags = 0,
                GradientColor = ToAbgr(tint)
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

    private void RebuildFonts(float scale)
    {
        DisposeFonts();
        _brandFont = CreateFont(14f * scale, FontStyle.Bold);
        _statusFont = CreateFont(11.5f * scale, FontStyle.Regular);
        _sectionFont = CreateFont(11.5f * scale, FontStyle.Regular);
        _buttonFont = CreateFont(12.5f * scale, FontStyle.Regular);
        _smallButtonFont = CreateFont(11.5f * scale, FontStyle.Regular);
    }

    private void DisposeFonts()
    {
        _brandFont?.Dispose();
        _statusFont?.Dispose();
        _sectionFont?.Dispose();
        _buttonFont?.Dispose();
        _smallButtonFont?.Dispose();
    }

    private static Font CreateFont(float pixelSize, FontStyle style)
    {
        try
        {
            return new Font("Segoe UI Variable Text", pixelSize, style, GraphicsUnit.Pixel);
        }
        catch
        {
            return new Font("Segoe UI", pixelSize, style, GraphicsUnit.Pixel);
        }
    }

    private static string BuildPowerSummaryText(BatteryControlState? battery)
    {
        if (battery is not { Supported: true })
        {
            return ResourceStringService.GetString("QuickHub.HardwareUnavailable", "Unavailable");
        }

        var source = battery.IsAcPowered
            ? ResourceStringService.GetString("QuickHub.Power.Ac", "Plugged in")
            : ResourceStringService.GetString("QuickHub.Power.Battery", "On battery");

        return battery.BatteryLevelPercent is >= 0 and <= 100
            ? $"{source} · {battery.BatteryLevelPercent}%"
            : source;
    }

    private static string BuildChargeLimitSummaryText(BatteryControlState? battery)
    {
        if (battery is not { Supported: true })
        {
            return ResourceStringService.GetString("QuickHub.HardwareUnavailable", "Unavailable");
        }

        if (battery.ChargeLimitPercent >= 100)
        {
            return ResourceStringService.GetString("QuickHub.ChargeLimitOff", "100% (Off)");
        }

        return string.Format(
            CultureInfo.CurrentUICulture,
            ResourceStringService.GetString("QuickHub.ChargeLimitFormat", "Limit {0}%"),
            battery.ChargeLimitPercent);
    }

    private static float ResolveMonitorScale(Point point)
    {
        try
        {
            var monitor = MonitorFromPoint(new NativePoint(point.X, point.Y), MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, MdtEffectiveDpi, out var dpiX, out _) == 0 && dpiX >= 96)
            {
                return dpiX / 96f;
            }
        }
        catch
        {
        }

        return 1f;
    }

    private int S(int dip) => (int)Math.Round(dip * _dpiScale);

    private static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    private static int ToAbgr(Color color) => (color.A << 24) | (color.B << 16) | (color.G << 8) | color.R;

    private enum HubButtonRole
    {
        SubtleHeader,
        Segment,
        Footer
    }

    private sealed record HubPalette(
        Color SurfaceBackground,
        Color Border,
        Color Divider,
        Color PrimaryText,
        Color SecondaryText,
        Color DisabledText,
        Color TileBackground,
        Color TileHoverBackground,
        Color TilePressedBackground,
        Color TileBorder,
        Color SelectedBackground,
        Color SelectedHoverBackground,
        Color SelectedText,
        Color StatusRunningDot,
        Color StatusPausedDot,
        Color StatusPausedText,
        Color PausedFooterBackground,
        Color PausedFooterHoverBackground,
        Color PausedFooterBorder)
    {
        public static readonly HubPalette Dark = new(
            SurfaceBackground: Color.FromArgb(30, 32, 38),
            Border: Color.FromArgb(72, 78, 92),
            Divider: Color.FromArgb(72, 255, 255, 255),
            PrimaryText: Color.FromArgb(245, 247, 250),
            SecondaryText: Color.FromArgb(192, 198, 210),
            DisabledText: Color.FromArgb(115, 121, 134),
            TileBackground: Color.FromArgb(92, 58, 63, 76),
            TileHoverBackground: Color.FromArgb(135, 76, 82, 98),
            TilePressedBackground: Color.FromArgb(72, 44, 48, 58),
            TileBorder: Color.FromArgb(52, 255, 255, 255),
            SelectedBackground: Color.FromArgb(232, 47, 116, 224),
            SelectedHoverBackground: Color.FromArgb(245, 60, 129, 236),
            SelectedText: Color.FromArgb(255, 255, 255),
            StatusRunningDot: Color.FromArgb(60, 203, 127),
            StatusPausedDot: Color.FromArgb(245, 176, 65),
            StatusPausedText: Color.FromArgb(245, 190, 96),
            PausedFooterBackground: Color.FromArgb(156, 84, 66, 36),
            PausedFooterHoverBackground: Color.FromArgb(182, 102, 80, 44),
            PausedFooterBorder: Color.FromArgb(176, 178, 134, 62));

        public static readonly HubPalette Light = new(
            SurfaceBackground: Color.FromArgb(249, 250, 252),
            Border: Color.FromArgb(204, 210, 220),
            Divider: Color.FromArgb(46, 0, 0, 0),
            PrimaryText: Color.FromArgb(24, 28, 34),
            SecondaryText: Color.FromArgb(84, 92, 104),
            DisabledText: Color.FromArgb(148, 154, 166),
            TileBackground: Color.FromArgb(148, 255, 255, 255),
            TileHoverBackground: Color.FromArgb(198, 255, 255, 255),
            TilePressedBackground: Color.FromArgb(118, 232, 236, 244),
            TileBorder: Color.FromArgb(36, 0, 0, 0),
            SelectedBackground: Color.FromArgb(236, 0, 103, 192),
            SelectedHoverBackground: Color.FromArgb(248, 16, 115, 204),
            SelectedText: Color.FromArgb(255, 255, 255),
            StatusRunningDot: Color.FromArgb(22, 163, 74),
            StatusPausedDot: Color.FromArgb(217, 119, 6),
            StatusPausedText: Color.FromArgb(180, 95, 6),
            PausedFooterBackground: Color.FromArgb(196, 254, 243, 199),
            PausedFooterHoverBackground: Color.FromArgb(224, 253, 230, 138),
            PausedFooterBorder: Color.FromArgb(190, 217, 155, 38));
    }

    private sealed class HubTileButton : Control
    {
        private readonly HubButtonRole _role;
        private bool _hovered;
        private bool _pressed;
        private bool _isSelected;
        private bool _acrylicBackdrop;
        private int _cornerRadius = 7;
        private HubPalette _palette = HubPalette.Dark;

        public HubTileButton(HubButtonRole role)
        {
            _role = role;
            Cursor = Cursors.Hand;
            TabStop = true;
            AccessibleRole = AccessibleRole.PushButton;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.StandardClick |
                ControlStyles.UserPaint,
                true);
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    Invalidate();
                }
            }
        }

        public int CornerRadius
        {
            get => _cornerRadius;
            set
            {
                if (_cornerRadius != value)
                {
                    _cornerRadius = value;
                    Invalidate();
                }
            }
        }

        public HubPalette Palette
        {
            get => _palette;
            set
            {
                _palette = value;
                Invalidate();
            }
        }

        public bool AcrylicBackdrop
        {
            get => _acrylicBackdrop;
            set
            {
                if (_acrylicBackdrop != value)
                {
                    _acrylicBackdrop = value;
                    Invalidate();
                }
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovered = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _pressed = false;
            Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode is Keys.Enter or Keys.Space && Enabled)
            {
                OnClick(EventArgs.Empty);
                e.Handled = true;
            }
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (!_acrylicBackdrop)
            {
                base.OnPaintBackground(e);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(_acrylicBackdrop ? Color.Transparent : _palette.SurfaceBackground);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            var radius = Math.Min(_cornerRadius, Math.Min(rect.Width, rect.Height) / 2f);

            Color fillColor;
            Color borderColor;
            Color textColor;

            if (!Enabled)
            {
                fillColor = _palette.TileBackground;
                borderColor = _palette.Divider;
                textColor = _palette.DisabledText;
            }
            else if (_role == HubButtonRole.Footer && _isSelected)
            {
                fillColor = _hovered ? _palette.PausedFooterHoverBackground : _palette.PausedFooterBackground;
                borderColor = _palette.PausedFooterBorder;
                textColor = _palette.StatusPausedText;
            }
            else if (_role == HubButtonRole.Segment && _isSelected)
            {
                fillColor = _hovered ? _palette.SelectedHoverBackground : _palette.SelectedBackground;
                borderColor = fillColor;
                textColor = _palette.SelectedText;
            }
            else if (_role == HubButtonRole.SubtleHeader)
            {
                fillColor = _pressed
                    ? _palette.TilePressedBackground
                    : _hovered ? _palette.TileHoverBackground : Color.Transparent;
                borderColor = _hovered ? _palette.TileBorder : Color.Transparent;
                textColor = _palette.SecondaryText;
            }
            else
            {
                fillColor = _pressed
                    ? _palette.TilePressedBackground
                    : _hovered ? _palette.TileHoverBackground : _palette.TileBackground;
                borderColor = _palette.TileBorder;
                textColor = _palette.PrimaryText;
            }

            using (var path = CreateRoundedPath(rect, radius))
            {
                if (fillColor != Color.Transparent)
                {
                    using var fillBrush = new SolidBrush(fillColor);
                    g.FillPath(fillBrush, path);
                }

                if (borderColor != Color.Transparent)
                {
                    using var borderPen = new Pen(borderColor, 1f);
                    g.DrawPath(borderPen, path);
                }

                if (Focused && ShowFocusCues && Enabled)
                {
                    using var focusPen = new Pen(_palette.SelectedBackground, 1.5f);
                    g.DrawPath(focusPen, path);
                }
            }

            using var textBrush = new SolidBrush(textColor);
            using var format = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(Text, Font, textBrush, new RectangleF(0, 0, Width, Height), format);
        }

        private static GraphicsPath CreateRoundedPath(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            var d = Math.Max(2f, radius * 2f);
            path.AddArc(rect.Left, rect.Top, d, d, 180f, 90f);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270f, 90f);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint(int x, int y)
    {
        public int X = x;
        public int Y = y;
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
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);
}
