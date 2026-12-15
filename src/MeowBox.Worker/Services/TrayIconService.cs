using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed class TrayIconService : IDisposable
{
    private const int MaxTooltipLength = 63;

    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _performance = new();
    private readonly ToolStripMenuItem _charging = new();
    private readonly NotifyIcon _notifyIcon = new() { Text = "Meow Box" };
    private readonly Font _boldFont;
    private readonly Icon _currentIcon = LoadApplicationIcon();

    public TrayIconService(
        Action openController,
        Action onLeftClick,
        Func<BatteryControlState?> getCachedBattery,
        Action refreshBattery,
        Action<string> selectPerformanceMode,
        Action<int> selectChargeLimit,
        Action exitService)
    {
        _boldFont = new Font(_menu.Font, FontStyle.Bold);
        var open = new ToolStripMenuItem { Font = _boldFont };
        open.Click += (_, _) => openController();
        var exit = new ToolStripMenuItem();
        exit.Click += (_, _) => exitService();
        _menu.Items.AddRange([open, new ToolStripSeparator(), _performance, _charging, new ToolStripSeparator(), exit]);

        foreach (var spec in TrayQuickHubForm.PerformanceButtonsSpec)
        {
            var item = new ToolStripMenuItem { Tag = spec.ModeKey };
            item.Click += (_, _) => selectPerformanceMode(spec.ModeKey);
            _performance.DropDownItems.Add(item);
        }

        foreach (var percent in TrayQuickHubForm.ChargeLimitPresets)
        {
            var item = new ToolStripMenuItem($"{percent}%") { Tag = percent };
            item.Click += (_, _) => selectChargeLimit(percent);
            _charging.DropDownItems.Add(item);
        }

        var padding = new Padding(4, _menu.Font.Height / 4, 4, _menu.Font.Height / 4);
        foreach (var item in _menu.Items.OfType<ToolStripMenuItem>()
            .Concat(_performance.DropDownItems.OfType<ToolStripMenuItem>())
            .Concat(_charging.DropDownItems.OfType<ToolStripMenuItem>()))
        {
            item.Padding = padding;
        }

        _menu.Opening += (_, _) =>
        {
            open.Text = ResourceStringService.GetString("Tray.Menu.OpenController", "Open Meow Box");
            _performance.Text = ResourceStringService.GetString("QuickHub.PerformanceSection", "Performance");
            _charging.Text = ResourceStringService.GetString("QuickHub.ChargingSection", "Smart charging");
            exit.Text = ResourceStringService.GetString("Tray.Menu.ExitService", "Exit service");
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
        _currentIcon.Dispose();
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
