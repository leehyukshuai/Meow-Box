using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using static MeowBox.Core.Models.BatteryControlCatalog;

namespace MeowBox.Worker.Services;

// WorkerHost serializes selection, hardware writes and delayed firmware checks.
internal sealed class BatterySaverCoordinator(
    Func<string, BatteryControlState> setHardware,
    Action<bool> setWindowsSaver,
    Action<BuiltInOsdDefinition> showOsd)
{
    private int? _threshold;
    private string? _mode;
    private bool _exitedOnDc;
    private bool _syncEnabled;
    private int _syncVersion;

    internal Task WindowsSync { get; private set; } = Task.CompletedTask;

    public void OnAcConnected() => _exitedOnDc = false;

    public static BatteryControlState Describe(BatteryControlState state, AppPreferences preferences)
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
            _exitedOnDc = false;
            _threshold = threshold;
        }

        // Retain just the current session's logical mode across transient firmware readings.
        var current = _mode ?? state.SelectedPerformanceModeKey;
        var saving = current == Battery;
        var exit = request == WorkerCommandType.ExitBatterySaver;
        if (request == Battery || (exit && !saving) || (saving && request is not null && !exit))
        {
            return state;
        }

        var shouldSave = !ac && !exit && !_exitedOnDc && (threshold == AutoSwitchAlwaysThreshold ||
            (threshold > 0 && (state.BatteryLevelPercent < 0 ? saving : state.BatteryLevelPercent <= threshold)));
        var target = request switch
        {
            HotkeyActionType.CyclePerformanceMode => GetNextCyclePerformanceModeKey(current, preferences.PerformanceModeCycleKeys),
            null when shouldSave => Battery,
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
            if (changed)
            {
                showOsd(new BuiltInOsdDefinition(GetPerformanceModeLabel(raw), GetPerformanceModeOsdAssetKey(raw)));
            }
        }

        _mode = target;
        if (exit && !ac)
        {
            _exitedOnDc = true;
        }

        var sync = preferences.SyncWindowsEnergySaver;
        if (!sync && _syncEnabled)
        {
            Interlocked.Increment(ref _syncVersion);
        }
        else if (sync && (saving != enteringSaver || (!_syncEnabled && enteringSaver)))
        {
            // Serialize WNF overrides independently of key handling. Skip superseded queued requests.
            var version = Interlocked.Increment(ref _syncVersion);
            WindowsSync = WindowsSync.ContinueWith(_ =>
            {
                if (version == Volatile.Read(ref _syncVersion))
                {
                    setWindowsSaver(enteringSaver);
                }
            }, TaskScheduler.Default);
        }

        _syncEnabled = sync;
        return Describe(updated, preferences);
    }
}
