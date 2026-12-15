using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using static MeowBox.Core.Models.BatteryControlCatalog;

namespace MeowBox.Worker.Services;

// WorkerHost serializes selection, hardware writes and delayed firmware checks.
internal sealed class BatterySaverCoordinator(
    Func<string, BatteryControlState> setHardware,
    Func<bool, bool> setWindowsSaver,
    Action<BuiltInOsdDefinition> showOsd,
    Func<long>? tickCount = null)
{
    internal sealed record AcRecovery(int Version, string RawMode, long StartedAt);

    private readonly Func<long> _now = tickCount ?? (() => Environment.TickCount64);
    private volatile AcRecovery? _recovery;
    private int _recoveryVersion;
    private int? _threshold;
    private volatile string? _mode;
    private bool? _manualSaverOnDc;
    private bool _windowsSaverRequested;
    private bool _releasePending;
    private int _syncVersion;

    internal Task WindowsSync { get; private set; } = Task.CompletedTask;
    internal AcRecovery? Recovery => _recovery is { } recovery && _now() - recovery.StartedAt < 1500
        ? recovery : null;

    public void OnAcConnected()
    {
        _manualSaverOnDc = null;
        ReleaseWindowsSaver();
    }

    public void ReleaseWindowsSaver() => SyncWindowsSaver(false);

    private void SyncWindowsSaver(bool enabled)
    {
        // A timed-out ON may still take effect. Keep ownership until OFF is confirmed.
        var retryRelease = !enabled && WindowsSync.IsCompleted && _releasePending;
        if (_windowsSaverRequested == enabled && !retryRelease)
        {
            return;
        }

        _windowsSaverRequested = enabled;
        var version = Interlocked.Increment(ref _syncVersion);
        WindowsSync = WindowsSync.ContinueWith(_ =>
        {
            if (version == Volatile.Read(ref _syncVersion))
            {
                var confirmed = setWindowsSaver(enabled);
                _releasePending = enabled || !confirmed;
            }
        }, TaskScheduler.Default);
    }

    // Only project detached IPC/tray snapshots. Firmware checks must see the actual WMI mode.
    internal BatteryControlState DescribeSnapshot(BatteryControlState state, AppPreferences preferences)
    {
        if (state.Supported && state.IsAcPowered)
        {
            // A WMI read can populate the cache before the first AC write completes.
            var committed = _mode;
            state.PerformanceModeKey = Recovery?.RawMode ??
                (committed == Battery ? Battery : state.PerformanceModeKey);
        }

        return Describe(state, preferences);
    }

    internal void RecheckAcRecovery(int version, BatteryControlState actual)
    {
        if (Recovery is not { } recovery || recovery.Version != version || !actual.Supported || !actual.IsAcPowered)
        {
            return;
        }

        ReleaseWindowsSaver();
        if (actual.PerformanceModeKey != recovery.RawMode)
        {
            setHardware(recovery.RawMode);
        }
    }

    private static BatteryControlState Describe(BatteryControlState state, AppPreferences preferences)
    {
        state.IsBatterySaverEnabled = state.PerformanceModeKey == Battery;
        state.EnergySaverThresholdPercent = preferences.SwitchToBatteryModeOnDcThresholdPercent;
        state.SelectedPerformanceModeKey = ResolveSelectedPerformanceModeKey(state.PerformanceModeKey);
        return state;
    }

    public BatteryControlState Apply(BatteryControlState state, AppPreferences preferences, string? request = null)
    {
        Describe(state, preferences);
        var ac = state.IsAcPowered;
        var threshold = state.EnergySaverThresholdPercent;
        if (ac || _threshold != threshold)
        {
            _manualSaverOnDc = null;
            _threshold = threshold;
        }

        // Retain just the current session's logical mode across transient firmware readings.
        var current = _mode ?? state.SelectedPerformanceModeKey;
        var saving = current == Battery;
        if (ac || !preferences.SyncWindowsEnergySaver)
        {
            ReleaseWindowsSaver();
        }

        var enter = request == WorkerCommandType.EnterBatterySaver;
        var exit = request == WorkerCommandType.ExitBatterySaver;
        if (enter && ac)
        {
            throw new InvalidOperationException(ResourceStringService.GetString(
                "Battery.EnergySaver.RequiresBattery", "Power Saver is only available on battery."));
        }

        if (request == Battery || (exit && !saving) || (saving && request == HotkeyActionType.CyclePerformanceMode))
        {
            return state;
        }

        if (request is not null || !ac)
        {
            _recovery = null;
        }
        else if (Recovery is not null)
        {
            // AC, charge and Windows saver notifications can all describe the same plug-in.
            return DescribeSnapshot(state, preferences);
        }

        var automatic = threshold == AutoSwitchAlwaysThreshold ||
            (threshold > 0 && (state.BatteryLevelPercent < 0 ? saving : state.BatteryLevelPercent <= threshold));
        var target = request switch
        {
            WorkerCommandType.EnterBatterySaver => Battery,
            HotkeyActionType.CyclePerformanceMode => GetNextCyclePerformanceModeKey(current, preferences.PerformanceModeCycleKeys),
            null when !ac && (_manualSaverOnDc ?? automatic) => Battery,
            null or WorkerCommandType.ExitBatterySaver when saving => NormalizePerformanceModeCycleKeys(preferences.PerformanceModeCycleKeys)[0],
            _ => request ?? current
        };

        var enteringSaver = target == Battery;
        var raw = enteringSaver ? Battery : ResolveRawPerformanceModeKey(target, ac);
        var changed = current != target;
        var updated = state;
        if (changed || raw != state.PerformanceModeKey)
        {
            updated = setHardware(raw);
            if (ac && saving && request is null)
            {
                _recovery = new AcRecovery(++_recoveryVersion, raw, _now());
            }

            if (changed)
            {
                showOsd(new BuiltInOsdDefinition(GetPerformanceModeLabel(raw), GetPerformanceModeOsdAssetKey(raw)));
            }
        }

        _mode = target;
        if (!ac && (enter || (saving && request is not null)))
        {
            _manualSaverOnDc = enteringSaver;
        }

        if (!ac && preferences.SyncWindowsEnergySaver)
        {
            SyncWindowsSaver(enteringSaver);
        }

        return Describe(updated, preferences);
    }
}
