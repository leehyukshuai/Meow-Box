using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32;
using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using MeowBox.Worker.Services;

namespace MeowBox.Worker;

internal sealed class WorkerHost : IDisposable
{
    private const int StartupShellReadyTimeoutMs = 15000;
    private const int StartupShellReadyPollMs = 250;
    private const int StartupShellReadySettleMs = 1200;
    private const int ConfigReloadDebounceMs = 150;
    private const int WatcherReloadSuppressMs = 500;
    private readonly Action _exitCallback;
    private readonly SynchronizationContext _syncContext;
    private readonly int _uiThreadId;
    private readonly AppConfigService _configService = new();
    private readonly AutostartService _autostartService = new();
    private readonly NativeActionService _nativeActionService = new();
    private readonly BatteryControlService _batteryControlService = new();
    private readonly NfcTagService _nfcTagService = new();
    private readonly WindowsPowerModeService _windowsPowerModeService = new();
    private readonly ControllerPipeClient _controllerPipeClient = new();
    private readonly WorkerPipeServer _pipeServer;
    private readonly TouchpadInputService _touchpadInputService;
    private readonly TouchpadStreamServer _touchpadStreamServer;
    private readonly TouchpadEdgeSlideService _touchpadEdgeSlideService;
    private readonly PowerBroadcastListener _powerBroadcastListener;
    private readonly BatteryStartupResumeCoordinator _batteryResumeCoordinator;
    private readonly CancellationTokenSource _shellReadyCancellation = new();
    private readonly object _performanceModeSync = new();
    private readonly object _runtimeMappingSync = new();
    private readonly object _reloadDebounceSync = new();

    private CancellationTokenSource? _reloadDebounceCts;
    private long _suppressWatcherReloadUntilTicks;
    private FileSystemWatcher? _configWatcher;
    private WmiEventMonitor? _wmiMonitor;
    private TrayIconService? _trayIconService;
    private TrayQuickHubForm? _quickHubForm;
    private WorkerOsdService? _osdService;
    private AppConfiguration _configuration = AppConfiguration.CreateDefault();
    private IReadOnlyList<KeyDefinitionConfiguration> _runtimeKeys = [];
    private Dictionary<string, KeyActionMappingConfiguration> _runtimeMappingsByKeyId = new(StringComparer.OrdinalIgnoreCase);
    private string _lastEventSummary = "No OEM event received yet.";
    private string? _resolvedControllerPath;
    private string _stateMessage = "Starting worker";
    private volatile bool _interactiveShellReady;
    private volatile bool _manualDcPerformanceOverride;
    private bool? _lastKnownAcPowered;
    private int _batteryAutomationTickInProgress;
    private CancellationTokenSource _batteryRestore;
    private int _lastSyncedBatteryModeOnDcThresholdPercent = int.MinValue;
    private readonly WorkerShutdown _shutdown = new();
    private int _shutdownSignaled;
    private int _exitRequested;
    private int _disposed;

    public WorkerHost(Action exitCallback)
    {
        _exitCallback = exitCallback;
        _syncContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _uiThreadId = Environment.CurrentManagedThreadId;
        _interactiveShellReady = IsInteractiveShellReady();
        if (!_interactiveShellReady)
        {
            _ = MonitorInteractiveShellReadyAsync();
        }

        _batteryResumeCoordinator = new BatteryStartupResumeCoordinator(
            queryHardwareChargeLimit: QueryCurrentHardwareChargeLimitPercent,
            applyHardwareChargeLimit: percent => _batteryControlService.SetChargeLimitPercentFast(percent),
            persistLimit: PersistPreferredChargeLimit);
        _touchpadInputService = new TouchpadInputService();
        _touchpadEdgeSlideService = new TouchpadEdgeSlideService(
            _nativeActionService,
            () => _configuration.Touchpad,
            summary => _lastEventSummary = summary,
            message => _stateMessage = message);
        _touchpadInputService.GestureTriggered += OnTouchpadGestureTriggered;
        _touchpadInputService.EdgeSlideTriggered += OnTouchpadEdgeSlideTriggered;
        _touchpadInputService.StateChanged += OnTouchpadStateChanged;
        _touchpadStreamServer = new TouchpadStreamServer(_touchpadInputService.GetLatestState);
        LoadConfiguration();
        // Observe this boot and capture the initial preference before accepting user commands.
        _batteryRestore = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Running);
        var startupBattery = HandleColdBootStartupBatteryStateAsync(_batteryRestore.Token);
        _pipeServer = new WorkerPipeServer(HandleRequestAsync);
        StartConfigWatcher();
        _powerBroadcastListener = new PowerBroadcastListener(
            onSystemResumed: OnNativeSystemResumed,
            onPowerStatusChanged: OnNativePowerStatusChanged,
            onSystemSuspended: () => _batteryRestore.Cancel());
        _ = NotifyControllerAsync(WorkerNotificationType.Started);
        _ = Task.Run(() => CompleteDeferredStartupAsync(startupBattery));
    }

    private async Task CompleteDeferredStartupAsync(Task startupBattery)
    {
        try
        {
            StartWmiWatcher();
            EnsureAutostartRegistration();
            await startupBattery.ConfigureAwait(false);
            ScheduleBatteryAutomationEvaluation();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _stateMessage = exception.Message;
        }
    }

    private async Task MonitorInteractiveShellReadyAsync()
    {
        try
        {
            await Task.Run(() =>
            {
                if (!WaitForInteractiveShellReady(StartupShellReadyTimeoutMs, _shellReadyCancellation.Token))
                {
                    return;
                }

                MarkInteractiveShellReady();
            }, _shellReadyCancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static bool IsInteractiveShellReady()
    {
        return GetShellWindow() != IntPtr.Zero &&
               FindWindow("Shell_TrayWnd", null) != IntPtr.Zero &&
               GetForegroundWindow() != IntPtr.Zero;
    }


    private static bool WaitForInteractiveShellReady(int timeoutMs, CancellationToken cancellationToken)
    {
        if (IsInteractiveShellReady())
        {
            return true;
        }

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(StartupShellReadyPollMs);
            if (!IsInteractiveShellReady())
            {
                continue;
            }

            Thread.Sleep(StartupShellReadySettleMs);
            return true;
        }

        return false;
    }

    private void MarkInteractiveShellReady()
    {
        if (_interactiveShellReady)
        {
            return;
        }

        _interactiveShellReady = true;
        _syncContext.Post(_ => ApplyTrayIconVisibility(), null);
    }

    private bool EnsureInteractiveShellReadyForUi(int timeoutMs)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        if (_interactiveShellReady)
        {
            return true;
        }

        try
        {
            if (!WaitForInteractiveShellReady(timeoutMs, _shellReadyCancellation.Token))
            {
                return false;
            }
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        MarkInteractiveShellReady();
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdown.BeginStop();
        _powerBroadcastListener.Dispose();
        _batteryRestore.Dispose();
        CancelPendingWatcherReload();
        try
        {
            _shellReadyCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _nativeActionService.ReleaseBrightnessAdjustment();
        _touchpadEdgeSlideService.Dispose();
        _configWatcher?.Dispose();
        _wmiMonitor?.Dispose();
        _pipeServer.Dispose();
        _touchpadInputService.GestureTriggered -= OnTouchpadGestureTriggered;
        _touchpadInputService.EdgeSlideTriggered -= OnTouchpadEdgeSlideTriggered;
        _touchpadInputService.StateChanged -= OnTouchpadStateChanged;
        _touchpadStreamServer.Dispose();
        _touchpadInputService.Dispose();
        _quickHubForm?.Dispose();
        _trayIconService?.Dispose();
        _osdService?.Dispose();
        _shellReadyCancellation.Dispose();
    }

    private Task<WorkerRequestResult> HandleRequestAsync(WorkerRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_shutdown.TryAccept(request.Command))
        {
            return Task.FromResult(new WorkerRequestResult(new WorkerResponse { Success = false, Error = "Worker is stopping." }));
        }

        return request.Command switch
        {
            WorkerCommandType.GetStatus => Task.FromResult(new WorkerRequestResult(new WorkerResponse
            {
                Success = true,
                Status = BuildStatus()
            })),
            WorkerCommandType.GetBatteryControlState => Task.FromResult(new WorkerRequestResult(new WorkerResponse
            {
                Success = true,
                Battery = DecorateBatteryState(_batteryControlService.QueryState()),
                Status = BuildStatus()
            })),
            WorkerCommandType.SetPerformanceMode => Task.FromResult(new WorkerRequestResult(SetPerformanceMode(request))),
            WorkerCommandType.SetChargeLimit => Task.FromResult(new WorkerRequestResult(SetChargeLimit(request))),
            WorkerCommandType.PreviewOsd => Task.FromResult(new WorkerRequestResult(PreviewOsd(request))),
            WorkerCommandType.ShowQuickHub => Task.FromResult(new WorkerRequestResult(ShowQuickHubCommand())),
            WorkerCommandType.HideQuickHub => Task.FromResult(new WorkerRequestResult(HideQuickHubCommand())),
            WorkerCommandType.GetNfcStatus => Task.Run(() => new WorkerRequestResult(GetNfcStatusCommand())),
            WorkerCommandType.ReadNfcTag => Task.Run(() => new WorkerRequestResult(ReadNfcTagCommand())),
            WorkerCommandType.WriteNfcNdef => Task.Run(() => new WorkerRequestResult(WriteNfcNdefCommand(request))),
            WorkerCommandType.RestoreNfcImage => Task.Run(() => new WorkerRequestResult(RestoreNfcImageCommand(request))),
            WorkerCommandType.ReloadConfig => Task.FromResult(new WorkerRequestResult(ReloadConfig())),
            WorkerCommandType.AnnounceState => Task.FromResult(new WorkerRequestResult(AnnounceState())),
            WorkerCommandType.StopWorker => Task.FromResult(StopWorker()),
            _ => Task.FromResult(new WorkerRequestResult(new WorkerResponse
            {
                Success = false,
                Error = "Unknown worker command."
            }))
        };
    }

    private void OnNativePowerStatusChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var isAcPowered = _windowsPowerModeService.IsAcPowered();
        if (_lastKnownAcPowered != isAcPowered)
        {
            _lastKnownAcPowered = isAcPowered;
            _manualDcPerformanceOverride = false;
        }

        ScheduleBatteryAutomationEvaluation();
        RefreshTrayAndQuickHubUi();
    }

    private void OnNativeSystemResumed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _batteryRestore.Cancel();
        _batteryRestore.Dispose();
        _batteryRestore = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Running);
        var token = _batteryRestore.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await HandleSystemResumeBatteryStateAsync(token).ConfigureAwait(false);
                ScheduleBatteryAutomationEvaluation();
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        });
    }

    private WorkerResponse ReloadConfig()
    {
        Interlocked.Exchange(ref _suppressWatcherReloadUntilTicks, DateTime.UtcNow.AddMilliseconds(WatcherReloadSuppressMs).Ticks);
        CancelPendingWatcherReload();
        LoadConfiguration();
        ScheduleBatteryAutomationEvaluation();
        return new WorkerResponse
        {
            Success = true,
            Status = BuildStatus()
        };
    }

    public void OnApplicationExit()
    {
        _shutdown.BeginStop();
        if (Interlocked.Exchange(ref _shutdownSignaled, 1) != 0)
        {
            return;
        }

        // Never synchronously block the STA exit path with .GetResult(); fire a bounded async notification.
        _ = NotifyControllerAsync(WorkerNotificationType.Stopped, timeoutMs: 250);
    }

    private WorkerResponse SetPerformanceMode(WorkerRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PerformanceModeKey))
        {
            return new WorkerResponse
            {
                Success = false,
                Error = "Performance mode was not provided.",
                Status = BuildStatus()
            };
        }

        BatteryControlState batteryState;
        ActionExecutionOsd? actionOsd;
        (batteryState, actionOsd) = ApplyPerformanceMode(request.PerformanceModeKey);

        if (actionOsd is not null)
        {
            ShowActionOsd(actionOsd);
        }

        _ = Task.Run(RefreshBatteryStateAfterMutationAsync);

        return new WorkerResponse
        {
            Success = true,
            Battery = batteryState,
            Status = BuildStatus()
        };
    }

    private WorkerResponse SetChargeLimit(WorkerRequest request)
    {
        if (request.ChargeLimitPercent is null)
        {
            return new WorkerResponse
            {
                Success = false,
                Error = "Charge limit was not provided.",
                Status = BuildStatus()
            };
        }

        _batteryResumeCoordinator.ApplyManualChargeLimit(request.ChargeLimitPercent.Value);
        var batteryState = GetEffectiveBatteryState();
        _ = Task.Run(RefreshBatteryStateAfterMutationAsync);

        return new WorkerResponse
        {
            Success = true,
            Battery = batteryState,
            Status = BuildStatus()
        };
    }

    private WorkerResponse PreviewOsd(WorkerRequest request)
    {
        var current = _configuration.Preferences.Osd;
        var effectiveDisplayMode = request.OsdDisplayMode switch
        {
            OsdDisplayMode.IconOnly => OsdDisplayMode.IconOnly,
            OsdDisplayMode.TextOnly => OsdDisplayMode.TextOnly,
            OsdDisplayMode.IconAndText => OsdDisplayMode.IconAndText,
            _ => current.DisplayMode
        };

        var previewPreferences = new OsdPreferences
        {
            ShowCapsLock = current.ShowCapsLock,
            DisplayMode = effectiveDisplayMode,
            DurationMs = OsdPreferences.NormalizeDuration(request.OsdDurationMs ?? current.DurationMs),
            BackgroundOpacityPercent = OsdPreferences.NormalizeOpacity(request.OsdBackgroundOpacityPercent ?? current.BackgroundOpacityPercent),
            SizePercent = OsdPreferences.NormalizeSize(request.OsdSizePercent ?? current.SizePercent)
        };

        var assetKey = string.IsNullOrWhiteSpace(request.PreviewAssetKey)
            ? BuiltInOsdAsset.PerformanceSmart
            : request.PreviewAssetKey.Trim();
        var title = string.IsNullOrWhiteSpace(request.PreviewLabel)
            ? BatteryControlCatalog.GetPerformanceModeLabel(BatteryControlCatalog.Smart)
            : request.PreviewLabel.Trim();

        ShowOsd(title, new IconConfiguration { Path = assetKey }, previewPreferences, _configuration.Theme);
        return new WorkerResponse
        {
            Success = true
        };
    }

    private WorkerResponse ShowQuickHubCommand()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _syncContext.Post(_ => ShowQuickHub(), null);
        }

        return new WorkerResponse
        {
            Success = true,
            Status = BuildStatus()
        };
    }

    private WorkerResponse HideQuickHubCommand()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _syncContext.Post(_ => _quickHubForm?.HideHub(recordDeactivate: false), null);
        }

        return new WorkerResponse
        {
            Success = true,
            Status = BuildStatus()
        };
    }

    private WorkerRequestResult StopWorker()
    {
        return new WorkerRequestResult(
            new WorkerResponse { Success = true },
            AfterResponseSent: RequestOrderlyExit,
            OnResponseFailed: () =>
            {
                _stateMessage = "Stop acknowledgement could not be delivered.";
                RequestOrderlyExit();
            });
    }

    private void RequestOrderlyExit()
    {
        _shutdown.BeginStop();
        if (Interlocked.Exchange(ref _exitRequested, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (Interlocked.Exchange(ref _shutdownSignaled, 1) == 0)
                {
                    await NotifyControllerAsync(WorkerNotificationType.Stopped, timeoutMs: 250).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                _syncContext.Post(_ => _exitCallback(), null);
            }
        });
    }

    private WorkerResponse AnnounceState()
    {
        _ = NotifyControllerAsync(WorkerNotificationType.Started);
        return new WorkerResponse
        {
            Success = true,
            Status = BuildStatus()
        };
    }

    private WorkerResponse GetNfcStatusCommand()
    {
        try
        {
            return new WorkerResponse
            {
                Success = true,
                NfcStatus = _nfcTagService.GetStatus()
            };
        }
        catch (Exception exception)
        {
            return new WorkerResponse
            {
                Success = false,
                Error = exception.Message
            };
        }
    }

    private WorkerResponse ReadNfcTagCommand()
    {
        try
        {
            return new WorkerResponse
            {
                Success = true,
                NfcRead = _nfcTagService.ReadTag()
            };
        }
        catch (Exception exception)
        {
            return new WorkerResponse
            {
                Success = false,
                Error = exception.Message
            };
        }
    }

    private WorkerResponse WriteNfcNdefCommand(WorkerRequest request)
    {
        try
        {
            var kind = string.IsNullOrWhiteSpace(request.NfcRecordKind)
                ? NfcRecordKind.Text
                : request.NfcRecordKind;
            var result = _nfcTagService.WriteNdef(kind, request.NfcPayloadText ?? string.Empty, request.NfcLanguage);
            return new WorkerResponse
            {
                Success = true,
                NfcWrite = result
            };
        }
        catch (Exception exception)
        {
            return new WorkerResponse
            {
                Success = false,
                Error = exception.Message
            };
        }
    }

    private WorkerResponse RestoreNfcImageCommand(WorkerRequest request)
    {
        try
        {
            NfcWriteResult result;
            if (request.NfcRestoreFactory)
            {
                result = _nfcTagService.RestoreFactoryBackup();
            }
            else
            {
                if (string.IsNullOrWhiteSpace(request.NfcImageBase64))
                {
                    throw new ArgumentException("NFC image payload cannot be empty.");
                }

                var image = Convert.FromBase64String(request.NfcImageBase64);
                result = _nfcTagService.RestoreImage(image);
            }

            return new WorkerResponse
            {
                Success = true,
                NfcWrite = result
            };
        }
        catch (Exception exception)
        {
            return new WorkerResponse
            {
                Success = false,
                Error = exception.Message
            };
        }
    }

    private void LoadConfiguration()
    {
        if (Environment.CurrentManagedThreadId != _uiThreadId)
        {
            Exception? capturedException = null;
            _syncContext.Send(_ =>
            {
                try
                {
                    LoadConfiguration();
                }
                catch (Exception exception)
                {
                    capturedException = exception;
                }
            }, null);

            if (capturedException is not null)
            {
                ExceptionDispatchInfo.Capture(capturedException).Throw();
            }

            return;
        }

        var version = _batteryResumeCoordinator.ChargeLimitMutationVersion;
        if (!_configService.TryLoad(out var reloaded, out var loadError) || reloaded is null)
        {
            _stateMessage = "Retained previous configuration after read error: " + (loadError?.Message ?? "I/O error");
            return;
        }

        _configuration = reloaded;
        _batteryResumeCoordinator.SyncConfiguredChargeLimit(_configuration.Preferences.PreferredChargeLimitPercent, version);
        AppLanguageService.Apply(_configuration.Preferences.Language);
        SyncWindowsBatterySaverThresholdPreference();
        RebuildRuntimeMappings();
        _nativeActionService.ReleaseBrightnessAdjustment();
        _touchpadInputService.UpdateConfiguration(_configuration.Touchpad);
        _touchpadStreamServer.Broadcast(_touchpadInputService.GetLatestState());
        ApplyTrayIconVisibility();
        _stateMessage = "Configuration loaded.";
        _touchpadEdgeSlideService.PrewarmIfNeeded(
            ResolveEdgeSlideTarget(TouchpadEdgeSlideSide.Left) != TouchpadEdgeSlideService.TouchpadEdgeSlideTarget.None ||
            ResolveEdgeSlideTarget(TouchpadEdgeSlideSide.Right) != TouchpadEdgeSlideService.TouchpadEdgeSlideTarget.None);
    }

    private void SyncWindowsBatterySaverThresholdPreference()
    {
        var batteryModeOnDcThresholdPercent = BatteryControlCatalog.NormalizeBatteryModeOnDcThresholdPercent(
            _configuration.Preferences.SwitchToBatteryModeOnDcThresholdPercent);
        if (batteryModeOnDcThresholdPercent == _lastSyncedBatteryModeOnDcThresholdPercent)
        {
            return;
        }

        try
        {
            _windowsPowerModeService.SetEnergySaverBatteryThresholdPercent(batteryModeOnDcThresholdPercent);
            _lastSyncedBatteryModeOnDcThresholdPercent = batteryModeOnDcThresholdPercent;
        }
        catch (Exception exception)
        {
            _stateMessage = "Could not sync the Windows Energy Saver threshold: " + exception.Message;
        }
    }

    private void RebuildRuntimeMappings()
    {
        var runtimeKeys = _configuration.Keys
            .Select(CloneKeyDefinition)
            .Concat(SupportedDeviceConfiguration.CreateBuiltInRuntimeKeys())
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        var runtimeMappings = _configuration.Mappings
            .Select(CloneMapping)
            .Concat(SupportedDeviceConfiguration.CreateBuiltInRuntimeMappings())
            .Where(item => !string.IsNullOrWhiteSpace(item.KeyId))
            .GroupBy(item => item.KeyId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        lock (_runtimeMappingSync)
        {
            _runtimeKeys = runtimeKeys;
            _runtimeMappingsByKeyId = runtimeMappings;
        }
    }

    private int? QueryCurrentHardwareChargeLimitPercent()
    {
        try
        {
            var state = _batteryControlService.QueryState();
            return state.Supported
                ? BatteryControlCatalog.NormalizeChargeLimitPercent(state.ChargeLimitPercent)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task HandleColdBootStartupBatteryStateAsync(CancellationToken cancellationToken)
    {
        if (_batteryResumeCoordinator.ChargeLimitMutationVersion == 0 || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var restoreCycleModeKey = BatteryControlCatalog.GetDefaultPerformanceModeCycleKey(
            _configuration.Preferences.PerformanceModeCycleKeys);
        var resetChargeLimitToFullOnStartup = _configuration.Preferences.ResetChargeLimitToFullOnStartup;

        try
        {
            _ = await _batteryResumeCoordinator.HandleColdBootStartupAsync(
                resetChargeLimitToFullOnStartup,
                cancellationToken).ConfigureAwait(false);

            await Task.Run(() => RestoreDefaultPerformanceModeIfNotBatterySaver(restoreCycleModeKey), cancellationToken).ConfigureAwait(false);
            await Task.Delay(900, cancellationToken).ConfigureAwait(false);
            await Task.Run(() => DecorateBatteryState(_batteryControlService.QueryState()), cancellationToken).ConfigureAwait(false);
            await NotifyControllerAsync(WorkerNotificationType.Started).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private async Task HandleSystemResumeBatteryStateAsync(CancellationToken cancellationToken)
    {
        if (_batteryResumeCoordinator.ChargeLimitMutationVersion == 0 || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var restoreCycleModeKey = BatteryControlCatalog.GetDefaultPerformanceModeCycleKey(
            _configuration.Preferences.PerformanceModeCycleKeys);

        try
        {
            // Sleep/hibernate resume NEVER triggers the cold-boot 100% full-charge reset.
            _ = await _batteryResumeCoordinator.HandleSystemResumeAsync(cancellationToken).ConfigureAwait(false);
            await Task.Run(() => RestoreDefaultPerformanceModeIfNotBatterySaver(restoreCycleModeKey), cancellationToken).ConfigureAwait(false);
            await Task.Delay(900, cancellationToken).ConfigureAwait(false);
            await Task.Run(() => DecorateBatteryState(_batteryControlService.QueryState()), cancellationToken).ConfigureAwait(false);
            await NotifyControllerAsync(WorkerNotificationType.Started).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void RestoreDefaultPerformanceModeIfNotBatterySaver(string restoreCycleModeKey)
    {
        var currentState = DecorateBatteryState(_batteryControlService.QueryState());
        var batterySaverAlreadyActive =
            string.Equals(
                BatteryControlCatalog.NormalizePerformanceModeKey(currentState.PerformanceModeKey),
                BatteryControlCatalog.Battery,
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(currentState.SelectedPerformanceModeKey),
                BatteryControlCatalog.Battery,
                StringComparison.OrdinalIgnoreCase);

        if (!batterySaverAlreadyActive)
        {
            lock (_performanceModeSync)
            {
                ApplyPerformanceMode(restoreCycleModeKey, persistPreference: false);
            }
        }
    }

    private void StartConfigWatcher()
    {
        Directory.CreateDirectory(_configService.ConfigDirectory);
        _configWatcher = new FileSystemWatcher(_configService.ConfigDirectory, Path.GetFileName(_configService.ConfigPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };

        _configWatcher.Changed += (_, _) => ReloadFromDiskDebounced();
        _configWatcher.Created += (_, _) => ReloadFromDiskDebounced();
        _configWatcher.Renamed += (_, _) => ReloadFromDiskDebounced();
        _configWatcher.EnableRaisingEvents = true;
    }

    private void CancelPendingWatcherReload()
    {
        CancellationTokenSource? cts;
        lock (_reloadDebounceSync)
        {
            cts = _reloadDebounceCts;
            _reloadDebounceCts = null;
        }

        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ReloadFromDiskDebounced()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        CancellationTokenSource? previous;
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        lock (_reloadDebounceSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                cts.Dispose();
                return;
            }

            previous = _reloadDebounceCts;
            _reloadDebounceCts = cts;
        }

        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _ = ReloadFromDiskAfterDelayAsync(cts, token);
    }

    private async Task ReloadFromDiskAfterDelayAsync(CancellationTokenSource cts, CancellationToken token)
    {
        try
        {
            await Task.Delay(ConfigReloadDebounceMs, token);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _suppressWatcherReloadUntilTicks))
            {
                return;
            }

            LoadConfiguration();
            ScheduleBatteryAutomationEvaluation();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            lock (_reloadDebounceSync)
            {
                if (ReferenceEquals(_reloadDebounceCts, cts))
                {
                    _reloadDebounceCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private void StartWmiWatcher()
    {
        _wmiMonitor?.Dispose();
        _wmiMonitor = new WmiEventMonitor(OnInputEvent, status => _stateMessage = status);
        var started = _wmiMonitor.Start();
        _stateMessage = started.Count > 0
            ? "Watching " + string.Join(", ", started)
            : "No OEM WMI class could be subscribed.";
    }

    private void ScheduleBatteryAutomationEvaluation()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = Task.Run(RunBatteryAutomationEvaluation);
    }

    private void RunBatteryAutomationEvaluation()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Interlocked.Exchange(ref _batteryAutomationTickInProgress, 1) != 0)
        {
            return;
        }

        try
        {
            EvaluateBatteryAutomation();
        }
        catch
        {
        }
        finally
        {
            Volatile.Write(ref _batteryAutomationTickInProgress, 0);
        }
    }

    private void OnInputEvent(InputEvent inputEvent)
    {
        _lastEventSummary = BuildEventSummary(inputEvent);

        if (!_configuration.Preferences.IsListening)
        {
            return;
        }

        IReadOnlyList<KeyDefinitionConfiguration> runtimeKeys;
        Dictionary<string, KeyActionMappingConfiguration> runtimeMappingsByKeyId;
        lock (_runtimeMappingSync)
        {
            runtimeKeys = _runtimeKeys;
            runtimeMappingsByKeyId = _runtimeMappingsByKeyId;
        }

        var matchedKey = runtimeKeys.FirstOrDefault(item => item.Trigger.IsMatch(inputEvent));
        if (matchedKey is null)
        {
            return;
        }

        runtimeMappingsByKeyId.TryGetValue(matchedKey.Id, out var mapping);

        if (mapping is not null && mapping.Enabled)
        {
            if (ShouldExecuteOnBackgroundThread(mapping))
            {
                _ = Task.Run(() => ExecuteMapping(mapping, inputEvent));
                return;
            }

            ExecuteMapping(mapping, inputEvent);
        }
    }

    private void ExecuteMapping(KeyActionMappingConfiguration mapping, InputEvent inputEvent)
    {
        try
        {
            var actionOsd = ExecuteAction(mapping.Action, inputEvent);
            if (actionOsd is not null)
            {
                ShowActionOsd(actionOsd);
            }
        }
        catch (Exception exception)
        {
            _stateMessage = exception.Message;
        }
    }

    private void OnTouchpadGestureTriggered(object? sender, TouchpadGestureTriggerEventArgs e)
    {
        if (!_configuration.Preferences.IsListening || !_configuration.Touchpad.Enabled)
        {
            return;
        }

        var action = ResolveTouchpadAction(e);
        if (action is null || string.IsNullOrWhiteSpace(action.Type))
        {
            return;
        }

        try
        {
            var actionOsd = ExecuteAction(action, inputEvent: null);
            if (actionOsd is not null)
            {
                ShowActionOsd(actionOsd);
            }

            _lastEventSummary = BuildTouchpadGestureSummary(e);
        }
        catch (Exception exception)
        {
            _stateMessage = exception.Message;
        }
    }

    private void OnTouchpadStateChanged(object? sender, TouchpadLiveStateSnapshot state)
    {
        _touchpadStreamServer.Broadcast(state);
    }

    private void OnTouchpadEdgeSlideTriggered(object? sender, TouchpadEdgeSlideEventArgs e)
    {
        if (!_configuration.Preferences.IsListening)
        {
            return;
        }

        var target = ResolveEdgeSlideTarget(e.Side);
        if (target == TouchpadEdgeSlideService.TouchpadEdgeSlideTarget.None)
        {
            return;
        }

        var signedSteps = e.Direction == TouchpadEdgeSlideDirection.Up ? e.Steps : -e.Steps;
        _touchpadEdgeSlideService.Queue(target, signedSteps, BuildTouchpadEdgeSlideSummary(e, target));
    }

    private static bool ShouldExecuteOnBackgroundThread(KeyActionMappingConfiguration mapping)
    {
        return string.Equals(mapping.Action?.Type, HotkeyActionType.CyclePerformanceMode, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(mapping.Action?.Type, HotkeyActionType.ToggleTouchscreen, StringComparison.OrdinalIgnoreCase);
    }

    private ActionExecutionOsd? ExecuteAction(ActionDefinitionConfiguration action, InputEvent? inputEvent)
    {
        switch (action.Type)
        {
            case HotkeyActionType.None:
                return null;
            case HotkeyActionType.CyclePerformanceMode:
                return ExecuteCyclePerformanceModeAction();
            case HotkeyActionType.ShowFnLockOsd:
            case HotkeyActionType.ShowKeyboardBacklightOsd:
                return ResolveBuiltInActionOsd(action.Type, inputEvent?.ReportHex);
            case HotkeyActionType.ShowCapsLockOsd:
                return _configuration.Preferences.Osd.ShowCapsLock
                    ? ResolveBuiltInActionOsd(action.Type, inputEvent?.ReportHex)
                    : null;
            case HotkeyActionType.SendStandardKey:
                _nativeActionService.SendConfiguredKeyChord(action.KeyChord);
                return null;
            case HotkeyActionType.OpenSettings:
                _nativeActionService.OpenSettings();
                return null;
            case HotkeyActionType.OpenProjection:
                _nativeActionService.OpenProjection();
                return null;
            case HotkeyActionType.ToggleTouchpad:
                return ExecuteToggleTouchpadAction();
            case HotkeyActionType.ToggleTouchscreen:
                return ExecuteToggleTouchscreenAction();
            case HotkeyActionType.MicrophoneMuteOn:
                AudioEndpointController.SetCaptureMute(true);
                return ResolveBuiltInActionOsd(action.Type);
            case HotkeyActionType.MicrophoneMuteOff:
                AudioEndpointController.SetCaptureMute(false);
                return ResolveBuiltInActionOsd(action.Type);
            case HotkeyActionType.VolumeUp:
                _nativeActionService.VolumeUp();
                return null;
            case HotkeyActionType.VolumeDown:
                _nativeActionService.VolumeDown();
                return null;
            case HotkeyActionType.VolumeMute:
                _nativeActionService.VolumeMute();
                return null;
            case HotkeyActionType.MediaPrevious:
                _nativeActionService.MediaPrevious();
                return null;
            case HotkeyActionType.MediaNext:
                _nativeActionService.MediaNext();
                return null;
            case HotkeyActionType.MediaPlayPause:
                _nativeActionService.MediaPlayPause();
                return null;
            case HotkeyActionType.BrightnessUp:
                _nativeActionService.BrightnessUp();
                return null;
            case HotkeyActionType.BrightnessDown:
                _nativeActionService.BrightnessDown();
                return null;
            case HotkeyActionType.ToggleAirplaneMode:
                _ = _nativeActionService.ToggleAirplaneModeAsync();
                return null;
            case HotkeyActionType.LockWindows:
                _nativeActionService.LockWindows();
                return null;
            case HotkeyActionType.Screenshot:
                _nativeActionService.Screenshot();
                return null;
            case HotkeyActionType.OpenCalculator:
                _nativeActionService.OpenCalculator();
                return null;
            case HotkeyActionType.OpenApplication:
                _nativeActionService.LaunchConfiguredTarget(action.Target ?? string.Empty, action.Arguments);
                return null;
            default:
                return null;
        }
    }

    private ActionExecutionOsd? ExecuteCyclePerformanceModeAction()
    {
        var state = GetEffectiveBatteryState();
        if (!state.Supported)
        {
            throw new InvalidOperationException(ResourceStringService.GetString("Worker.DeviceNotSupported", "The device does not expose the performance mode controls."));
        }

        if (string.Equals(
            BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(state.SelectedPerformanceModeKey),
            BatteryControlCatalog.Battery,
            StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var nextCycleModeKey = BatteryControlCatalog.GetNextCyclePerformanceModeKey(
            state.PerformanceModeKey,
            state.SelectedPerformanceModeKey,
            state.IsAcPowered,
            _configuration.Preferences.PerformanceModeCycleKeys);
        var (_, actionOsd) = ApplyPerformanceMode(nextCycleModeKey);
        NotifyControllerAboutBatteryMutation();
        return actionOsd ?? throw new InvalidOperationException("Performance mode OSD could not be resolved.");
    }

    private void EvaluateBatteryAutomation()
    {
        var state = GetEffectiveBatteryState();
        if (!state.Supported)
        {
            return;
        }

        var targetModeKey = ResolveAutomaticPerformanceModeSelection(state);
        if (string.IsNullOrWhiteSpace(targetModeKey))
        {
            return;
        }

        var shouldShowOsd = ShouldShowAutomaticPerformanceModeOsd(state, targetModeKey);
        var (_, actionOsd) = ApplyPerformanceMode(targetModeKey, persistPreference: false);
        if (shouldShowOsd && actionOsd is not null)
        {
            ShowActionOsd(actionOsd);
        }

        NotifyControllerAboutBatteryMutation();
    }

    private string? ResolveAutomaticPerformanceModeSelection(BatteryControlState state)
    {
        var normalizedRawModeKey = BatteryControlCatalog.NormalizePerformanceModeKey(state.PerformanceModeKey);
        var normalizedSelectedModeKey = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(state.SelectedPerformanceModeKey);
        var batteryModeOnDcThresholdPercent = BatteryControlCatalog.NormalizeBatteryModeOnDcThresholdPercent(
            _configuration.Preferences.SwitchToBatteryModeOnDcThresholdPercent);
        var shouldUseBatteryModeOnDc = ShouldAutoSwitchOnBattery(state.BatteryLevelPercent, batteryModeOnDcThresholdPercent);
        var exitBatteryModeOnAcThresholdPercent = BatteryControlCatalog.AutoSwitchAlwaysThreshold;
        var startupCycleModeKey = BatteryControlCatalog.GetDefaultPerformanceModeCycleKey(
            _configuration.Preferences.PerformanceModeCycleKeys);

        if (!state.IsAcPowered &&
            !_manualDcPerformanceOverride &&
            shouldUseBatteryModeOnDc &&
            !string.Equals(normalizedSelectedModeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase))
        {
            return BatteryControlCatalog.Battery;
        }

        if (!state.IsAcPowered &&
            !shouldUseBatteryModeOnDc &&
            string.Equals(normalizedSelectedModeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase))
        {
            return startupCycleModeKey;
        }

        if (state.IsAcPowered &&
            ShouldAutoSwitchOnAc(state.BatteryLevelPercent, exitBatteryModeOnAcThresholdPercent) &&
            string.Equals(normalizedSelectedModeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase))
        {
            return startupCycleModeKey;
        }

        if (!state.IsAcPowered &&
            string.Equals(normalizedRawModeKey, BatteryControlCatalog.Beast, StringComparison.OrdinalIgnoreCase))
        {
            return BatteryControlCatalog.Extreme;
        }

        if (state.IsAcPowered &&
            string.Equals(normalizedRawModeKey, BatteryControlCatalog.Turbo, StringComparison.OrdinalIgnoreCase))
        {
            return BatteryControlCatalog.Extreme;
        }

        return null;
    }

    private static bool ShouldAutoSwitchOnBattery(int batteryLevelPercent, int thresholdPercent)
    {
        if (thresholdPercent == BatteryControlCatalog.AutoSwitchNeverThreshold)
        {
            return false;
        }

        if (thresholdPercent == BatteryControlCatalog.AutoSwitchAlwaysThreshold)
        {
            return true;
        }

        return batteryLevelPercent >= 0 && batteryLevelPercent <= thresholdPercent;
    }

    private static bool ShouldAutoSwitchOnAc(int batteryLevelPercent, int thresholdPercent)
    {
        if (thresholdPercent == BatteryControlCatalog.AutoSwitchNeverThreshold)
        {
            return false;
        }

        if (thresholdPercent == BatteryControlCatalog.AutoSwitchAlwaysThreshold)
        {
            return true;
        }

        return batteryLevelPercent >= 0 && batteryLevelPercent >= thresholdPercent;
    }

    private static bool ShouldShowAutomaticPerformanceModeOsd(BatteryControlState state, string targetModeKey)
    {
        var normalizedCurrentSelectedModeKey = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(state.SelectedPerformanceModeKey);
        var normalizedTargetModeKey = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(targetModeKey);
        var isEnteringBatterySaver =
            !string.Equals(normalizedCurrentSelectedModeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(normalizedTargetModeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase);
        var isLeavingBatterySaver =
            string.Equals(normalizedCurrentSelectedModeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(normalizedTargetModeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase);
        return isEnteringBatterySaver || isLeavingBatterySaver;
    }

    private ActionExecutionOsd ExecuteToggleTouchpadAction()
    {
        var isEnabled = _nativeActionService.ToggleTouchpad();
        var title = isEnabled switch
        {
            true => ResourceStringService.GetString("Osd.Title.TouchpadOn", "Touchpad on"),
            false => ResourceStringService.GetString("Osd.Title.TouchpadOff", "Touchpad off"),
            _ => ResourceStringService.GetString("Osd.Title.Touchpad", "Touchpad")
        };
        var assetKey = isEnabled switch
        {
            true => BuiltInOsdAsset.TouchpadOn,
            false => BuiltInOsdAsset.TouchpadOff,
            _ => null
        };

        return new ActionExecutionOsd(
            title,
            new IconConfiguration
            {
                Mode = string.IsNullOrWhiteSpace(assetKey) ? IconSourceMode.None : IconSourceMode.CustomFile,
                Path = assetKey
            });
    }

    private ActionExecutionOsd ExecuteToggleTouchscreenAction()
    {
        var isEnabled = _nativeActionService.ToggleTouchscreen();
        var title = isEnabled
            ? ResourceStringService.GetString("Osd.Title.TouchscreenOn", "Touchscreen on")
            : ResourceStringService.GetString("Osd.Title.TouchscreenOff", "Touchscreen off");
        var assetKey = isEnabled
            ? BuiltInOsdAsset.TouchscreenOn
            : BuiltInOsdAsset.TouchscreenOff;

        return new ActionExecutionOsd(
            title,
            new IconConfiguration
            {
                Mode = IconSourceMode.CustomFile,
                Path = assetKey
            });
    }

    private async Task RefreshBatteryStateAfterMutationAsync()
    {
        try
        {
            await Task.Delay(700);
            DecorateBatteryState(_batteryControlService.QueryState());
            await NotifyControllerAsync(WorkerNotificationType.Started);
        }
        catch
        {
        }
    }

    private static ActionExecutionOsd? ResolveBuiltInActionOsd(string? actionType, string? reportHex = null)
    {
        if (BuiltInOsdCatalog.ResolveForAction(actionType, reportHex) is not { } osd)
        {
            return null;
        }

        return new ActionExecutionOsd(
            osd.Title,
            new IconConfiguration
            {
                Mode = string.IsNullOrWhiteSpace(osd.AssetKey) ? IconSourceMode.None : IconSourceMode.CustomFile,
                Path = osd.AssetKey
            });
    }

    private void ShowActionOsd(ActionExecutionOsd actionOsd)
    {
        ShowOsd(actionOsd.Title, actionOsd.Icon);
    }

    private void ShowOsd(string title, IconConfiguration icon)
    {
        ShowOsd(title, icon, _configuration.Preferences.Osd, _configuration.Theme);
    }

    private void ShowOsd(string title, IconConfiguration icon, OsdPreferences preferences, string themePreference)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _syncContext.Post(_ =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                if (!EnsureInteractiveShellReadyForUi(4000))
                {
                    _stateMessage = "Windows shell is still starting. Try again in a moment.";
                    return;
                }

                GetOsdService().Show(title, icon, preferences, themePreference);
            }
            catch (Exception exception)
            {
                _stateMessage = exception.Message;
            }
        }, null);
    }

    private ActionDefinitionConfiguration? ResolveTouchpadAction(TouchpadGestureTriggerEventArgs e)
    {
        var touchpad = _configuration.Touchpad ?? new TouchpadConfiguration();
        return e.TriggerKind switch
        {
            TouchpadGestureTriggerKind.LongPress => ResolveCornerRegion(e.RegionId)?.LongPressAction,
            TouchpadGestureTriggerKind.FiveFingerPinchIn => touchpad.FiveFingerPinchInAction,
            TouchpadGestureTriggerKind.FiveFingerPinchOut => touchpad.FiveFingerPinchOutAction,
            TouchpadGestureTriggerKind.DeepPress => ResolveCornerRegion(e.RegionId)?.DeepPressAction is { Type.Length: > 0 } cornerDeepPress
                ? cornerDeepPress
                : touchpad.DeepPressAction,
            _ => null
        };
    }

    private TouchpadCornerRegionConfiguration? ResolveCornerRegion(string? regionId)
    {
        return regionId switch
        {
            TouchpadCornerRegionId.LeftTop => _configuration.Touchpad.LeftTopCorner,
            TouchpadCornerRegionId.RightTop => _configuration.Touchpad.RightTopCorner,
            _ => null
        };
    }

    private static string BuildTouchpadGestureSummary(TouchpadGestureTriggerEventArgs e)
    {
        var regionLabel = e.RegionId switch
        {
            TouchpadCornerRegionId.LeftTop => "left-top corner",
            TouchpadCornerRegionId.RightTop => "right-top corner",
            _ => "main region"
        };

        return e.TriggerKind switch
        {
            TouchpadGestureTriggerKind.LongPress => $"Touchpad long press ({regionLabel})",
            TouchpadGestureTriggerKind.FiveFingerPinchIn => "Touchpad five-finger pinch in",
            TouchpadGestureTriggerKind.FiveFingerPinchOut => "Touchpad five-finger pinch out",
            TouchpadGestureTriggerKind.DeepPress when !string.IsNullOrWhiteSpace(e.RegionId) => $"Touchpad deep press ({regionLabel})",
            _ => "Touchpad deep press (main region)"
        };
    }

    private TouchpadEdgeSlideService.TouchpadEdgeSlideTarget ResolveEdgeSlideTarget(TouchpadEdgeSlideSide side)
    {
        var action = side == TouchpadEdgeSlideSide.Left
            ? _configuration.Touchpad.LeftEdgeSlideAction
            : _configuration.Touchpad.RightEdgeSlideAction;

        return action?.Type switch
        {
            HotkeyActionType.BrightnessUp or HotkeyActionType.BrightnessDown => TouchpadEdgeSlideService.TouchpadEdgeSlideTarget.Brightness,
            HotkeyActionType.VolumeUp or HotkeyActionType.VolumeDown => TouchpadEdgeSlideService.TouchpadEdgeSlideTarget.Volume,
            _ => TouchpadEdgeSlideService.TouchpadEdgeSlideTarget.None
        };
    }

    private static string BuildTouchpadEdgeSlideSummary(TouchpadEdgeSlideEventArgs e, TouchpadEdgeSlideService.TouchpadEdgeSlideTarget target)
    {
        var sideLabel = e.Side == TouchpadEdgeSlideSide.Left ? "left edge" : "right edge";
        var targetLabel = target == TouchpadEdgeSlideService.TouchpadEdgeSlideTarget.Brightness ? "brightness" : "volume";
        var directionLabel = e.Direction == TouchpadEdgeSlideDirection.Up ? "up" : "down";
        return $"Touchpad {sideLabel} slide {directionLabel} ({targetLabel}) x{e.Steps}";
    }

    private static KeyDefinitionConfiguration CloneKeyDefinition(KeyDefinitionConfiguration key)
    {
        return new KeyDefinitionConfiguration
        {
            Id = key.Id,
            Name = key.Name,
            Trigger = key.Trigger ?? new EventMatcherConfiguration()
        };
    }

    private static KeyActionMappingConfiguration CloneMapping(KeyActionMappingConfiguration mapping)
    {
        return new KeyActionMappingConfiguration
        {
            Id = mapping.Id,
            Name = mapping.Name,
            Enabled = mapping.Enabled,
            KeyId = mapping.KeyId,
            Action = new ActionDefinitionConfiguration
            {
                Type = mapping.Action?.Type ?? HotkeyActionType.None,
                KeyChord = mapping.Action?.KeyChord is null
                    ? null
                    : new KeyChordConfiguration
                    {
                        PrimaryKey = mapping.Action.KeyChord.PrimaryKey,
                        Modifiers = [.. mapping.Action.KeyChord.Modifiers]
                    },
                Target = mapping.Action?.Target,
                Arguments = mapping.Action?.Arguments
            }
        };
    }

    private WorkerStatus BuildStatus()
    {
        var batteryState = _batteryControlService.TryGetCachedState(out var cachedBatteryState)
            ? DecorateBatteryState(cachedBatteryState)
            : null;

        return new WorkerStatus
        {
            IsRunning = true,
            IsElevated = UnelevatedProcessLauncher.IsCurrentProcessElevated(),
            IsListening = _configuration.Preferences.IsListening,
            IsTrayIconVisible = _configuration.Preferences.ShowTrayIcon,
            LastEventSummary = _lastEventSummary,
            ConfigPath = _configService.ConfigPath,
            StateMessage = _stateMessage,
            Battery = batteryState,
            Touchpad = _touchpadInputService.GetLatestState()
        };
    }

    private (BatteryControlState State, ActionExecutionOsd? Osd) ApplyPerformanceMode(string? modeKey, bool persistPreference = true)
    {
        lock (_performanceModeSync)
        {
            var state = GetEffectiveBatteryState();
            var normalizedSelectedModeKey = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(modeKey);
            var normalizedModeKey = BatteryControlCatalog.ResolveRawPerformanceModeKey(normalizedSelectedModeKey, state.IsAcPowered);
            if (!state.Supported)
            {
                throw new InvalidOperationException(ResourceStringService.GetString("Worker.DeviceNotSupported", "The device does not expose the performance mode controls."));
            }

            var updatedState = DecorateBatteryState(_batteryControlService.SetPerformanceModeFast(normalizedModeKey));
            updatedState.SelectedPerformanceModeKey = normalizedSelectedModeKey;
            updatedState.IsBatterySaverEnabled = string.Equals(normalizedModeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase);
            if (persistPreference)
            {
                PersistPreferredPerformanceSelection(normalizedSelectedModeKey);
            }

            var title = BatteryControlCatalog.GetPerformanceModeLabel(updatedState.SelectedPerformanceModeKey);
            var assetKey = BatteryControlCatalog.GetPerformanceModeOsdAssetKey(updatedState.PerformanceModeKey);
            _stateMessage = "Performance mode set to " + title + ".";

            return (
                updatedState,
                new ActionExecutionOsd(
                    title,
                    new IconConfiguration
                    {
                        Mode = string.IsNullOrWhiteSpace(assetKey) ? IconSourceMode.None : IconSourceMode.CustomFile,
                        Path = assetKey
                    }));
        }
    }

    private BatteryControlState GetEffectiveBatteryState()
    {
        var state = _batteryControlService.TryGetCachedState(out var cachedState)
            ? cachedState
            : _batteryControlService.QueryState();
        return DecorateBatteryState(state);
    }

    private BatteryControlState DecorateBatteryState(BatteryControlState state)
    {
        state.IsAcPowered = _windowsPowerModeService.IsAcPowered();
        state.BatteryLevelPercent = _windowsPowerModeService.GetBatteryLevelPercent();
        state.IsBatterySaverEnabled = string.Equals(
            BatteryControlCatalog.NormalizePerformanceModeKey(state.PerformanceModeKey),
            BatteryControlCatalog.Battery,
            StringComparison.OrdinalIgnoreCase);
        state.SelectedPerformanceModeKey = BatteryControlCatalog.ResolveSelectedPerformanceModeKey(
            state.PerformanceModeKey,
            _configuration.Preferences.PreferredPerformanceModeKey);
        return state;
    }

    private void PersistPreferredPerformanceSelection(string selectedModeKey)
    {
        var normalized = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(selectedModeKey);
        Interlocked.Exchange(ref _suppressWatcherReloadUntilTicks, DateTime.UtcNow.AddMilliseconds(WatcherReloadSuppressMs).Ticks);
        try
        {
            var merged = _configService.Update(config =>
            {
                config.Preferences.PreferredPerformanceModeKey = normalized;
            });
            _configuration.Preferences.PreferredPerformanceModeKey = merged.Preferences.PreferredPerformanceModeKey;
        }
        catch (Exception exception)
        {
            _configuration.Preferences.PreferredPerformanceModeKey = normalized;
            _stateMessage = "Could not persist performance preference: " + exception.Message;
        }

        RefreshTrayAndQuickHubUi();
    }

    private void PersistPreferredChargeLimit(int percent)
    {
        var normalized = BatteryControlCatalog.NormalizeChargeLimitPercent(percent);
        Interlocked.Exchange(ref _suppressWatcherReloadUntilTicks, DateTime.UtcNow.AddMilliseconds(WatcherReloadSuppressMs).Ticks);
        try
        {
            var merged = _configService.Update(config =>
            {
                config.Preferences.PreferredChargeLimitPercent = normalized;
            });
            _configuration.Preferences.PreferredChargeLimitPercent = merged.Preferences.PreferredChargeLimitPercent;
        }
        catch (Exception exception)
        {
            _configuration.Preferences.PreferredChargeLimitPercent = normalized;
            _stateMessage = "Could not persist charge limit preference: " + exception.Message;
        }

        RefreshTrayAndQuickHubUi();
    }

    private void NotifyControllerAboutBatteryMutation()
    {
        RefreshTrayAndQuickHubUi();
        _ = NotifyControllerAsync(WorkerNotificationType.Started);
        _ = Task.Run(RefreshBatteryStateAfterMutationAsync);
    }

    private void EnsureAutostartRegistration()
    {
        try
        {
            var workerExecutablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(workerExecutablePath) || !File.Exists(workerExecutablePath))
            {
                _stateMessage = "Worker executable path not found.";
                return;
            }

            if (_autostartService.HasMatchingPriorityStartupTask(workerExecutablePath))
            {
                return;
            }

            _autostartService.SetEnabled(true, workerExecutablePath, preferPriorityStartup: true);
        }
        catch (Exception exception)
        {
            _stateMessage = "Failed to register startup task: " + exception.Message;
        }
    }

    private async Task NotifyControllerAsync(string notificationType, int timeoutMs = 1200)
    {
        var token = notificationType == WorkerNotificationType.Started ? _shutdown.Running : CancellationToken.None;
        if (token.IsCancellationRequested)
        {
            return;
        }

        await _controllerPipeClient.SendAsync(
            new WorkerNotification
            {
                Type = notificationType,
                Status = notificationType == WorkerNotificationType.Started ? BuildStatus() : null
            },
            timeoutMs, token).ConfigureAwait(false);
    }

    private static string BuildEventSummary(InputEvent inputEvent)
    {
        if (string.Equals(inputEvent.Source, InputSourceKind.Wmi, StringComparison.OrdinalIgnoreCase))
        {
            return $"{inputEvent.WmiClassName}  {inputEvent.ReportHex}";
        }

        return $"{inputEvent.Source}  VK={inputEvent.VirtualKey}  Scan={inputEvent.MakeCode}";
    }

    private TrayIconService GetTrayIconService()
    {
        _trayIconService ??= new TrayIconService(
            OpenController,
            ToggleQuickHub,
            () => GetOsdService().ResolveDarkTheme(_configuration.Theme),
            GetCachedTrayBattery,
            RefreshTrayBatteryAsync,
            SelectPerformanceModeFromTray,
            SelectChargeLimitFromTray,
            RequestHardExit);
        return _trayIconService;
    }

    private TrayQuickHubForm GetQuickHubForm()
    {
        _quickHubForm ??= new TrayQuickHubForm(
            OpenController,
            SelectPerformanceModeFromTray,
            SelectChargeLimitFromTray);
        return _quickHubForm;
    }

    private BatteryControlState? GetCachedTrayBattery()
    {
        return _batteryControlService.TryGetCachedState(out var cached) ? DecorateBatteryState(cached) : null;
    }

    private TrayQuickHubState BuildQuickHubState()
    {
        var darkTheme = GetOsdService().ResolveDarkTheme(_configuration.Theme);
        return new TrayQuickHubState(_configuration.Preferences.IsListening, darkTheme, GetCachedTrayBattery());
    }

    private void RefreshTrayBatteryAsync()
    {
        _ = Task.Run(() =>
        {
            try
            {
                _ = DecorateBatteryState(_batteryControlService.QueryState());
                RefreshTrayAndQuickHubUi();
            }
            catch
            {
            }
        });
    }

    private void ToggleQuickHub()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (!_configuration.Preferences.EnableTrayQuickHub)
            {
                OpenController();
                return;
            }

            var hub = GetQuickHubForm();
            var wasVisible = hub.Visible;
            hub.ToggleFromTray(BuildQuickHubState());
            if (!wasVisible && hub.Visible)
            {
                RefreshTrayBatteryAsync();
            }
        }
        catch (Exception exception)
        {
            _stateMessage = exception.Message;
        }
    }

    private void ShowQuickHub()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            var hub = GetQuickHubForm();
            hub.ShowAtWorkingAreaCorner(BuildQuickHubState());
            RefreshTrayBatteryAsync();
        }
        catch (Exception exception)
        {
            _stateMessage = exception.Message;
        }
    }

    private void SelectPerformanceModeFromTray(string modeKey)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (!_windowsPowerModeService.IsAcPowered())
                {
                    _manualDcPerformanceOverride = !string.Equals(modeKey, BatteryControlCatalog.Battery, StringComparison.OrdinalIgnoreCase);
                }

                var (_, actionOsd) = ApplyPerformanceMode(modeKey);
                if (actionOsd is not null)
                {
                    ShowActionOsd(actionOsd);
                }

                NotifyControllerAboutBatteryMutation();
            }
            catch (Exception exception)
            {
                _stateMessage = exception.Message;
            }
        });
    }

    private void SelectChargeLimitFromTray(int percent)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                _batteryResumeCoordinator.ApplyManualChargeLimit(percent);
                NotifyControllerAboutBatteryMutation();
            }
            catch (Exception exception)
            {
                _stateMessage = exception.Message;
            }
        });
    }

    private void RefreshTrayAndQuickHubUi()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _syncContext.Post(_ =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                var isListening = _configuration.Preferences.IsListening;
                string? modeLabel = null;
                var battery = GetCachedTrayBattery();
                if (battery is null || battery.Supported)
                {
                    modeLabel = BatteryControlCatalog.GetSelectedPerformanceModeLabel(
                        battery?.SelectedPerformanceModeKey ?? _configuration.Preferences.PreferredPerformanceModeKey);
                }

                _trayIconService?.UpdateMenuState(battery);
                _trayIconService?.UpdateTooltip(isListening, modeLabel);
                if (_quickHubForm is { IsDisposed: false, Visible: true })
                {
                    var darkTheme = GetOsdService().ResolveDarkTheme(_configuration.Theme);
                    _quickHubForm.ApplyState(new TrayQuickHubState(isListening, darkTheme, battery));
                }
            }
            catch
            {
            }
        }, null);
    }

    private void ApplyTrayIconVisibility()
    {
        if (!_interactiveShellReady)
        {
            _trayIconService?.SetVisible(false);
            return;
        }

        if (_configuration.Preferences.ShowTrayIcon)
        {
            var tray = GetTrayIconService();
            tray.SetVisible(true);
            RefreshTrayAndQuickHubUi();
            return;
        }

        _quickHubForm?.HideHub(recordDeactivate: false);
        _trayIconService?.SetVisible(false);
    }

    private WorkerOsdService GetOsdService()
    {
        _osdService ??= new WorkerOsdService(message => _stateMessage = message);
        return _osdService;
    }

    private sealed record ActionExecutionOsd(string Title, IconConfiguration Icon);

    private void OpenController()
    {
        try
        {
            var controllerPath = ResolveControllerPath();
            if (string.IsNullOrWhiteSpace(controllerPath))
            {
                _stateMessage = "Controller executable not found.";
                return;
            }

            if (!TryOpenControllerUnelevated(controllerPath, out var launchError))
            {
                _stateMessage = launchError;
            }
        }
        catch (Exception exception)
        {
            _stateMessage = "Failed to open Controller: " + exception.Message;
        }
    }

    private bool TryOpenControllerUnelevated(string controllerPath, out string errorMessage)
    {
        if (!EnsureInteractiveShellReadyForUi(3000))
        {
            errorMessage = "Windows shell is not ready to open Controller.";
            return false;
        }

        return UnelevatedProcessLauncher.TryStart(
            controllerPath,
            Path.GetDirectoryName(controllerPath) ?? AppContext.BaseDirectory,
            out errorMessage);
    }

    private void RequestHardExit()
    {
        RequestOrderlyExit();
    }

    private string? ResolveControllerPath()
    {
        if (!string.IsNullOrWhiteSpace(_resolvedControllerPath) && File.Exists(_resolvedControllerPath))
        {
            return _resolvedControllerPath;
        }

        foreach (var candidate in EnumerateControllerCandidates())
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            _resolvedControllerPath = candidate;
            return candidate;
        }

        return null;
    }

    private static IEnumerable<string> EnumerateControllerCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in EnumerateDirectControllerCandidates())
        {
            if (seen.Add(candidate))
            {
                yield return candidate;
            }
        }

        var repositoryRoot = FindRepositoryRoot(AppContext.BaseDirectory);
        if (repositoryRoot is null)
        {
            yield break;
        }

        var controllerBuildRoot = Path.Combine(repositoryRoot, "build", "bin", "MeowBox.Controller");
        if (Directory.Exists(controllerBuildRoot))
        {
            IEnumerable<string> discoveredCandidates;
            try
            {
                discoveredCandidates = Directory
                    .EnumerateFiles(controllerBuildRoot, "MeowBox.Controller.exe", SearchOption.AllDirectories)
                    .OrderByDescending(static path => File.GetLastWriteTimeUtc(path));
            }
            catch
            {
                discoveredCandidates = [];
            }

            foreach (var candidate in discoveredCandidates)
            {
                if (seen.Add(candidate))
                {
                    yield return candidate;
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateDirectControllerCandidates()
    {
        var baseDirectory = AppContext.BaseDirectory;
        yield return Path.Combine(baseDirectory, "MeowBox.Controller.exe");
        yield return Path.Combine(baseDirectory, "..", "MeowBox.Controller.exe");
        yield return Path.Combine(baseDirectory, "..", "..", "MeowBox.Controller.exe");

        var current = new DirectoryInfo(baseDirectory);
        for (var depth = 0; depth < 6 && current is not null; depth++, current = current.Parent)
        {
            yield return Path.Combine(current.FullName, "build", "bin", "MeowBox.Controller", "net8.0-windows10.0.19041.0", "MeowBox.Controller.exe");
            yield return Path.Combine(current.FullName, "build", "bin", "MeowBox.Controller", "net8.0-windows10.0.19041.0", "win-x64", "MeowBox.Controller.exe");
            yield return Path.Combine(current.FullName, "artifacts", "MeowBox", "MeowBox.Controller.exe");
            yield return Path.Combine(current.FullName, "build", "publish", "controller", "MeowBox.Controller.exe");
            yield return Path.Combine(current.FullName, "build", "package", "MeowBox", "MeowBox.Controller.exe");
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private static string? FindRepositoryRoot(string startDirectory)
    {
        for (var directory = new DirectoryInfo(startDirectory); directory is not null; directory = directory.Parent)
        {
            var controllerProjectDirectory = Path.Combine(directory.FullName, "src", "MeowBox.Controller");
            if (Directory.Exists(controllerProjectDirectory))
            {
                return directory.FullName;
            }
        }

        return null;
    }
}
