using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed class TrayIconService : IDisposable
{
    private const int MaxTooltipLength = 63;

    internal ContextMenuStrip Menu { get; } = new();
    private readonly TrayMenuItem _performance = new();
    private readonly TrayMenuItem _autoSaver = new();
    private readonly TrayMenuItem _exitSaver = new() { Enabled = false };
    private readonly TrayMenuItem _charging = new();
    private readonly NotifyIcon _notifyIcon = new() { Text = "Meow Box" };
    private readonly Font _menuFont = new("Segoe UI Variable Text", 9.5f);
    private readonly Icon _currentIcon = LoadApplicationIcon();

    public TrayIconService(
        Action openController,
        Action onLeftClick,
        Func<bool> isDarkTheme,
        Func<BatteryControlState?> getCachedBattery,
        Action refreshBattery,
        Action<string> selectPerformanceMode,
        Action exitEnergySaver,
        Action<int> selectEnergySaverThreshold,
        Action<int> selectChargeLimit,
        Action exitService)
    {
        var open = new TrayMenuItem();
        open.Click += (_, _) => openController();
        var exit = new TrayMenuItem();
        exit.Click += (_, _) => exitService();
        _exitSaver.Click += (_, _) => exitEnergySaver();
        Menu.Items.AddRange([open, new ToolStripSeparator(), _performance, _autoSaver, _charging, new ToolStripSeparator(), exit]);

        foreach (var spec in TrayQuickHubForm.PerformanceButtonsSpec)
        {
            var item = new TrayMenuItem { Tag = spec.ModeKey };
            item.Click += (_, _) => selectPerformanceMode(spec.ModeKey);
            _performance.DropDownItems.Add(item);
        }

        int[] thresholds = [BatteryControlCatalog.AutoSwitchNeverThreshold, 20, 30, 40, 50, 60, BatteryControlCatalog.AutoSwitchAlwaysThreshold];
        foreach (var percent in thresholds)
        {
            var item = new TrayMenuItem { Tag = percent };
            item.Click += (_, _) => selectEnergySaverThreshold(percent);
            _autoSaver.DropDownItems.Add(item);
        }

        _autoSaver.DropDownItems.Add(new ToolStripSeparator());
        _autoSaver.DropDownItems.Add(_exitSaver);

        foreach (var percent in TrayQuickHubForm.ChargeLimitPresets)
        {
            var item = new TrayMenuItem { Text = $"{percent}%", Tag = percent };
            item.Click += (_, _) => selectChargeLimit(percent);
            _charging.DropDownItems.Add(item);
        }

        foreach (var menu in new[] { Menu, _performance.DropDown, _autoSaver.DropDown, _charging.DropDown })
        {
            var renderer = new TrayMenuRenderer();
            menu.Renderer = renderer;
            menu.Font = _menuFont;
            if (menu is ToolStripDropDownMenu dropDownMenu)
            {
                dropDownMenu.ShowImageMargin = false;
                dropDownMenu.ShowCheckMargin = false;
            }
            menu.DropShadowEnabled = true;
            LayoutMenu(menu);
            menu.Opening += (_, _) =>
            {
                LayoutMenu(menu);
                renderer.Dark = isDarkTheme();
                ApplyNativeMenuWindowStyle(menu.Handle, renderer.Dark);
            };
        }

        void UpdateLabels()
        {
            open.Text = ResourceStringService.GetString("Tray.Menu.OpenController", "Open Meow Box");
            _charging.Text = ResourceStringService.GetString("QuickHub.ChargingSection", "Smart charging");
            exit.Text = ResourceStringService.GetString("Tray.Menu.ExitService", "Exit service");
        }

        // NotifyIcon positions the popup using its size before Opening fires.
        UpdateLabels();
        UpdateMenuState(getCachedBattery());
        Menu.Opening += (_, _) =>
        {
            UpdateLabels();
            UpdateMenuState(getCachedBattery());
            refreshBattery();
        };

        _notifyIcon.ContextMenuStrip = Menu;
        _notifyIcon.DoubleClick += (_, _) => openController();
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                onLeftClick();
            }
        };
        _notifyIcon.Icon = _currentIcon;
    }

    public bool IsVisible => _notifyIcon.Visible;

    public void SetVisible(bool visible)
    {
        if (_notifyIcon.Visible == visible)
        {
            return;
        }

        _notifyIcon.Visible = visible;
    }

    private void LayoutMenu(ToolStripDropDown menu)
    {
        var scale = menu.DeviceDpi / 96f;
        var width = (int)Math.Round((menu == Menu || menu == _autoSaver.DropDown ? 180 : 138) * scale);
        if (menu.MinimumSize.Width == width)
        {
            return;
        }

        menu.MinimumSize = new Size(width, 0);
        var inset = (int)Math.Round(4 * scale);
        var padding = (int)Math.Round(6 * scale);
        menu.Padding = new Padding(0, inset, 0, inset);
        foreach (var item in menu.Items.OfType<TrayMenuItem>())
        {
            item.Padding = new Padding(0, padding, 0, padding);
        }
    }

    public void UpdateMenuState(BatteryControlState? battery)
    {
        _performance.Enabled = _charging.Enabled = battery is { Supported: true };
        _performance.Text = ResourceStringService.GetString("QuickHub.PerformanceSection", "Performance");
        _autoSaver.Text = ResourceStringService.GetString("BatterySaverCardTitleText.Text", "Auto Energy Saver");
        _exitSaver.Enabled = battery is { Supported: true, IsBatterySaverEnabled: true };
        _exitSaver.Text = ResourceStringService.GetString("Battery.EnergySaver.Exit", "Exit Energy Saver");
        foreach (var item in _autoSaver.DropDownItems.OfType<TrayMenuItem>())
        {
            if (item.Tag is int percent)
            {
                item.Text = BatteryControlCatalog.GetEnergySaverThresholdLabel(percent);
                item.Checked = percent == battery?.EnergySaverThresholdPercent;
            }
        }

        foreach (ToolStripMenuItem item in _performance.DropDownItems)
        {
            var mode = (string)item.Tag!;
            item.Text = BatteryControlCatalog.GetPerformanceModeLabel(mode);
            item.Checked = _performance.Enabled && mode == battery?.SelectedPerformanceModeKey;
        }

        foreach (ToolStripMenuItem item in _charging.DropDownItems)
        {
            item.Checked = _charging.Enabled && (int)item.Tag! == battery?.ChargeLimitPercent;
        }
    }

    public void UpdateTooltip(bool isListening, string? performanceModeLabel)
    {
        var status = isListening
            ? ResourceStringService.GetString("Tray.Status.Running", "Running")
            : ResourceStringService.GetString("Tray.Status.Paused", "Paused");

        var text = isListening && !string.IsNullOrWhiteSpace(performanceModeLabel)
            ? $"Meow Box · {status} · {performanceModeLabel}"
            : $"Meow Box · {status}";

        if (text.Length > MaxTooltipLength)
        {
            text = text[..(MaxTooltipLength - 1)] + "…";
        }

        if (!string.Equals(_notifyIcon.Text, text, StringComparison.Ordinal))
        {
            _notifyIcon.Text = text;
        }
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        Menu.Dispose();
        _menuFont.Dispose();
        _currentIcon.Dispose();
    }

    private static void ApplyNativeMenuWindowStyle(IntPtr handle, bool dark)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }

        // Native Win11 rounded solid popup with subtle hairline border (no acrylic/blur bloat).
        var cornerPreference = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(handle, 33, ref cornerPreference, sizeof(int));

        var darkMode = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, 20, ref darkMode, sizeof(int));

        // COLORREF = 0x00BBGGRR: subtle soft border (#404040 dark / #D6D6D6 light)
        var borderColor = dark ? 0x00404040 : 0x00D6D6D6;
        _ = DwmSetWindowAttribute(handle, 34, ref borderColor, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    private sealed class TrayMenuItem : ToolStripMenuItem
    {
        protected override void SetBounds(Rectangle bounds)
        {
            // WinForms anchors submenus to the item, even when the popup has a larger minimum width.
            if (Owner is { } menu)
            {
                bounds.Width = Math.Max(bounds.Width, menu.MinimumSize.Width);
            }

            base.SetBounds(bounds);
        }
    }

    private sealed class TrayMenuRenderer : ToolStripRenderer
    {
        public bool Dark { get; set; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(Dark ? Color.FromArgb(44, 44, 44) : Color.FromArgb(249, 249, 249));
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            // Native DWM border handles rounded outer chrome cleanly without square WinForms corners.
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            var scale = e.Graphics.DpiX / 96f;
            var inset = (int)Math.Round(10 * scale);
            var y = e.Item.Height / 2;
            using var pen = new Pen(Dark ? Color.FromArgb(28, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0), 1f);
            e.Graphics.DrawLine(pen, inset, y, e.Item.Width - inset, y);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || (!e.Item.Selected && !e.Item.Pressed))
            {
                return;
            }

            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var scale = g.DpiX / 96f;
            var marginX = 4 * scale;
            var rect = new RectangleF(marginX, 1 * scale, e.Item.Width - (marginX * 2f), e.Item.Height - (2 * scale));
            using var path = TrayQuickHubForm.CreateRoundedPath(rect, 4f * scale);
            using var fill = new SolidBrush(Dark ? Color.FromArgb(58, 58, 58) : Color.FromArgb(234, 234, 234));
            g.FillPath(fill, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var g = e.Graphics;
            var item = (TrayMenuItem)e.Item;
            var scale = g.DpiX / 96f;
            var centerY = item.Height / 2f;
            var textColor = Dark ? Color.FromArgb(242, 242, 242) : Color.FromArgb(28, 28, 28);
            var drawColor = item.Enabled ? textColor : Color.FromArgb(115, textColor);

            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var textBrush = new SolidBrush(drawColor);
            using var format = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
            g.DrawString(item.Text, item.Font, textBrush, 34 * scale, centerY, format);

            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (item.Checked)
            {
                // Minimalist crisp vector checkmark matching native Win11 context menus.
                var cx = 17 * scale;
                using var checkPen = new Pen(drawColor, 1.35f * scale)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                var p1 = new PointF(cx - 4.2f * scale, centerY + 0.2f * scale);
                var p2 = new PointF(cx - 1.2f * scale, centerY + 3.2f * scale);
                var p3 = new PointF(cx + 4.4f * scale, centerY - 3.0f * scale);
                g.DrawLines(checkPen, [p1, p2, p3]);
            }

            if (item.HasDropDownItems)
            {
                // Minimalist crisp right chevron '>'.
                var rx = item.Width - (16 * scale);
                var chevronColor = item.Enabled
                    ? (Dark ? Color.FromArgb(190, 190, 190) : Color.FromArgb(96, 96, 96))
                    : Color.FromArgb(95, textColor);
                using var chevronPen = new Pen(chevronColor, 1.25f * scale)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                var a = new PointF(rx - 2.0f * scale, centerY - 3.6f * scale);
                var b = new PointF(rx + 2.0f * scale, centerY);
                var c = new PointF(rx - 2.0f * scale, centerY + 3.6f * scale);
                g.DrawLines(chevronPen, [a, b, c]);
            }
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { }
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) { }
    }

    private static Icon LoadApplicationIcon()
    {
        var iconPath = BuiltInAssetResolver.ResolveApplicationIconPath("app");
        if (string.IsNullOrWhiteSpace(iconPath))
        {
            throw new FileNotFoundException(
                $"Application icon 'app' was not found under assets\\{BuiltInAssetResolver.AppIconsDirectoryName}.");
        }

        try
        {
            return new Icon(iconPath);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Failed to load application icon from '{iconPath}'.", exception);
        }
    }
}
