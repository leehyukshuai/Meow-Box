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
    private string? _manualDcMode;
    private string? _confirmedMode;

    public void OnAcConnected() => _manualDcMode = null;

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
            _manualDcMode = null;
            _threshold = threshold;
        }

        var autoSaver = !ac && (threshold == AutoSwitchAlwaysThreshold ||
            (threshold > 0 && (state.BatteryLevelPercent < 0 ? state.IsBatterySaverEnabled : state.BatteryLevelPercent <= threshold)));
        var target = request == HotkeyActionType.CyclePerformanceMode
            ? GetNextCyclePerformanceModeKey(state.SelectedPerformanceModeKey, ac, preferences.PerformanceModeCycleKeys)
            : request;
        if (request is not null && target is null)
        {
            return state;
        }

        target ??= _manualDcMode ?? (autoSaver ? Battery : GetPreferredPerformanceMode(preferences, ac));
        var raw = ResolveRawPerformanceModeKey(target, ac);
        var updated = state;
        if (raw != state.PerformanceModeKey)
        {
            try
            {
                updated = setHardware(raw);
            }
            catch
            {
                if (preferences.SyncWindowsEnergySaver)
                {
                    setWindowsSaver(state.IsBatterySaverEnabled);
                }

                throw;
            }

            // Firmware can temporarily change modes on AC/DC transitions. Restoring the
            // same confirmed target is a correction, not a new selection to announce.
            if (_confirmedMode != raw)
            {
                showOsd(new BuiltInOsdDefinition(GetPerformanceModeLabel(raw), GetPerformanceModeOsdAssetKey(raw)));
            }
        }

        _confirmedMode = updated.PerformanceModeKey;

        if (request is not null)
        {
            if (ac)
            {
                preferences.PreferredPerformanceModeKey = target;
            }
            else
            {
                if (target == Battery || state.IsBatterySaverEnabled || autoSaver || _manualDcMode is not null)
                {
                    _manualDcMode = target;
                }

                if (target != Battery)
                {
                    preferences.PreferredDcPerformanceModeKey = target;
                }
            }
        }

        if (preferences.SyncWindowsEnergySaver)
        {
            setWindowsSaver(raw == Battery);
        }

        return Describe(updated, preferences);
    }
}
