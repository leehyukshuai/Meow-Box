using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using static MeowBox.Core.Models.BatteryControlCatalog;

namespace MeowBox.Worker.Services;

internal sealed class BatterySaverCoordinator(
    Func<string, BatteryControlState> setHardware,
    Func<bool, bool> setWindowsSaver,
    Action<BuiltInOsdDefinition> showOsd,
    Func<BatteryControlState>? readHardware = null,
    Action<string>? reportError = null,
    CancellationToken shutdown = default,
    int verificationDelayMs = 300)
{
    private sealed record DesiredMode(long Version, string Raw, bool Ac, bool WindowsSaver);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private CancellationTokenSource? _pending;
    private volatile DesiredMode? _desired;
    private long _version = DateTime.UtcNow.Ticks;
    private int? _threshold;
    private bool? _manualSaverOnDc;
    private bool _saverEntryFailed;
    private bool _acConnected;
    private volatile bool _windowsOwned;
    private bool _windowsConfirmed;
    private bool _windowsAc;

    internal Task Synchronization { get; private set; } = Task.CompletedTask;
    internal long Version => _desired?.Version ?? 0;

    public void OnAcConnected()
    {
        lock (_sync)
        {
            _acConnected = true;
        }
    }

    // Only project detached copies. The WMI cache remains an independent hardware observation.
    internal BatteryControlState DescribeSnapshot(BatteryControlState state, AppPreferences preferences)
    {
        if (_desired is { } desired)
        {
            state.PerformanceModeKey = desired.Raw;
            state.PerformanceModeVersion = desired.Version;
        }

        state.SelectedPerformanceModeKey = ResolveSelectedPerformanceModeKey(state.PerformanceModeKey);
        state.IsBatterySaverEnabled = state.PerformanceModeKey == Battery;
        state.EnergySaverThresholdPercent = preferences.SwitchToBatteryModeOnDcThresholdPercent;
        return state;
    }

    public BatteryControlState Apply(BatteryControlState state, AppPreferences preferences, string? request = null)
    {
        lock (_sync)
        {
            var ac = state.IsAcPowered;
            var threshold = preferences.SwitchToBatteryModeOnDcThresholdPercent;
            var previous = _desired;
            var changedSource = previous is not null && (previous.Ac != ac || (!ac && _acConnected));
            _acConnected = false;
            if (changedSource || _threshold != threshold)
            {
                _manualSaverOnDc = null;
                _saverEntryFailed = false;
                _threshold = threshold;
            }

            var current = ResolveSelectedPerformanceModeKey(previous?.Raw ?? state.PerformanceModeKey);
            var saving = current == Battery;
            if (request == Battery || (request == WorkerCommandType.ExitBatterySaver && !saving))
            {
                return DescribeSnapshot(state, preferences);
            }

            var automatic = threshold == AutoSwitchAlwaysThreshold ||
                (threshold > 0 && (state.BatteryLevelPercent < 0 ? saving && !changedSource : state.BatteryLevelPercent <= threshold));
            // Retry a failed automatic entry silently until a new threshold crossing or explicit choice.
            if (request is not null || (state.BatteryLevelPercent >= 0 && !automatic))
            {
                _saverEntryFailed = false;
            }

            var target = request switch
            {
                WorkerCommandType.EnterBatterySaver => Battery,
                HotkeyActionType.CyclePerformanceMode => GetNextCyclePerformanceModeKey(current, preferences, ac),
                null when !ac && (_manualSaverOnDc ?? automatic) => Battery,
                null when ac && !changedSource => current,
                WorkerCommandType.ExitBatterySaver => preferences.GetPerformanceCycle(ac)
                    .FirstOrDefault(item => item.Enabled && item.Key != Battery)?.Key ?? Smart,
                null when changedSource || saving => preferences.GetPerformanceCycle(ac).First(item => item.Enabled).Key,
                _ => request ?? current
            };

            if (!ac && request is not null && (saving || target == Battery))
            {
                _manualSaverOnDc = target == Battery;
            }

            var raw = target == Battery ? Battery : ResolveRawPerformanceModeKey(target, ac);
            var syncWindows = preferences.SyncWindowsEnergySaver;
            var windows = syncWindows && target == Battery;
            if (syncWindows && !windows && (saving || state.PerformanceModeKey == Battery))
            {
                // Leaving Power Saver with Windows sync enabled must also turn off an Energy Saver
                // that was already active before this worker process took ownership.
                _windowsOwned = true;
            }

            var same = previous?.Raw == raw && previous.Ac == ac && previous.WindowsSaver == windows;
            var write = state.PerformanceModeKey != raw || (previous is not null && previous.Raw != raw);
            if (same && (!Synchronization.IsCompleted || (!write && (windows || !_windowsOwned))))
            {
                return DescribeSnapshot(state, preferences);
            }

            var desired = new DesiredMode(++_version, raw, ac, windows);
            _pending?.Cancel();
            _desired = desired;
            if (current != target && !(target == Battery && _saverEntryFailed))
            {
                showOsd(new BuiltInOsdDefinition(GetPerformanceModeLabel(raw), GetPerformanceModeOsdAssetKey(raw)));
            }

            _pending?.Dispose();
            _pending = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            var token = _pending.Token;
            var observed = state.PerformanceModeKey;
            // A power notification may carry a snapshot from before saver entry. Confirm drift
            // with a fresh hardware read before repeating a previously accepted saver write.
            if (request is null && previous?.Raw == Battery && raw == Battery)
            {
                write = false;
            }

            Synchronization = Task.Run(() => SynchronizeAsync(desired, observed, write, token));
            return DescribeSnapshot(state, preferences);
        }
    }

    private async Task SynchronizeAsync(DesiredMode desired, string observed, bool write, CancellationToken token)
    {
        try
        {
            await _writer.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (write && !WriteMode())
                {
                    return;
                }

                token.ThrowIfCancellationRequested();
                SyncWindowsSaver(desired.WindowsSaver);
                if (readHardware is null)
                {
                    return;
                }

                // Require two matching reads. Retry drift silently, with no expiry on the UI selection.
                var matches = 0;
                var confirmingDrift = false;
                for (var repairs = 0; matches < 2;)
                {
                    var delay = matches > 0 || confirmingDrift ? verificationDelayMs * 2 : verificationDelayMs;
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var actual = readHardware();
                    token.ThrowIfCancellationRequested();
                    if (!actual.Supported || actual.IsAcPowered != desired.Ac)
                    {
                        return;
                    }

                    // An unconfirmed OFF may have raced the previous ON. Retry while still owned.
                    if (!desired.WindowsSaver && _windowsOwned)
                    {
                        SyncWindowsSaver(false);
                    }

                    observed = actual.PerformanceModeKey;
                    if (observed == desired.Raw)
                    {
                        confirmingDrift = false;
                        matches++;
                        continue;
                    }

                    matches = 0;
                    // Saver can still be settling on the first read. Require two consecutive misses.
                    if (desired.Raw == Battery && !confirmingDrift)
                    {
                        confirmingDrift = true;
                        continue;
                    }

                    confirmingDrift = false;
                    if (++repairs > 3)
                    {
                        RollBack(ResourceStringService.GetString(
                            "Battery.Status.CouldNotChangePerformance", "Could not change the performance mode."));
                        return;
                    }

                    if (!WriteMode())
                    {
                        return;
                    }
                }
            }
            finally
            {
                _writer.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            // A failed verification read or Windows sync does not prove the WMI write failed.
            lock (_sync)
            {
                if (!token.IsCancellationRequested && _desired == desired)
                {
                    reportError?.Invoke(error.Message);
                }
            }
        }

        bool WriteMode()
        {
            token.ThrowIfCancellationRequested();
            try
            {
                setHardware(desired.Raw);
                return true;
            }
            catch (Exception error)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (readHardware?.Invoke() is { Supported: true } actual)
                    {
                        observed = actual.PerformanceModeKey;
                        if (observed == desired.Raw)
                        {
                            return true;
                        }
                    }
                }
                catch
                {
                    // Retain the last confirmed reading if the device is unavailable.
                }

                RollBack(error.Message);
                return false;
            }
        }

        void RollBack(string error)
        {
            lock (_sync)
            {
                if (_desired != desired || token.IsCancellationRequested)
                {
                    return;
                }

                _desired = new DesiredMode(++_version, observed, desired.Ac, false);
                _manualSaverOnDc = null;
                _saverEntryFailed = desired.Raw == Battery;
                reportError?.Invoke(error);
            }

            if (!token.IsCancellationRequested && observed != Battery)
            {
                SyncWindowsSaver(false);
            }
        }

        void SyncWindowsSaver(bool enabled)
        {
            try
            {
                // Windows may decline ON on AC but accept it when unplugged without a hardware change.
                if (enabled && (!_windowsOwned || (!_windowsConfirmed && _windowsAc != desired.Ac)))
                {
                    // An unconfirmed ON can still take effect, so a later OFF must be sent.
                    _windowsOwned = true;
                    _windowsAc = desired.Ac;
                    _windowsConfirmed = false;
                    _windowsConfirmed = setWindowsSaver(true);
                }
                else if (!enabled && _windowsOwned && setWindowsSaver(false))
                {
                    _windowsOwned = false;
                }
            }
            catch (InvalidOperationException error)
            {
                // Windows sync must never interrupt hardware verification or OFF retries.
                lock (_sync)
                {
                    if (!(enabled && desired.Ac) && !token.IsCancellationRequested && _desired == desired)
                    {
                        reportError?.Invoke(error.Message);
                    }
                }
            }
        }
    }
}
