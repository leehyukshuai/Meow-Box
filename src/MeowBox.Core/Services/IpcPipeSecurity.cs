using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MeowBox.Core.Services;

public static class IpcPipeSecurity
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserInfoClass = 1;
    private const int TokenSessionIdInfoClass = 12;

    public static SecurityIdentifier ResolveInteractiveUserSid()
    {
        if (TryGetSameSessionShellUserSid(out var shellUserSid) && shellUserSid is not null)
        {
            return shellUserSid;
        }

        using var identity = WindowsIdentity.GetCurrent();
        return identity.User
            ?? throw new InvalidOperationException("Unable to resolve the current user security identifier.");
    }

    /// <summary>
    /// Creates a hardened ACL for Worker-hosted pipes (WorkerPipe, TouchpadStream):
    /// elevated server identities (Administrators, LocalSystem) hold server management rights,
    /// while the interactive desktop user client is restricted strictly to ReadWrite (no CreateNewInstance/FullControl).
    /// </summary>
    public static PipeSecurity CreateWorkerPipeSecurity(SecurityIdentifier? interactiveUserSid = null)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.AddAccessRule(new PipeAccessRule(administrators, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(localSystem, PipeAccessRights.FullControl, AccessControlType.Allow));

        var clientSid = interactiveUserSid ?? ResolveInteractiveUserSid();
        if (!clientSid.Equals(administrators) && !clientSid.Equals(localSystem))
        {
            security.AddAccessRule(new PipeAccessRule(clientSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>
    /// Creates a hardened ACL for the Controller-hosted pipe (ControllerPipe):
    /// the interactive Controller user holds server instance rights (ReadWrite | CreateNewInstance),
    /// while elevated Worker clients (Administrators, LocalSystem) are restricted strictly to ReadWrite.
    /// </summary>
    public static PipeSecurity CreateControllerPipeSecurity(SecurityIdentifier? controllerUserSid = null)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var serverSid = controllerUserSid ?? ResolveInteractiveUserSid();
        security.AddAccessRule(new PipeAccessRule(
            serverSid,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));

        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        if (!serverSid.Equals(administrators))
        {
            security.AddAccessRule(new PipeAccessRule(administrators, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }

        var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        if (!serverSid.Equals(localSystem))
        {
            security.AddAccessRule(new PipeAccessRule(localSystem, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }

        return security;
    }

    public static bool ValidateConnectedClient(
        NamedPipeServerStream stream,
        SecurityIdentifier expectedUserSid,
        bool allowSameSessionAdministrators,
        out string failureReason)
    {
        failureReason = string.Empty;

        if (!GetNamedPipeClientProcessId(stream.SafePipeHandle, out var clientPid) || clientPid == 0)
        {
            failureReason = "Could not determine the connected pipe client process ID.";
            return false;
        }

        var currentSessionId = unchecked((uint)Process.GetCurrentProcess().SessionId);
        var pidSessionVerified = false;
        if (ProcessIdToSessionId(clientPid, out var clientPidSessionId))
        {
            if (clientPidSessionId != currentSessionId)
            {
                failureReason = $"Rejected pipe client from session {clientPidSessionId} (expected session {currentSessionId}).";
                return false;
            }

            pidSessionVerified = true;
        }

        SecurityIdentifier? clientUserSid = null;
        uint? tokenSessionId = null;
        var isAdminOrSystem = false;

        try
        {
            stream.RunAsClient(() =>
            {
                using var clientIdentity = WindowsIdentity.GetCurrent(ifImpersonating: true);
                if (clientIdentity is null)
                {
                    return;
                }

                clientUserSid = clientIdentity.User;
                if (TryGetTokenSessionId(clientIdentity.Token, out var sessionId))
                {
                    tokenSessionId = sessionId;
                }

                var principal = new WindowsPrincipal(clientIdentity);
                isAdminOrSystem = principal.IsInRole(WindowsBuiltInRole.Administrator) ||
                    (clientUserSid is not null && clientUserSid.IsWellKnown(WellKnownSidType.LocalSystemSid));
            });
        }
        catch (Exception exception)
        {
            failureReason = "Failed to verify pipe client identity: " + exception.Message;
            return false;
        }

        if (clientUserSid is null)
        {
            failureReason = "Connected pipe client has no resolvable security identifier.";
            return false;
        }

        if (tokenSessionId.HasValue)
        {
            if (tokenSessionId.Value != currentSessionId)
            {
                failureReason = $"Rejected pipe client token session {tokenSessionId.Value} (expected session {currentSessionId}).";
                return false;
            }
        }
        else if (!pidSessionVerified)
        {
            failureReason = "Could not verify connected pipe client logon session.";
            return false;
        }

        var matchesExpectedUser = clientUserSid.Equals(expectedUserSid);
        if (!matchesExpectedUser && !(allowSameSessionAdministrators && isAdminOrSystem))
        {
            failureReason = "Rejected pipe client from an unauthorized user account.";
            return false;
        }

        return true;
    }

    private static bool TryGetSameSessionShellUserSid(out SecurityIdentifier? userSid)
    {
        userSid = null;
        var shellWindow = GetShellWindow();
        if (shellWindow == IntPtr.Zero)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(shellWindow, out var shellPid);
        if (shellPid == 0)
        {
            return false;
        }

        var currentSessionId = unchecked((uint)Process.GetCurrentProcess().SessionId);
        if (!ProcessIdToSessionId(shellPid, out var shellSessionId) || shellSessionId != currentSessionId)
        {
            return false;
        }

        var processHandle = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, shellPid);
        if (processHandle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (!OpenProcessToken(processHandle, TokenQuery, out var tokenHandle) || tokenHandle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return TryGetTokenUserSid(tokenHandle, out userSid);
            }
            finally
            {
                _ = CloseHandle(tokenHandle);
            }
        }
        finally
        {
            _ = CloseHandle(processHandle);
        }
    }

    private static bool TryGetTokenUserSid(IntPtr tokenHandle, out SecurityIdentifier? userSid)
    {
        userSid = null;
        _ = GetTokenInformation(tokenHandle, TokenUserInfoClass, IntPtr.Zero, 0, out var requiredLength);
        if (requiredLength <= 0)
        {
            return false;
        }

        var buffer = Marshal.AllocHGlobal(requiredLength);
        try
        {
            if (!GetTokenInformation(tokenHandle, TokenUserInfoClass, buffer, requiredLength, out _))
            {
                return false;
            }

            var sidPtr = Marshal.ReadIntPtr(buffer);
            if (sidPtr == IntPtr.Zero)
            {
                return false;
            }

            userSid = new SecurityIdentifier(sidPtr);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryGetTokenSessionId(IntPtr tokenHandle, out uint sessionId)
    {
        sessionId = 0;
        var size = sizeof(uint);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(tokenHandle, TokenSessionIdInfoClass, buffer, size, out _))
            {
                return false;
            }

            sessionId = unchecked((uint)Marshal.ReadInt32(buffer));
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
