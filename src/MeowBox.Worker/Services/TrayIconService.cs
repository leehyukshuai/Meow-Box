using System.Drawing.Drawing2D;
using System.Drawing.Text;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed class TrayIconService : IDisposable
{
    private const int MaxTooltipLength = 63;

    private readonly ContextMenuStrip _menu = new();
    private readonly TrayMenuItem _performance = new("\uE9D9");
    private readonly TrayMenuItem _charging = new("\uE945");
    private readonly NotifyIcon _notifyIcon = new() { Text = "Meow Box" };
    private readonly Font _menuFont = new("Segoe UI Variable Text", 10f);
    private readonly Font _boldFont;
    private readonly Icon _currentIcon = LoadApplicationIcon();

    public TrayIconService(
        Action openController,
        Action onLeftClick,
        Func<bool> isDarkTheme,
        Func<BatteryControlState?> getCachedBattery,
        Action refreshBattery,
        Action<string> selectPerformanceMode,
        Action<int> selectChargeLimit,
        Action exitService)
    {
        _boldFont = new Font(_menuFont, FontStyle.Bold);
        var open = new TrayMenuItem("\uE8A7") { Font = _boldFont };
        open.Click += (_, _) => openController();
        var exit = new TrayMenuItem("\uE7E8");
        exit.Click += (_, _) => exitService();
        _menu.Items.AddRange([open, new ToolStripSeparator(), _performance, _charging, new ToolStripSeparator(), exit]);

        foreach (var spec in TrayQuickHubForm.PerformanceButtonsSpec)
        {
            var item = new TrayMenuItem { Tag = spec.ModeKey };
            item.Click += (_, _) => selectPerformanceMode(spec.ModeKey);
            _performance.DropDownItems.Add(item);
        }

        foreach (var percent in TrayQuickHubForm.ChargeLimitPresets)
        {
            var item = new TrayMenuItem { Text = $"{percent}%", Tag = percent };
            item.Click += (_, _) => selectChargeLimit(percent);
            _charging.DropDownItems.Add(item);
        }

        foreach (var menu in new[] { _menu, _performance.DropDown, _charging.DropDown })
        {
            var renderer = new TrayMenuRenderer();
            menu.Renderer = renderer;
            menu.Font = _menuFont;
            LayoutMenu(menu);
            menu.Opening += (_, _) =>
            {
                LayoutMenu(menu);
                renderer.Dark = isDarkTheme();
                renderer.Acrylic = TrayQuickHubForm.ApplyAcrylic(menu.Handle, renderer.Dark);
            };
        }

        void UpdateLabels()
        {
            open.Text = ResourceStringService.GetString("Tray.Menu.OpenController", "Open Meow Box");
            _performance.Text = ResourceStringService.GetString("QuickHub.PerformanceSection", "Performance");
            _charging.Text = ResourceStringService.GetString("QuickHub.ChargingSection", "Smart charging");
            exit.Text = ResourceStringService.GetString("Tray.Menu.ExitService", "Exit service");
        }

        // NotifyIcon positions the popup using its size before Opening fires.
        UpdateLabels();
        _menu.Opening += (_, _) =>
        {
            UpdateLabels();
            UpdateMenuState(getCachedBattery());
            refreshBattery();
        };

        _notifyIcon.ContextMenuStrip = _menu;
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
        var width = (int)Math.Round((menu == _menu ? 192 : 148) * scale);
        if (menu.MinimumSize.Width == width)
        {
            return;
        }

        menu.MinimumSize = new Size(width, 0);
        var inset = (int)Math.Round(5 * scale);
        var padding = (int)Math.Round(8 * scale);
        menu.Padding = new Padding(0, inset, 0, inset);
        foreach (var item in menu.Items.OfType<TrayMenuItem>())
        {
            item.Padding = new Padding(0, padding, 0, padding);
        }
    }

    public void UpdateMenuState(BatteryControlState? battery)
    {
        _performance.Enabled = _charging.Enabled = battery is { Supported: true };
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
        _menu.Dispose();
        _boldFont.Dispose();
        _menuFont.Dispose();
        _currentIcon.Dispose();
    }

    private sealed class TrayMenuItem(string? glyph = null) : ToolStripMenuItem
    {
        public string? Glyph { get; } = glyph;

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
        public bool Acrylic { get; set; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(Acrylic ? Color.Transparent : Dark ? Color.FromArgb(32, 35, 41) : Color.WhiteSmoke);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            var inset = (int)(8 * e.Graphics.DpiX / 96);
            var y = e.Item.Height / 2;
            using var pen = new Pen(Color.FromArgb(32, Dark ? Color.White : Color.Black));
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
            var rect = new RectangleF(4 * scale, 0, e.Item.Width - 8 * scale, e.Item.Height - 1);
            using var path = TrayQuickHubForm.CreateRoundedPath(rect, 4.5f * scale);
            using var fill = new SolidBrush(Dark ? Color.FromArgb(26, Color.White) : Color.FromArgb(18, Color.Black));
            g.FillPath(fill, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var g = e.Graphics;
            var item = (TrayMenuItem)e.Item;
            var scale = g.DpiX / 96f;
            var center = item.Height / 2f;
            var color = Dark ? Color.FromArgb(245, 247, 251) : Color.FromArgb(25, 34, 47);
            using var text = new SolidBrush(item.Enabled ? color : Color.FromArgb(120, color));
            using var format = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString(item.Text, item.Font, text, 40 * scale, center, format);

            format.Alignment = StringAlignment.Center;
            using var icon = new Font("Segoe Fluent Icons", 16 * scale, GraphicsUnit.Pixel);
            if (item.Checked)
            {
                using var accent = new SolidBrush(Dark ? Color.FromArgb(116, 209, 255) : Color.FromArgb(0, 98, 169));
                g.DrawString("\uE73E", icon, accent, 21 * scale, center, format);
            }
            else if (item.Glyph is not null)
            {
                g.DrawString(item.Glyph, icon, text, 21 * scale, center, format);
            }

            if (item.HasDropDownItems)
            {
                using var chevron = new Font("Segoe Fluent Icons", 10 * scale, GraphicsUnit.Pixel);
                g.DrawString("\uE76C", chevron, text, item.Width - 19 * scale, center, format);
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
