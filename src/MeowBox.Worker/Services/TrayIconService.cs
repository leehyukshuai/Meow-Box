using System.Runtime.InteropServices;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal sealed class TrayIconService : IDisposable
{
    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmLeftAlign = 0x0000;
    private const uint TpmBottomAlign = 0x0020;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCommand = 0x0100;
    private const uint WmNull = 0x0000;
    private const int OpenControllerCommandId = 1001;
    private const int ToggleListeningCommandId = 1002;
    private const int ExitServiceCommandId = 1003;
    private const int MaxTooltipLength = 63;

    private readonly Action _openControllerCallback;
    private readonly Action _toggleQuickHubCallback;
    private readonly Action _toggleListeningCallback;
    private readonly Func<bool> _isListeningProvider;
    private readonly Action _exitServiceCallback;
    private readonly PopupMenuWindow _popupMenuWindow = new();
    private readonly NotifyIcon _notifyIcon = new()
    {
        Text = "Meow Box"
    };

    private Icon? _currentIcon;

    public TrayIconService(
        Action openControllerCallback,
        Action toggleQuickHubCallback,
        Action toggleListeningCallback,
        Func<bool> isListeningProvider,
        Action exitServiceCallback)
    {
        _openControllerCallback = openControllerCallback;
        _toggleQuickHubCallback = toggleQuickHubCallback;
        _toggleListeningCallback = toggleListeningCallback;
        _isListeningProvider = isListeningProvider;
        _exitServiceCallback = exitServiceCallback;
        _notifyIcon.DoubleClick += (_, _) => _openControllerCallback();
        _notifyIcon.MouseUp += OnNotifyIconMouseUp;
        _notifyIcon.Icon = LoadApplicationIcon();
        _currentIcon = _notifyIcon.Icon;
    }

    public bool IsVisible => _notifyIcon.Visible;

    public void SetVisible(bool visible)
    {
        if (_notifyIcon.Visible == visible)
        {
            return;
        }

        if (visible && _notifyIcon.Icon is null)
        {
            _notifyIcon.Icon = LoadApplicationIcon();
            _currentIcon = _notifyIcon.Icon;
        }

        _notifyIcon.Visible = visible;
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
        _notifyIcon.MouseUp -= OnNotifyIconMouseUp;
        _notifyIcon.Dispose();
        _popupMenuWindow.Dispose();
        _currentIcon?.Dispose();
    }

    private void OnNotifyIconMouseUp(object? sender, MouseEventArgs eventArgs)
    {
        if (!_notifyIcon.Visible)
        {
            return;
        }

        if (eventArgs.Button == MouseButtons.Left)
        {
            _toggleQuickHubCallback();
            return;
        }

        if (eventArgs.Button == MouseButtons.Right)
        {
            ShowNativeContextMenu();
        }
    }

    private void ShowNativeContextMenu()
    {
        var menuHandle = CreatePopupMenu();
        if (menuHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var isListening = _isListeningProvider();
            var openLabel = ResourceStringService.GetString("Tray.Menu.OpenController", "Open Meow Box");
            var toggleLabel = isListening
                ? ResourceStringService.GetString("Tray.Menu.PauseRemapping", "Pause remapping")
                : ResourceStringService.GetString("Tray.Menu.ResumeRemapping", "Resume remapping");
            var exitLabel = ResourceStringService.GetString("Tray.Menu.ExitService", "Exit service");

            _ = AppendMenu(menuHandle, MfString, OpenControllerCommandId, openLabel);
            _ = AppendMenu(menuHandle, MfString, ToggleListeningCommandId, toggleLabel);
            _ = AppendMenu(menuHandle, MfSeparator, 0, null);
            _ = AppendMenu(menuHandle, MfString, ExitServiceCommandId, exitLabel);

            var ownerHandle = _popupMenuWindow.Handle;
            _ = SetForegroundWindow(ownerHandle);

            var cursorPosition = Cursor.Position;
            var selectedCommand = TrackPopupMenuEx(
                menuHandle,
                TpmLeftAlign | TpmBottomAlign | TpmRightButton | TpmReturnCommand,
                cursorPosition.X,
                cursorPosition.Y,
                ownerHandle,
                IntPtr.Zero);

            switch (selectedCommand)
            {
                case OpenControllerCommandId:
                    _openControllerCallback();
                    break;
                case ToggleListeningCommandId:
                    _toggleListeningCallback();
                    break;
                case ExitServiceCommandId:
                    _notifyIcon.Visible = false;
                    _exitServiceCallback();
                    break;
            }

            _ = PostMessage(ownerHandle, WmNull, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            _ = DestroyMenu(menuHandle);
        }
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, nuint uIdNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int TrackPopupMenuEx(
        IntPtr hMenu,
        uint uFlags,
        int x,
        int y,
        IntPtr hWnd,
        IntPtr lptpm);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private sealed class PopupMenuWindow : NativeWindow, IDisposable
    {
        public PopupMenuWindow()
        {
            CreateHandle(new CreateParams());
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }
}
