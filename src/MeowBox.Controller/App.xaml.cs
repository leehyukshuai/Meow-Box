using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using MeowBox.Controller.Services;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Microsoft.Windows.Globalization;
using Microsoft.Windows.AppLifecycle;

namespace MeowBox.Controller;

public partial class App : Application
{
    private const string SingleInstanceKey = "MeowBox.Controller";
    private static readonly object CrashLogSync = new();
    private static int _crashHandlersRegistered;
    private static bool _pendingWindowActivation;
    private static AppInstance? _currentInstance;

    public static MainWindow? MainWindow { get; private set; }

    public static ThemeService ThemeService { get; } = new();

    public static MeowBoxController Controller { get; private set; } = null!;

    public App()
    {
        RegisterCrashHandlers();
        ApplyStoredLanguagePreference();
        Controller = new MeowBoxController();
        InitializeComponent();
    }

    public static void Restart()
    {
        try
        {
            _ = AppInstance.Restart(string.Empty);
            return;
        }
        catch
        {
            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            {
                Current.Exit();
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
                UseShellExecute = true
            });

            Current.Exit();
        }
    }

    public static void RequestWindowActivation()
    {
        if (MainWindow is null)
        {
            _pendingWindowActivation = true;
            return;
        }

        if (!MainWindow.DispatcherQueue.TryEnqueue(static () => MainWindow?.PresentToFront()))
        {
            MainWindow.PresentToFront();
        }
    }

    private static void ApplyStoredLanguagePreference()
    {
        try
        {
            var storedPreference = new AppConfigService().GetStoredLanguagePreference();
            ApplyLanguagePreference(storedPreference);
        }
        catch
        {
            ApplyLanguagePreference(null);
        }
    }

    private static void ApplyLanguagePreference(string? storedPreference)
    {
        var languageTag = AppLanguageService.ResolveEffectiveLanguageTag(storedPreference);
        AppLanguageService.Apply(storedPreference);
        ApplicationLanguages.PrimaryLanguageOverride = languageTag;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (UnelevatedProcessLauncher.IsCurrentProcessElevated())
        {
            var executablePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(executablePath) &&
                UnelevatedProcessLauncher.TryStart(
                    executablePath,
                    Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
                    out _))
            {
                Environment.Exit(0);
                return;
            }
        }

        if (!RegisterSingleInstance())
        {
            return;
        }

        MainWindow = new MainWindow();
        MainWindow.PresentToFront();
        MainWindow.DispatcherQueue.TryEnqueue(static () =>
        {
            if (App.MainWindow is null)
            {
                return;
            }

            App.Controller.Initialize(App.MainWindow);
            _ = App.Controller.GetInstalledAppsAsync();
            App.MainWindow.PresentToFront();
            if (_pendingWindowActivation)
            {
                _pendingWindowActivation = false;
                App.MainWindow.PresentToFront();
            }
        });
    }

    private static bool RegisterSingleInstance()
    {
        var keyInstance = AppInstance.FindOrRegisterForKey(SingleInstanceKey);
        if (!keyInstance.IsCurrent)
        {
            var activationArguments = AppInstance.GetCurrent().GetActivatedEventArgs();
            _ = RedirectActivationAndExitAsync(keyInstance, activationArguments);
            return false;
        }

        if (!ReferenceEquals(_currentInstance, keyInstance))
        {
            if (_currentInstance is not null)
            {
                _currentInstance.Activated -= OnActivated;
            }

            _currentInstance = keyInstance;
            _currentInstance.Activated += OnActivated;
        }

        return true;
    }

    private static async Task RedirectActivationAndExitAsync(AppInstance keyInstance, AppActivationArguments? activationArguments)
    {
        try
        {
            if (activationArguments is not null)
            {
                await keyInstance.RedirectActivationToAsync(activationArguments);
            }
        }
        finally
        {
            Current.Exit();
        }
    }

    private static void OnActivated(object? sender, AppActivationArguments args)
    {
        RequestWindowActivation();
    }

    private void RegisterCrashHandlers()
    {
        if (Interlocked.Exchange(ref _crashHandlersRegistered, 1) != 0)
        {
            return;
        }

        UnhandledException += OnAppUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private static void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog("Application.UnhandledException", e.Exception, e.Message, isTerminating: null);
    }

    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog(
            "AppDomain.UnhandledException",
            e.ExceptionObject as Exception,
            e.ExceptionObject is Exception ? null : e.ExceptionObject?.ToString(),
            e.IsTerminating);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception, null, isTerminating: false);
    }

    private static void WriteCrashLog(string source, Exception? exception, string? fallbackMessage, bool? isTerminating)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MeowBox");
            Directory.CreateDirectory(directory);
            var logPath = Path.Combine(directory, "crash.log");

            var builder = new StringBuilder();
            builder.AppendLine("========================================");
            builder.Append("Timestamp: ").AppendLine(DateTimeOffset.Now.ToString("O"));
            builder.Append("Source: ").AppendLine(source);
            if (isTerminating.HasValue)
            {
                builder.Append("IsTerminating: ").AppendLine(isTerminating.Value.ToString());
            }

            if (exception is null)
            {
                builder.Append("Message: ").AppendLine(string.IsNullOrWhiteSpace(fallbackMessage) ? "(none)" : fallbackMessage);
            }
            else
            {
                var depth = 0;
                for (var current = exception; current is not null && depth < 16; current = current.InnerException, depth++)
                {
                    var prefix = depth == 0 ? string.Empty : $"[Inner #{depth}] ";
                    builder.Append(prefix).Append("Type: ").AppendLine(current.GetType().FullName);
                    builder.Append(prefix).Append("HResult: 0x").AppendLine(current.HResult.ToString("X8"));
                    builder.Append(prefix).Append("Message: ").AppendLine(current.Message);
                    builder.Append(prefix).AppendLine("StackTrace:");
                    builder.AppendLine(string.IsNullOrWhiteSpace(current.StackTrace) ? "  (no stack trace)" : current.StackTrace);
                }

                if (!string.IsNullOrWhiteSpace(fallbackMessage) &&
                    !string.Equals(fallbackMessage, exception.Message, StringComparison.Ordinal))
                {
                    builder.Append("AdditionalMessage: ").AppendLine(fallbackMessage);
                }
            }

            lock (CrashLogSync)
            {
                File.AppendAllText(logPath, builder.ToString(), new UTF8Encoding(false));
            }
        }
        catch
        {
            // Crash logging must never throw a secondary exception.
        }
    }
}
