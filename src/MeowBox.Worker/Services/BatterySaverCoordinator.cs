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
    private volatile bool _windowsOwned;

    internal Task Synchronization { get; private set; } = Task.CompletedTask;
    internal long Version => _desired?.Version ?? 0;

    public void OnAcConnected()
    {
        lock (_sync)
        {
            _manualSaverOnDc = null;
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
            if (ac || _threshold != threshold)
            {
                _manualSaverOnDc = null;
                _threshold = threshold;
            }

            var previous = _desired;
            var current = ResolveSelectedPerformanceModeKey(previous?.Raw ?? state.PerformanceModeKey);
            var saving = current == Battery;
            if (request == WorkerCommandType.EnterBatterySaver && ac)
            {
                throw new InvalidOperationException(ResourceStringService.GetString(
                    "Battery.EnergySaver.RequiresBattery", "Power Saver is only available on battery."));
            }

            if (request == Battery || (request == WorkerCommandType.ExitBatterySaver && !saving))
            {
                return DescribeSnapshot(state, preferences);
            }

            var automatic = threshold == AutoSwitchAlwaysThreshold ||
                (threshold > 0 && (state.BatteryLevelPercent < 0 ? saving : state.BatteryLevelPercent <= threshold));
            var target = request switch
            {
                WorkerCommandType.EnterBatterySaver => Battery,
                HotkeyActionType.CyclePerformanceMode => GetNextCyclePerformanceModeKey(current, preferences, ac),
                null when !ac && (_manualSaverOnDc ?? automatic) => Battery,
                null or WorkerCommandType.ExitBatterySaver when saving => NormalizePerformanceModeCycleKeys(preferences.PerformanceModeCycleKeys)[0],
                _ => request ?? current
            };

            if (!ac && request is not null && (saving || target == Battery))
            {
                _manualSaverOnDc = target == Battery;
            }

            var raw = target == Battery ? Battery : ResolveRawPerformanceModeKey(target, ac);
            var windows = !ac && preferences.SyncWindowsEnergySaver && target == Battery;
            var same = previous?.Raw == raw && previous.Ac == ac && previous.WindowsSaver == windows;
            var write = state.PerformanceModeKey != raw || (previous is not null && previous.Raw != raw);
            if (same && (!Synchronization.IsCompleted || (!write && (windows || !_windowsOwned))))
            {
                return DescribeSnapshot(state, preferences);
            }

            var desired = new DesiredMode(++_version, raw, ac, windows);
            _pending?.Cancel();
            _desired = desired;
            if (current != target)
            {
                showOsd(new BuiltInOsdDefinition(GetPerformanceModeLabel(raw), GetPerformanceModeOsdAssetKey(raw)));
            }

            _pending?.Dispose();
            _pending = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            var token = _pending.Token;
            var observed = state.PerformanceModeKey;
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
                for (var repairs = 0; matches < 2;)
                {
                    await Task.Delay(verificationDelayMs * (matches + 1), token).ConfigureAwait(false);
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
                        matches++;
                        continue;
                    }

                    if (++repairs > 3)
                    {
                        RollBack(ResourceStringService.GetString(
                            "Battery.Status.CouldNotChangePerformance", "Could not change the performance mode."));
                        return;
                    }

                    matches = 0;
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
                reportError?.Invoke(error);
            }

            if (!token.IsCancellationRequested && (desired.Ac || observed != Battery))
            {
                SyncWindowsSaver(false);
            }
        }
    }

    private void SyncWindowsSaver(bool enabled)
    {
        if (enabled && !_windowsOwned)
        {
            // An unconfirmed ON can still take effect, so a later OFF must be sent.
            _windowsOwned = true;
            setWindowsSaver(true);
        }
        else if (!enabled && _windowsOwned && setWindowsSaver(false))
        {
            _windowsOwned = false;
        }
    }
}
