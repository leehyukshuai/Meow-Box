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

    internal static bool IsAppsFolderTarget(string target)
    {
        const string prefix = @"shell:AppsFolder\";
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var id = target[prefix.Length..];
        return id.Length is > 0 and <= 128 &&
            System.Text.RegularExpressions.Regex.IsMatch(id,
                @"\A[A-Za-z0-9][A-Za-z0-9_-]*(?:\.[A-Za-z0-9_-]+)*(?:![A-Za-z0-9][A-Za-z0-9-]*(?:\.[A-Za-z0-9-]+)*)?\z",
                System.Text.RegularExpressions.RegexOptions.NonBacktracking);
    }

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

        target = target.Trim();
        if (!string.Equals(verb, "open", StringComparison.OrdinalIgnoreCase) ||
            target.IndexOfAny(['\0', '\r', '\n', '"']) >= 0 || arguments?.Contains('\0') == true ||
            workingDirectory?.Contains('\0') == true ||
            (target.StartsWith("shell:AppsFolder", StringComparison.OrdinalIgnoreCase) &&
             (!IsAppsFolderTarget(target) || !string.IsNullOrWhiteSpace(arguments))))
        {
            errorMessage = "Invalid Shell launch request.";
            return false;
        }

        var shellWindow = GetShellWindow();
        _ = GetWindowThreadProcessId(shellWindow, out var shellPid);
        using var shellProcess = WindowsProcessIdentity.Open(shellPid);
        if (shellWindow == IntPtr.Zero || shellProcess is null || shellProcess.Elevated ||
            !shellProcess.User.Equals(IpcPipeSecurity.ResolveInteractiveUserSid()))
        {
            errorMessage = "No verified standard desktop shell in this session.";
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

            var desktopWindow = new IntPtr(Convert.ToInt64(desktopDispatch.GetType().InvokeMember(
                "HWND", BindingFlags.GetProperty, null, desktopDispatch, null)));
            _ = GetWindowThreadProcessId(desktopWindow, out var desktopPid);
            if (desktopPid != shellPid || shellWindow != GetShellWindow() || !shellProcess.IsAlive)
            {
                errorMessage = "Desktop shell identity changed during launch.";
                return false;
            }

            var effectiveArguments = arguments ?? string.Empty;
            var effectiveWorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? string.Empty
                : workingDirectory.Trim();

            desktopApplication.GetType().InvokeMember(
                "ShellExecute",
                BindingFlags.InvokeMethod,
                null,
                desktopApplication,
                [target, effectiveArguments, effectiveWorkingDirectory, "open", showCommand]);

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

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            Marshal.FinalReleaseComObject(value);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
