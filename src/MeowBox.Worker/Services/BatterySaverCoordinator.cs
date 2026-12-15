using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using static MeowBox.Core.Models.BatteryControlCatalog;

namespace MeowBox.Worker.Services;

// Called under WorkerHost's performance lock, including the hardware snapshot and preference write.
internal sealed class BatterySaverCoordinator(
    Func<string, BatteryControlState> setHardware,
    Action<bool> setWindowsSaver,
    Action<BuiltInOsdDefinition> showOsd)
{
    private int? _threshold;
    private bool _paused;
    private string? _restoreMode;

    public void OnAcConnected() => _paused = false;

    public BatteryControlState Describe(BatteryControlState state, AppPreferences preferences)
    {
        state.IsBatterySaverEnabled = state.PerformanceModeKey == Battery;
        state.EnergySaverThresholdPercent = preferences.SwitchToBatteryModeOnDcThresholdPercent;
        state.IsBatterySaverPaused = _paused && !state.IsAcPowered && !state.IsBatterySaverEnabled &&
            _threshold == state.EnergySaverThresholdPercent;
        state.SelectedPerformanceModeKey = _restoreMode ?? ResolveSelectedPerformanceModeKey(
            state.PerformanceModeKey, preferences.PreferredPerformanceModeKey);
        return state;
    }

    public BatteryControlState Apply(BatteryControlState state, AppPreferences preferences,
        string? request = null, string? startupMode = null)
    {
        var threshold = NormalizeBatteryModeOnDcThresholdPercent(preferences.SwitchToBatteryModeOnDcThresholdPercent);
        if (state.IsAcPowered || _threshold != threshold)
        {
            _paused = false;
            _threshold = threshold;
        }

        Describe(state, preferences);
        var active = state.IsBatterySaverEnabled || _restoreMode is not null;
        var selected = state.SelectedPerformanceModeKey;
        var belowThreshold = threshold == AutoSwitchAlwaysThreshold ||
            (threshold > 0 && (state.BatteryLevelPercent < 0 ? active : state.BatteryLevelPercent <= threshold));
        var paused = _paused;
        string target;

        if (request is null)
        {
            target = active || paused ? selected : startupMode ?? selected;
            if (!state.IsAcPowered && !paused && belowThreshold)
            {
                target = Battery;
            }
        }
        else if (request == WorkerCommandType.ExitBatterySaver)
        {
            target = selected;
            paused |= active && !state.IsAcPowered;
        }
        else
        {
            target = request == HotkeyActionType.CyclePerformanceMode
                ? GetNextCyclePerformanceModeKey(null, selected,
                    state.IsAcPowered, preferences.PerformanceModeCycleKeys)
                : NormalizeSelectedPerformanceModeKey(request);
            paused |= !state.IsAcPowered && (active || belowThreshold);
        }

        var raw = target == Battery ? Battery : ResolveRawPerformanceModeKey(target, state.IsAcPowered);
        var updated = state;
        if (raw != state.PerformanceModeKey)
        {
            try
            {
                updated = setHardware(raw);
            }
            catch
            {
                setWindowsSaver(state.IsBatterySaverEnabled);
                throw;
            }
        }

        // Keep the original selection across firmware resets and retries. A delayed
        // Windows acknowledgement must not reverse a successful Xiaomi command.
        _restoreMode = raw == Battery
            ? _restoreMode ?? NormalizeSelectedPerformanceModeKey(preferences.PreferredPerformanceModeKey)
            : null;
        _paused = paused;
        if (raw != state.PerformanceModeKey && (request is not null || raw == Battery || state.IsBatterySaverEnabled))
        {
            showOsd(new BuiltInOsdDefinition(GetPerformanceModeLabel(raw), GetPerformanceModeOsdAssetKey(raw)));
        }

        setWindowsSaver(raw == Battery);
        return Describe(updated, preferences);
    }
}
