using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace MeowBox.Core.Services;

public sealed class AutostartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "MeowBoxWorker";
    private const string StartupShortcutFileName = "Meow Box.lnk";
    private const string ScheduledTaskName = "MeowBoxWorker";
    private const string ElevatedRuntimeTaskName = "MeowBoxWorker.Runtime";
    private const string HeadlessArguments = "--headless";
    private const int ErrorFileNotFound = unchecked((int)0x80070002);
    private const int SchedSNotRunning = unchecked((int)0x8004130B);
    private static readonly TimeSpan StartupModeCacheDuration = TimeSpan.FromSeconds(10);

    private readonly object _startupModeCacheLock = new();
    private StartupRegistrationMode? _cachedStartupMode;
    private DateTime _cachedStartupModeUtc;

    public bool IsEnabled()
    {
        return GetStartupMode() != StartupRegistrationMode.Disabled;
    }

    public bool IsPriorityEnabled()
    {
        return GetStartupMode() is StartupRegistrationMode.ScheduledTask or StartupRegistrationMode.RunKey;
    }

    public bool HasMatchingPriorityStartupTask(string workerExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(workerExecutablePath))
        {
            return false;
        }

        var fullWorkerExecutablePath = Path.GetFullPath(workerExecutablePath);
        return TryGetScheduledTaskDefinition(ScheduledTaskName, out var taskDefinition) &&
               string.Equals(taskDefinition.Command, fullWorkerExecutablePath, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(taskDefinition.Arguments?.Trim(), HeadlessArguments, StringComparison.OrdinalIgnoreCase);
    }

    public void SetEnabled(bool enabled, string workerExecutablePath, bool preferPriorityStartup)
    {
        if (!enabled)
        {
            DeleteScheduledTask(workerExecutablePath);
            DeleteStartupShortcut();
            RemoveRunEntry();
            SetCachedStartupMode(StartupRegistrationMode.Disabled);
            return;
        }

        if (string.IsNullOrWhiteSpace(workerExecutablePath))
        {
            throw new ArgumentException("The worker executable path cannot be empty.", nameof(workerExecutablePath));
        }

        var fullWorkerExecutablePath = Path.GetFullPath(workerExecutablePath);
        if (!File.Exists(fullWorkerExecutablePath))
        {
            throw new FileNotFoundException("The worker executable could not be found.", fullWorkerExecutablePath);
        }

        if (preferPriorityStartup)
        {
            RegisterTask(ScheduledTaskName, fullWorkerExecutablePath);
            DeleteStartupShortcut();
            RemoveRunEntry();
            SetCachedStartupMode(StartupRegistrationMode.ScheduledTask);
            return;
        }

        DeleteScheduledTask(fullWorkerExecutablePath);
        CreateStartupShortcut(fullWorkerExecutablePath);
        RemoveRunEntry();
        SetCachedStartupMode(StartupRegistrationMode.StartupShortcut);
    }

    public StartupRegistrationMode GetStartupMode()
    {
        if (TryGetCachedStartupMode(out var cachedStartupMode))
        {
            return cachedStartupMode;
        }

        var startupMode = DetectStartupMode();
        SetCachedStartupMode(startupMode);
        return startupMode;
    }

    public bool HasElevatedRuntimeTask()
    {
        return TryGetScheduledTaskDefinition(ElevatedRuntimeTaskName, out _);
    }

    public void EnsureElevatedRuntimeTask(string workerExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(workerExecutablePath))
        {
            throw new ArgumentException("The worker executable path cannot be empty.", nameof(workerExecutablePath));
        }

        var fullWorkerExecutablePath = Path.GetFullPath(workerExecutablePath);
        if (!File.Exists(fullWorkerExecutablePath))
        {
            throw new FileNotFoundException("The worker executable could not be found.", fullWorkerExecutablePath);
        }

        if (TryGetScheduledTaskDefinition(ElevatedRuntimeTaskName, out var existingTask) &&
            string.Equals(existingTask.Command, fullWorkerExecutablePath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existingTask.Arguments?.Trim(), HeadlessArguments, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        RegisterTask(ElevatedRuntimeTaskName, fullWorkerExecutablePath);
    }

    public void StartElevatedRuntimeTask()
    {
        WithRootFolder(folder =>
        {
            var task = folder.GetTask(ElevatedRuntimeTaskName);
            try
            {
                _ = task.Run(null);
            }
            finally
            {
                Marshal.ReleaseComObject(task);
            }
        });
    }

    public void StopElevatedRuntimeTask() => StopScheduledTask(ElevatedRuntimeTaskName);

    public void StopStartupTask() => StopScheduledTask(ScheduledTaskName);

    private static void StopScheduledTask(string taskName)
    {
        try
        {
            WithRootFolder(folder =>
            {
                var task = folder.GetTask(taskName);
                try
                {
                    task.Stop(0);
                }
                finally
                {
                    Marshal.ReleaseComObject(task);
                }
            });
        }
        catch (Exception ex) when (ex.HResult is ErrorFileNotFound or SchedSNotRunning)
        {
        }
    }

    private static T WithRootFolder<T>(Func<ITaskFolder, T> action)
    {
        var taskServiceType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        var service = (ITaskService)Activator.CreateInstance(taskServiceType)!;
        ITaskFolder? rootFolder = null;
        try
        {
            service.Connect();
            rootFolder = service.GetFolder(@"\");
            return action(rootFolder);
        }
        finally
        {
            if (rootFolder is not null)
            {
                Marshal.ReleaseComObject(rootFolder);
            }

            Marshal.ReleaseComObject(service);
        }
    }

    private static void WithRootFolder(Action<ITaskFolder> action)
    {
        _ = WithRootFolder(folder =>
        {
            action(folder);
            return 0;
        });
    }

    private static string StartupShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), StartupShortcutFileName);

    private StartupRegistrationMode DetectStartupMode()
    {
        if (HasValidScheduledTask())
        {
            return StartupRegistrationMode.ScheduledTask;
        }

        if (HasValidStartupShortcut())
        {
            return StartupRegistrationMode.StartupShortcut;
        }

        return HasValidRunEntry()
            ? StartupRegistrationMode.RunKey
            : StartupRegistrationMode.Disabled;
    }

    private bool TryGetCachedStartupMode(out StartupRegistrationMode startupMode)
    {
        lock (_startupModeCacheLock)
        {
            if (_cachedStartupMode.HasValue && DateTime.UtcNow - _cachedStartupModeUtc <= StartupModeCacheDuration)
            {
                startupMode = _cachedStartupMode.Value;
                return true;
            }
        }

        startupMode = StartupRegistrationMode.Disabled;
        return false;
    }

    private void SetCachedStartupMode(StartupRegistrationMode startupMode)
    {
        lock (_startupModeCacheLock)
        {
            _cachedStartupMode = startupMode;
            _cachedStartupModeUtc = DateTime.UtcNow;
        }
    }

    private static bool HasValidStartupShortcut()
    {
        var shortcutPath = StartupShortcutPath;
        if (!File.Exists(shortcutPath))
        {
            return false;
        }

        return TryResolveShortcutTarget(shortcutPath, out var targetPath) &&
               !string.IsNullOrWhiteSpace(targetPath) &&
               File.Exists(targetPath);
    }

    private static bool HasValidRunEntry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
        return key?.GetValue(EntryName) is string command &&
               !string.IsNullOrWhiteSpace(command) &&
               CommandContainsExistingPath(command);
    }

    private static bool HasValidScheduledTask()
    {
        return TryGetScheduledTaskDefinition(ScheduledTaskName, out var taskDefinition) &&
               !string.IsNullOrWhiteSpace(taskDefinition.Command) &&
               File.Exists(taskDefinition.Command) &&
               string.Equals(taskDefinition.Arguments?.Trim(), HeadlessArguments, StringComparison.OrdinalIgnoreCase);
    }

    private static void CreateStartupShortcut(string workerExecutablePath)
    {
        var shortcutPath = StartupShortcutPath;
        var startupDirectory = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrWhiteSpace(startupDirectory))
        {
            Directory.CreateDirectory(startupDirectory);
        }

        var shellLink = (IShellLinkW)new ShellLink();
        try
        {
            shellLink.SetPath(workerExecutablePath);
            shellLink.SetArguments(HeadlessArguments);
            shellLink.SetWorkingDirectory(Path.GetDirectoryName(workerExecutablePath) ?? AppContext.BaseDirectory);
            shellLink.SetDescription("Starts the Meow Box background service.");
            shellLink.SetIconLocation(workerExecutablePath, 0);

            ((IPersistFile)shellLink).Save(shortcutPath, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shellLink);
        }
    }

    private static void RegisterTask(string taskName, string workerExecutablePath)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User!.Value;
        var triggerXml = taskName == ScheduledTaskName
            ? $"<Triggers><LogonTrigger><UserId>{userSid}</UserId></LogonTrigger></Triggers>"
            : string.Empty;
        var workingDirectory = Path.GetDirectoryName(workerExecutablePath) ?? AppContext.BaseDirectory;
        var xml = $"""
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              {triggerXml}
              <Principals><Principal id="Worker">
                <UserId>{userSid}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel>
              </Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
              </Settings>
              <Actions Context="Worker"><Exec>
                <Command>{SecurityElement.Escape(workerExecutablePath)}</Command><Arguments>{HeadlessArguments}</Arguments>
                <WorkingDirectory>{SecurityElement.Escape(workingDirectory)}</WorkingDirectory>
              </Exec></Actions>
            </Task>
            """;

        try
        {
            const int taskCreateOrUpdate = 6;
            const int taskLogonInteractiveToken = 3;
            WithRootFolder(folder =>
            {
                var registered = folder.RegisterTask(taskName, xml, taskCreateOrUpdate, userSid, null, taskLogonInteractiveToken, null);
                if (registered is not null)
                {
                    Marshal.ReleaseComObject(registered);
                }
            });
        }
        catch (UnauthorizedAccessException) when (!UnelevatedProcessLauncher.IsCurrentProcessElevated())
        {
            Elevate(workerExecutablePath, taskName == ScheduledTaskName ? "--enable-startup" : "--register-runtime");
        }
    }

    private static void Elevate(string workerExecutablePath, string operationArgument)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(workerExecutablePath, operationArgument)
            {
                UseShellExecute = true,
                Verb = "runas"
            }) ?? throw new InvalidOperationException("Could not start the elevated worker.");

            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException("Task Scheduler registration failed.");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Administrator permission was canceled.", ex);
        }
    }

    private static void DeleteStartupShortcut()
    {
        var shortcutPath = StartupShortcutPath;
        if (File.Exists(shortcutPath))
        {
            File.Delete(shortcutPath);
        }
    }

    private static void DeleteScheduledTask(string? workerExecutablePath)
    {
        try
        {
            WithRootFolder(folder => folder.DeleteTask(ScheduledTaskName, 0));
        }
        catch (Exception ex) when (ex.HResult == ErrorFileNotFound)
        {
        }
        catch (UnauthorizedAccessException) when (!UnelevatedProcessLauncher.IsCurrentProcessElevated())
        {
            var candidatePath = !string.IsNullOrWhiteSpace(workerExecutablePath) && File.Exists(workerExecutablePath)
                ? Path.GetFullPath(workerExecutablePath)
                : Path.Combine(AppContext.BaseDirectory, "runtime", "worker", "MeowBox.Worker.exe");
            Elevate(candidatePath, "--disable-startup");
        }
    }

    private static bool TryResolveShortcutTarget(string shortcutPath, out string? targetPath)
    {
        targetPath = null;

        var shellLink = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)shellLink).Load(shortcutPath, 0);

            var builder = new StringBuilder(260);
            shellLink.GetPath(builder, builder.Capacity, IntPtr.Zero, 0);
            targetPath = builder.ToString();
            return !string.IsNullOrWhiteSpace(targetPath);
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FinalReleaseComObject(shellLink);
        }
    }

    private static bool TryGetScheduledTaskDefinition(string taskName, out ScheduledTaskDefinition taskDefinition)
    {
        taskDefinition = default;
        try
        {
            var xmlText = WithRootFolder(folder =>
            {
                var task = folder.GetTask(taskName);
                try
                {
                    return task.Xml;
                }
                finally
                {
                    Marshal.ReleaseComObject(task);
                }
            });

            var xml = XElement.Parse(xmlText);
            var ns = xml.Name.Namespace;
            var action = xml.Element(ns + "Actions")?.Element(ns + "Exec");
            if (action is null ||
                (bool?)xml.Element(ns + "Settings")?.Element(ns + "Enabled") == false ||
                xml.Element(ns + "Principals")?.Element(ns + "Principal")?.Element(ns + "RunLevel")?.Value != "HighestAvailable")
            {
                return false;
            }

            taskDefinition = new ScheduledTaskDefinition(
                action.Element(ns + "Command")?.Value,
                action.Element(ns + "Arguments")?.Value);
            return true;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or FileNotFoundException)
        {
            return false;
        }
    }

    private static void RemoveRunEntry()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
        key?.DeleteValue(EntryName, false);
    }

    private static bool CommandContainsExistingPath(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        string candidatePath;
        if (command[0] == '"')
        {
            var closingQuoteIndex = command.IndexOf('"', 1);
            candidatePath = closingQuoteIndex > 1
                ? command[1..closingQuoteIndex]
                : string.Empty;
        }
        else
        {
            var firstSpaceIndex = command.IndexOf(' ');
            candidatePath = firstSpaceIndex > 0
                ? command[..firstSpaceIndex]
                : command;
        }

        return !string.IsNullOrWhiteSpace(candidatePath) && File.Exists(candidatePath);
    }

    private readonly record struct ScheduledTaskDefinition(string? Command, string? Arguments);

    [ComImport, Guid("2FABA4C7-4DA9-4013-9697-20CC3FD40F85"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ITaskService
    {
        [DispId(4)] void Connect();
        [DispId(1)] ITaskFolder GetFolder(string path);
    }

    [ComImport, Guid("8CFAC062-A080-4C15-9A88-AA7C2AF80DFC"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ITaskFolder
    {
        [DispId(7)] IRegisteredTask GetTask(string name);
        [DispId(9)] void DeleteTask(string name, int flags);
        [DispId(10)] IRegisteredTask RegisterTask(string name, string xml, int flags, object user, object? password, int logon, object? sddl);
    }

    [ComImport, Guid("9C86F320-DEE3-4DD1-B972-A303F26B061E"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IRegisteredTask
    {
        [DispId(5)] object Run(object? parameters);
        [DispId(14)] string Xml { get; }
        [DispId(17)] void Stop(int flags);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}

public enum StartupRegistrationMode
{
    Disabled,
    StartupShortcut,
    ScheduledTask,
    RunKey
}
