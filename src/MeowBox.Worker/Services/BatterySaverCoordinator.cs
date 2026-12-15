using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using static MeowBox.Core.Models.BatteryControlCatalog;

namespace MeowBox.Worker.Services;

// Called under WorkerHost's performance lock, including the hardware snapshot and preference write.
internal sealed class BatterySaverCoordinator(
    Func<string, BatteryControlState> setHardware,
    Action<bool> setWindowsSaver)
{
    private int? _threshold;
    private bool? _manualSaver; // null follows the threshold, true/false applies for this DC cycle.
    private string _restoreMode = Smart;

    public void OnAcConnected() => _manualSaver = null;

    public BatteryControlState Apply(BatteryControlState state, AppPreferences preferences,
        string? request = null, string? startupMode = null)
    {
        var threshold = NormalizeBatteryModeOnDcThresholdPercent(preferences.SwitchToBatteryModeOnDcThresholdPercent);
        if (state.IsAcPowered || _threshold != threshold)
        {
            _manualSaver = null;
            _threshold = threshold;
        }

        var current = ResolveSelectedPerformanceModeKey(state.PerformanceModeKey);
        var active = current == Battery;
        var belowThreshold = threshold == AutoSwitchAlwaysThreshold ||
            (threshold > 0 && (state.BatteryLevelPercent < 0 ? active : state.BatteryLevelPercent <= threshold));
        var manual = _manualSaver;
        var target = current;

        if (request == HotkeyActionType.CyclePerformanceMode)
        {
            request = GetNextCyclePerformanceModeKey(state.PerformanceModeKey, current,
                state.IsAcPowered, preferences.PerformanceModeCycleKeys);
        }

        if (request == WorkerCommandType.ExitBatterySaver)
        {
            if (!active)
            {
                setWindowsSaver(false);
                return state;
            }

            request = _restoreMode;
        }

        if (request is null || (state.IsAcPowered && NormalizeSelectedPerformanceModeKey(request) == Battery))
        {
            if (!state.IsAcPowered && (manual ?? belowThreshold))
            {
                target = Battery;
            }
            else if (active)
            {
                target = _restoreMode;
            }
            else if (manual is null && startupMode is not null)
            {
                target = startupMode;
            }
        }
        else
        {
            target = NormalizeSelectedPerformanceModeKey(request);
            if (target == Battery)
            {
                manual = true;
            }
            else if (!state.IsAcPowered && (active || belowThreshold))
            {
                manual = false;
            }
        }

        var raw = ResolveRawPerformanceModeKey(target, state.IsAcPowered);
        var changed = raw != state.PerformanceModeKey;
        BatteryControlState? updated = null;
        try
        {
            if (changed)
            {
                updated = setHardware(raw);
            }

            setWindowsSaver(target == Battery);
        }
        catch
        {
            if (updated is not null)
            {
                setHardware(state.PerformanceModeKey);
            }

            if (changed)
            {
                setWindowsSaver(active);
            }

            throw;
        }

        if (!active && target == Battery)
        {
            _restoreMode = current;
        }

        _manualSaver = manual;
        return updated ?? state;
    }
}
