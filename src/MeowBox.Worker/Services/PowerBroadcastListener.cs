using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MeowBox.Worker.Services;

// Marshal native suspend callbacks onto the same STA as WM_POWERBROADCAST.
internal sealed class PowerBroadcastListener : NativeWindow, IDisposable
{
    private const int WmPowerBroadcast = 0x0218;
    private const int PbtApmResumeSuspend = 0x0007;
    private const int PbtApmPowerStatusChange = 0x000A;
    private const int PbtApmResumeAutomatic = 0x0012;
    private const int PbtApmSuspend = 0x0004;

    private const int PbtPowerSettingChange = 0x8013;
    private const int WmSuspendResume = 0x8001;
    private static readonly Guid SessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private static readonly NotifyCallback Callback = ForwardSuspendResume;
    private readonly IntPtr _resumeRegistration;
    private readonly IntPtr _displayRegistration;
    private readonly Action _onSystemSuspended;
    private readonly Action<bool> _onSystemResumed;
    private readonly Action _onPowerStatusChanged;
    private long _lastResume = -1000;
    private bool _displayOn = true;
    private int _disposed;

    public PowerBroadcastListener(Action<bool> onSystemResumed, Action onPowerStatusChanged, Action onSystemSuspended)
    {
        _onSystemSuspended = onSystemSuspended;
        _onSystemResumed = onSystemResumed ?? throw new ArgumentNullException(nameof(onSystemResumed));
        _onPowerStatusChanged = onPowerStatusChanged ?? throw new ArgumentNullException(nameof(onPowerStatusChanged));

        CreateHandle(new CreateParams
        {
            Caption = "MeowBoxPowerBroadcastListener"
        });

        var recipient = new SubscribeParameters { Callback = Callback, Context = Handle };
        const uint deviceNotifyCallback = 2;
        if (PowerRegisterSuspendResumeNotification(deviceNotifyCallback, ref recipient, out var registration) == 0)
        {
            _resumeRegistration = registration;
        }

        _displayRegistration = RegisterPowerSettingNotification(Handle, in SessionDisplayStatus, 0);
        if (_displayRegistration == IntPtr.Zero)
        {
            _displayRegistration = RegisterPowerSettingNotification(Handle, in ConsoleDisplayState, 0);
        }
    }

    private static uint ForwardSuspendResume(IntPtr window, uint type, IntPtr setting)
    {
        PostMessage(window, WmSuspendResume, (IntPtr)type, IntPtr.Zero);
        return 0;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg is WmPowerBroadcast or WmSuspendResume && Volatile.Read(ref _disposed) == 0)
        {
            var eventType = m.WParam.ToInt32();
            if (eventType == PbtApmSuspend)
            {
                _lastResume = -1000;
                _displayOn = false;
                _onSystemSuspended();
            }
            else if (eventType is PbtApmResumeAutomatic or PbtApmResumeSuspend)
            {
                var now = Environment.TickCount64;
                if (now - _lastResume >= 1000)
                {
                    _lastResume = now;
                    _onSystemResumed(false);
                }
            }
            else if (eventType == PbtPowerSettingChange && m.LParam != IntPtr.Zero &&
                     Marshal.ReadInt32(m.LParam, 16) == sizeof(uint))
            {
                var setting = Marshal.PtrToStructure<Guid>(m.LParam);
                if (setting == SessionDisplayStatus || setting == ConsoleDisplayState)
                {
                    var on = Marshal.ReadInt32(m.LParam, 20) == 1;
                    if (on && !_displayOn)
                    {
                        _onSystemResumed(true);
                    }
                    _displayOn = on;
                }
            }
            else if (eventType == PbtApmPowerStatusChange)
            {
                _onPowerStatusChanged();
            }
        }

        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_resumeRegistration != IntPtr.Zero)
        {
            PowerUnregisterSuspendResumeNotification(_resumeRegistration);
        }

        if (_displayRegistration != IntPtr.Zero)
        {
            UnregisterPowerSettingNotification(_displayRegistration);
        }

        if (Handle != IntPtr.Zero)
        {
            try
            {
                DestroyHandle();
            }
            catch
            {
            }
        }
    }

    private delegate uint NotifyCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct SubscribeParameters
    {
        public NotifyCallback Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags,
        ref SubscribeParameters recipient, out IntPtr registration);

    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registration);

    [DllImport("user32.dll")]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr window, in Guid setting, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnregisterPowerSettingNotification(IntPtr registration);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
}
