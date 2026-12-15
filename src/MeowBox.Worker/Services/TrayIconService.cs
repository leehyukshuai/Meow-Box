using System.Runtime.InteropServices;
using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using static MeowBox.Core.Models.BatteryControlCatalog;
using static MeowBox.Core.Services.ResourceStringService;

namespace MeowBox.Worker.Services;

internal sealed class TrayIconService : NativeWindow, IDisposable
{
    private const int MaxTooltipLength = 63;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCmd = 0x0100;
    private const uint WmNull = 0;
    private readonly NotifyIcon _notifyIcon = new() { Text = "Meow Box" };
    private readonly Icon _currentIcon = LoadApplicationIcon();

    public TrayIconService(
        Action openController,
        Func<bool> isDarkTheme,
        Func<BatteryControlState> getCachedBattery,
        Func<AppPreferences> getPreferences,
        Action refreshBattery,
        Action<string> selectPerformanceMode,
        Action<int> selectEnergySaverThreshold,
        Action<int> selectChargeLimit,
        Action exitService)
    {
        // TrackPopupMenuEx needs a top-level owner on the tray message loop.
        CreateHandle(new CreateParams { Caption = "MeowBoxTrayMenu" });
        _notifyIcon.Icon = _currentIcon;
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                openController();
            }
            else if (e.Button == MouseButtons.Right)
            {
                var position = Cursor.Position;
                ApplyMenuTheme(isDarkTheme());
                using var menu = new TrayMenu(getCachedBattery(), getPreferences(), openController, selectPerformanceMode,
                    selectEnergySaverThreshold, selectChargeLimit, exitService);
                refreshBattery();
                SetForegroundWindow(Handle);
                var command = TrackPopupMenuEx(menu.Handle, TpmReturnCmd | TpmNoNotify | TpmRightButton,
                    position.X, position.Y, Handle, IntPtr.Zero);
                PostMessageW(Handle, WmNull, IntPtr.Zero, IntPtr.Zero);
                menu.Execute(command);
            }
        };
    }

    public void SetVisible(bool visible) => _notifyIcon.Visible = visible;

    private static void ApplyMenuTheme(bool dark)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            return;
        }

        try
        {
            // Ordinal 135 was AllowDarkModeForApp(BOOL) until Windows 10 1903.
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
            {
                SetPreferredAppMode(dark ? PreferredAppMode.ForceDark : PreferredAppMode.ForceLight);
            }
            else
            {
                AllowDarkModeForApp(dark);
            }

            FlushMenuThemes();
        }
        catch (EntryPointNotFoundException)
        {
            // These optional theme exports are undocumented. Keep the system menu.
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
        _currentIcon.Dispose();
        DestroyHandle();
    }

    private enum PreferredAppMode { ForceDark = 2, ForceLight = 3 }

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern PreferredAppMode SetPreferredAppMode(PreferredAppMode mode);

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern bool AllowDarkModeForApp(bool dark);

    [DllImport("uxtheme.dll", EntryPoint = "#136")]
    private static extern void FlushMenuThemes();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);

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

internal sealed class TrayMenu : IDisposable
{
    private const uint MfGrayed = 0x0001;
    private const uint MfChecked = 0x0008;
    private const uint MfPopup = 0x0010;
    private const uint MfSeparator = 0x0800;
    private static readonly int[] ChargeLimits = [60, 80, 90, 100];
    private readonly List<Action> _commands = [];

    internal IntPtr Handle { get; } = CreatePopupMenu();

    public TrayMenu(BatteryControlState state, AppPreferences preferences, Action openController, Action<string> selectMode,
        Action<int> selectThreshold, Action<int> selectChargeLimit, Action exitService)
    {
        AddItem(Handle, GetString("Tray.Menu.Dashboard", "Dashboard"), openController);
        AppendMenuW(Handle, MfSeparator, IntPtr.Zero, null);

        var modes = AddSubmenu(GetString("Tray.Menu.Performance", "Performance Mode"));
        foreach (var mode in GetPerformanceModeDisplayOrder(preferences))
        {
            var label = mode switch
            {
                Silent => GetString("Tray.Menu.Quiet", "Quiet Mode"),
                Smart => GetString("Tray.Menu.Smart", "Smart Mode"),
                Extreme => GetString("Tray.Menu.Extreme", "Extreme Mode"),
                _ => GetPerformanceModeLabel(Battery)
            };
            AddItem(modes, label, () => selectMode(mode == Battery ? WorkerCommandType.EnterBatterySaver : mode),
                state.SelectedPerformanceModeKey == mode, CanSelectPerformanceMode(mode, state.IsAcPowered));
        }

        var thresholds = AddSubmenu(GetString("BatterySaverCardTitleText.Text", "Auto Power Saver"));
        foreach (var percent in BatteryModeOnDcThresholdOrder)
        {
            AddItem(thresholds, GetEnergySaverThresholdLabel(percent), () => selectThreshold(percent),
                percent == state.EnergySaverThresholdPercent);
        }

        var charging = AddSubmenu(GetString("Tray.Menu.Charging", "Smart Charging"));
        foreach (var percent in ChargeLimits)
        {
            AddItem(charging, $"{percent}%", () => selectChargeLimit(percent), percent == state.ChargeLimitPercent);
        }

        AppendMenuW(Handle, MfSeparator, IntPtr.Zero, null);
        AddItem(Handle, GetString("Tray.Menu.ExitService", "Exit Service"), exitService);
    }

    private IntPtr AddSubmenu(string title)
    {
        var submenu = CreatePopupMenu();
        if (!AppendMenuW(Handle, MfPopup, submenu, title))
        {
            DestroyMenu(submenu);
            return IntPtr.Zero;
        }

        return submenu;
    }

    private void AddItem(IntPtr menu, string text, Action action, bool selected = false, bool enabled = true)
    {
        var flags = (selected ? MfChecked : 0) | (enabled ? 0 : MfGrayed);
        _commands.Add(action);
        AppendMenuW(menu, flags, _commands.Count, text);
    }

    public void Execute(uint command)
    {
        // Zero means dismissal. Command IDs are one-based and local to this popup.
        if (command > 0 && command <= _commands.Count)
        {
            _commands[(int)command - 1]();
        }
    }

    public void Dispose() => DestroyMenu(Handle);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, IntPtr idOrSubmenu, string? text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);
}
