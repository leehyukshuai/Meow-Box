using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MeowBox.Core.Services;

// Hold the process handle through the operation so a recycled PID cannot replace the verified peer.
internal sealed class WindowsProcessIdentity(SafeProcessHandle handle, SecurityIdentifier user, bool elevated) : IDisposable
{
    internal static readonly uint CurrentSession = GetCurrentSession();

    public SecurityIdentifier User { get; } = user;
    public bool Elevated { get; } = elevated;
    public bool IsAlive => GetExitCodeProcess(handle, out var code) && code == 259; // STILL_ACTIVE

    private static uint GetCurrentSession()
    {
        using var current = Process.GetCurrentProcess();
        return (uint)current.SessionId;
    }

    public static WindowsProcessIdentity? Open(uint pid)
    {
        const uint queryLimitedInformation = 0x1000;
        const uint tokenQuery = 0x0008;
        const int tokenSessionId = 12, tokenElevation = 20;
        var process = OpenProcess(queryLimitedInformation, false, pid);
        WindowsProcessIdentity? result = null;
        try
        {
            if (process.IsInvalid || !ProcessIdToSessionId(pid, out var session) || session != CurrentSession ||
                !OpenProcessToken(process, tokenQuery, out var token))
            {
                return null;
            }

            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                if (identity.User is not { } sid ||
                    !GetTokenInformation(token, tokenSessionId, out var tokenSession, sizeof(uint), out _) ||
                    tokenSession != session ||
                    !GetTokenInformation(token, tokenElevation, out var elevation, sizeof(uint), out _))
                {
                    return null;
                }

                result = new WindowsProcessIdentity(process, sid, elevation != 0);
                return result;
            }
        }
        finally
        {
            if (result is null)
            {
                process.Dispose();
            }
        }
    }

    public void Dispose() => handle.Dispose();

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint pid, out uint session);

    [DllImport("advapi32.dll")]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass,
        out uint value, int length, out int returned);
}
