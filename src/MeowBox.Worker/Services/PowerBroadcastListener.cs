using System.Windows.Forms;

namespace MeowBox.Worker.Services;

/// <summary>
/// Listens directly to native WM_POWERBROADCAST messages on the Worker STA message loop,
/// capturing both PBT_APMRESUMEAUTOMATIC and PBT_APMRESUMESUSPEND (deduplicated) as well as PBT_APMPOWERSTATUSCHANGE.
/// </summary>
internal sealed class PowerBroadcastListener : NativeWindow, IDisposable
{
    private const int WmPowerBroadcast = 0x0218;
    private const int PbtApmResumeSuspend = 0x0007;
    private const int PbtApmPowerStatusChange = 0x000A;
    private const int PbtApmResumeAutomatic = 0x0012;
    private const int PbtApmSuspend = 0x0004;

    private readonly Action _onSystemSuspended;
    private readonly Action _onSystemResumed;
    private readonly Action _onPowerStatusChanged;
    private bool _resumeHandled;
    private int _disposed;

    public PowerBroadcastListener(Action onSystemResumed, Action onPowerStatusChanged, Action onSystemSuspended)
    {
        _onSystemSuspended = onSystemSuspended;
        _onSystemResumed = onSystemResumed ?? throw new ArgumentNullException(nameof(onSystemResumed));
        _onPowerStatusChanged = onPowerStatusChanged ?? throw new ArgumentNullException(nameof(onPowerStatusChanged));

        CreateHandle(new CreateParams
        {
            Caption = "MeowBoxPowerBroadcastListener"
        });
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmPowerBroadcast && Volatile.Read(ref _disposed) == 0)
        {
            var eventType = m.WParam.ToInt32();
            if (eventType == PbtApmSuspend)
            {
                _resumeHandled = false;
                _onSystemSuspended();
            }
            else if (eventType is PbtApmResumeAutomatic or PbtApmResumeSuspend)
            {
                if (!_resumeHandled)
                {
                    _resumeHandled = true;
                    _onSystemResumed();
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
}
