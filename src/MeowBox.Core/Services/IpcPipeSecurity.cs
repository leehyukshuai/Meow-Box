using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MeowBox.Core.Services;

public static class IpcPipeSecurity
{
    public static SecurityIdentifier ResolveInteractiveUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("No current user SID.");
    }

    public static PipeSecurity CreateWorkerPipeSecurity(SecurityIdentifier? interactiveUserSid = null) =>
        CreateSecurity(interactiveUserSid);

    public static PipeSecurity CreateControllerPipeSecurity(SecurityIdentifier? controllerUserSid = null) =>
        CreateSecurity(controllerUserSid);

    private static PipeSecurity CreateSecurity(SecurityIdentifier? userSid)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(userSid ?? ResolveInteractiveUserSid(),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    internal static WindowsProcessIdentity? VerifyPeer(PipeStream stream, SecurityIdentifier user, bool elevated)
    {
        var pipe = stream.SafePipeHandle;
        var isServer = stream is NamedPipeServerStream;
        bool GetPid(out uint pid) => isServer
            ? GetNamedPipeClientProcessId(pipe, out pid)
            : GetNamedPipeServerProcessId(pipe, out pid);

        if (!GetPid(out var pid))
        {
            return null;
        }

        var peer = WindowsProcessIdentity.Open(pid);
        if (peer is null)
        {
            return null;
        }

        var gotSession = isServer
            ? GetNamedPipeClientSessionId(pipe, out var session)
            : GetNamedPipeServerSessionId(pipe, out session);
        if (gotSession && session == WindowsProcessIdentity.CurrentSession &&
            peer.User.Equals(user) && peer.Elevated == elevated &&
            GetPid(out var confirmedPid) && confirmedPid == pid && peer.IsAlive)
        {
            return peer;
        }

        peer.Dispose();
        return null;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);
}
