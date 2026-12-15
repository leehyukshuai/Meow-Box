using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace MeowBox.Core.Services;

public sealed record UnelevatedLaunchRequest(
    string Target,
    string? Arguments = null,
    string? WorkingDirectory = null,
    string Verb = "open",
    int ShowCommand = 1);

public static class UnelevatedProcessLauncher
{
    private const int DesktopFolderId = 0;
    private const int DesktopShellWindow = 8;
    private const int NeedDispatch = 1;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationInfoClass = 20;

    public static bool IsCurrentProcessElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool TryStart(string executablePath, string? workingDirectory, out string errorMessage)
    {
        return TryStart(
            executablePath,
            arguments: null,
            workingDirectory: workingDirectory,
            verb: "open",
            showCommand: 1,
            out errorMessage);
    }

    public static bool TryStart(UnelevatedLaunchRequest request, out string errorMessage)
    {
        if (request is null)
        {
            errorMessage = "Launch request was not provided.";
            return false;
        }

        return TryStart(
            request.Target,
            request.Arguments,
            request.WorkingDirectory,
            request.Verb,
            request.ShowCommand,
            out errorMessage);
    }

    public static bool TryStart(
        string target,
        string? arguments,
        string? workingDirectory,
        string? verb,
        int showCommand,
        out string errorMessage)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            errorMessage = "Launch target was not provided.";
            return false;
        }

        if (!TryValidateSameSessionUnelevatedShell(out var shellValidationError))
        {
            errorMessage = shellValidationError;
            return false;
        }

        object? shellApplication = null;
        object? shellWindows = null;
        object? desktopDispatch = null;
        object? desktopDocument = null;
        object? desktopApplication = null;

        try
        {
            var shellApplicationType = Type.GetTypeFromProgID("Shell.Application");
            if (shellApplicationType is null)
            {
                errorMessage = "Windows shell is unavailable.";
                return false;
            }

            shellApplication = Activator.CreateInstance(shellApplicationType);
            if (shellApplication is null)
            {
                errorMessage = "Windows shell is unavailable.";
                return false;
            }

            shellWindows = shellApplicationType.InvokeMember(
                "Windows",
                BindingFlags.InvokeMethod,
                null,
                shellApplication,
                null);
            if (shellWindows is null)
            {
                errorMessage = "Windows shell window collection is unavailable.";
                return false;
            }

            object desktopLocation = DesktopFolderId;
            object empty = Type.Missing;
            desktopDispatch = shellWindows.GetType().InvokeMember(
                "FindWindowSW",
                BindingFlags.InvokeMethod,
                null,
                shellWindows,
                [desktopLocation, empty, DesktopShellWindow, 0, NeedDispatch]);
            if (desktopDispatch is null)
            {
                errorMessage = "Windows desktop shell was not found.";
                return false;
            }

            desktopDocument = desktopDispatch.GetType().InvokeMember(
                "Document",
                BindingFlags.GetProperty,
                null,
                desktopDispatch,
                null);
            if (desktopDocument is null)
            {
                errorMessage = "Windows desktop document is unavailable.";
                return false;
            }

            desktopApplication = desktopDocument.GetType().InvokeMember(
                "Application",
                BindingFlags.GetProperty,
                null,
                desktopDocument,
                null);
            if (desktopApplication is null)
            {
                errorMessage = "Windows desktop application shell is unavailable.";
                return false;
            }

            var normalizedTarget = target.Trim();
            var effectiveArguments = arguments ?? string.Empty;
            var effectiveWorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? string.Empty
                : workingDirectory.Trim();
            var effectiveVerb = string.IsNullOrWhiteSpace(verb) ? "open" : verb.Trim();

            desktopApplication.GetType().InvokeMember(
                "ShellExecute",
                BindingFlags.InvokeMethod,
                null,
                desktopApplication,
                [normalizedTarget, effectiveArguments, effectiveWorkingDirectory, effectiveVerb, showCommand]);

            errorMessage = string.Empty;
            return true;
        }
        catch (Exception exception)
        {
            errorMessage = "Failed to start process through Windows desktop shell: " + exception.Message;
            return false;
        }
        finally
        {
            ReleaseComObject(desktopApplication);
            ReleaseComObject(desktopDocument);
            ReleaseComObject(desktopDispatch);
            ReleaseComObject(shellWindows);
            ReleaseComObject(shellApplication);
        }
    }

    internal static bool TryValidateSameSessionUnelevatedShell(out string errorMessage)
    {
        var shellWindow = GetShellWindow();
        if (shellWindow == IntPtr.Zero)
        {
            errorMessage = "Interactive Windows desktop shell is not available.";
            return false;
        }

        _ = GetWindowThreadProcessId(shellWindow, out var shellPid);
        if (shellPid == 0)
        {
            errorMessage = "Could not determine the interactive Windows desktop shell process.";
            return false;
        }

        if (!ProcessIdToSessionId(shellPid, out var shellSessionId))
        {
            errorMessage = "Could not verify the interactive desktop shell session.";
            return false;
        }

        var currentSessionId = unchecked((uint)Process.GetCurrentProcess().SessionId);
        if (shellSessionId != currentSessionId)
        {
            errorMessage = $"Desktop shell session ({shellSessionId}) does not match current session ({currentSessionId}).";
            return false;
        }

        if (!TryIsProcessElevated(shellPid, out var isShellElevated))
        {
            errorMessage = "Could not verify that the interactive desktop shell is running unelevated.";
            return false;
        }

        if (isShellElevated)
        {
            errorMessage = "Interactive desktop shell is elevated; refusing to launch standard user application with elevated rights.";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    internal static bool TryIsProcessElevated(uint processId, out bool isElevated)
    {
        isElevated = false;
        var processHandle = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, processId);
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
                var bufferSize = Marshal.SizeOf<TokenElevation>();
                var buffer = Marshal.AllocHGlobal(bufferSize);
                try
                {
                    if (!GetTokenInformation(tokenHandle, TokenElevationInfoClass, buffer, bufferSize, out _))
                    {
                        return false;
                    }

                    var elevation = Marshal.PtrToStructure<TokenElevation>(buffer);
                    isElevated = elevation.TokenIsElevated != 0;
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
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

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            Marshal.FinalReleaseComObject(value);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation
    {
        public uint TokenIsElevated;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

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
