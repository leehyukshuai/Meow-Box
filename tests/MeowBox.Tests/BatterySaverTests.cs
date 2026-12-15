using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using MeowBox.Controller.Services;
using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using MeowBox.Worker.Services;
using Xunit;
using static MeowBox.Core.Models.BatteryControlCatalog;

namespace MeowBox.Tests;

public sealed class BatterySaverTests
{
    private readonly AppPreferences _preferences = new() { SwitchToBatteryModeOnDcThresholdPercent = 60 };
    private readonly BatterySaverCoordinator _coordinator;
    private readonly List<string> _writes = [];
    private readonly List<BuiltInOsdDefinition> _osds = [];
    private BatteryControlState _state = new() { Supported = true, BatteryLevelPercent = 61 };
    private readonly List<bool> _windowsWrites = [];

    public BatterySaverTests()
    {
        _coordinator = new BatterySaverCoordinator(mode =>
        {
            _writes.Add(mode);
            return new BatteryControlState
            {
                Supported = true,
                PerformanceModeKey = mode,
                SelectedPerformanceModeKey = ResolveSelectedPerformanceModeKey(mode),
                IsBatterySaverEnabled = mode == Battery,
                IsAcPowered = _state.IsAcPowered,
                ChargeLimitPercent = _state.ChargeLimitPercent,
                BatteryLevelPercent = _state.BatteryLevelPercent
            };
        }, RecordWindowsWrite, _osds.Add);
    }

    private bool RecordWindowsWrite(bool enabled)
    {
        _windowsWrites.Add(enabled);
        return true;
    }

    private void Apply(string? request = null)
    {
        _state = _coordinator.Apply(_state, _preferences, request);
        Assert.Equal(_state.PerformanceModeKey == Battery, _state.IsBatterySaverEnabled);
    }

    [Fact]
    public void DefaultCyclesHaveIndependentFourModeLists()
    {
        Assert.Equal([Silent, Smart, Extreme, Battery], _preferences.AcPerformanceCycle.Select(item => item.Key));
        Assert.Equal([true, true, true, false], _preferences.AcPerformanceCycle.Select(item => item.Enabled));
        Assert.Equal([Silent, Smart, Extreme, Battery], _preferences.DcPerformanceCycle.Select(item => item.Key));
        Assert.All(_preferences.DcPerformanceCycle, item => Assert.True(item.Enabled));
    }

    [Theory]
    [InlineData(Silent, Silent)]
    [InlineData(Smart, Smart)]
    [InlineData(Extreme, Turbo)]
    public async Task DashboardEntersSaverAndSwitchesDirectlyToChosenMode(string mode, string raw)
    {
        var enter = WorkerRequest.ForPerformanceMode(Battery);
        Assert.Equal(WorkerCommandType.EnterBatterySaver, enter.Command);
        Apply(enter.Command);
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal(Battery, _state.SelectedPerformanceModeKey);

        _state.BatteryLevelPercent = 10;
        var select = WorkerRequest.ForPerformanceMode(mode);
        Assert.Equal(WorkerCommandType.SetPerformanceMode, select.Command);
        Apply(select.PerformanceModeKey);
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal(mode, _state.SelectedPerformanceModeKey);
        Assert.Equal([Battery, raw], _writes);
        Assert.Equal([true, false], _windowsWrites);
        Assert.Equal([BuiltInOsdAsset.PerformanceBattery, GetPerformanceModeOsdAssetKey(raw)],
            _osds.Select(osd => osd.AssetKey));
    }

    [Fact]
    public void CycleKeepsOnlyEnabledRegularModesInOrder()
    {
        Assert.Equal([Silent, Smart, Extreme], PerformanceModeCycleOptionOrder);
        Assert.Equal([Smart, Extreme, Silent], NormalizePerformanceModeCycleKeys([Smart, Extreme, Battery, Silent, Smart]));
        Assert.Equal(PerformanceModeCycleOptionOrder, NormalizePerformanceModeCycleKeys([Battery]));
        _preferences.AcPerformanceCycle = CreateCycle(false, enabled: [Smart, Extreme]);
        _preferences.DcPerformanceCycle = CreateCycle(true, enabled: [Smart, Extreme]);
        Assert.Equal(Smart, GetNextCyclePerformanceModeKey(Silent, _preferences, true));
        Assert.Equal(Extreme, GetNextCyclePerformanceModeKey(Smart, _preferences, false));
        Assert.Equal(Smart, GetNextCyclePerformanceModeKey(Extreme, _preferences, true));
        Assert.Equal(Battery, GetNextCyclePerformanceModeKey(Extreme, _preferences, false));
        _preferences.DcPerformanceCycle[^1] = new(Battery, false);
        Assert.Equal(Smart, GetNextCyclePerformanceModeKey(Extreme, _preferences, false));
        Apply(Battery);
        Assert.Empty(_writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CycleAlwaysExitsAutomaticSaverToFirstCheckedRegularMode(bool includeSaver)
    {
        _preferences.DcPerformanceCycle = CreateCycle(includeSaver, enabled: [Smart, Silent]);
        _state.BatteryLevelPercent = 60;
        Apply();
        await _coordinator.Synchronization;
        Apply(HotkeyActionType.CyclePerformanceMode);
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal(Smart, _state.PerformanceModeKey);
        Assert.Equal([Battery, Smart], _writes);
        Assert.Equal([true, false], _windowsWrites);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DcCycleIncludesSaverLastAndReleasesItOnWrap(bool sync)
    {
        _preferences.SyncWindowsEnergySaver = sync;
        _state.PerformanceModeKey = Silent;
        foreach (var expected in new[] { Smart, Turbo, Battery, Silent })
        {
            Apply(HotkeyActionType.CyclePerformanceMode);
            Apply();
            Assert.Equal(expected, _state.PerformanceModeKey);
            await _coordinator.Synchronization;
        }
        Assert.Equal([Smart, Turbo, Battery, Silent], _writes);
        Assert.Equal(sync ? [true, false] : Array.Empty<bool>(), _windowsWrites);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualEntryHoldsAboveThresholdUntilExit(bool sync)
    {
        _preferences.SyncWindowsEnergySaver = sync;
        _preferences.DcPerformanceCycle = CreateCycle(true, enabled: [Extreme, Smart]);
        Apply(WorkerCommandType.EnterBatterySaver);
        Assert.Equal(BuiltInOsdAsset.PerformanceBattery, Assert.Single(_osds).AssetKey);
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([Battery], _writes);
        Assert.Equal(sync ? [true] : Array.Empty<bool>(), _windowsWrites);
        _state.BatteryLevelPercent = 10;
        Apply(WorkerCommandType.ExitBatterySaver);
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([Battery, Turbo], _writes);
        Assert.Equal(BuiltInOsdAsset.PerformanceTurbo, _osds.Last().AssetKey);
        Assert.Equal(sync ? [true, false] : Array.Empty<bool>(), _windowsWrites);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcCycleKeepsHardwareSaverWhenWindowsDeclinesAndReleasesOnWrap(bool throws)
    {
        var errors = new List<string>();
        _preferences.AcPerformanceCycle = CreateCycle(true, [Silent, Extreme, Smart], [Extreme, Smart]);
        _state.IsAcPowered = true;
        var coordinator = new BatterySaverCoordinator(mode =>
        {
            _writes.Add(mode);
            return _state;
        }, enabled =>
        {
            _windowsWrites.Add(enabled);
            if (enabled && throws)
            {
                throw new InvalidOperationException("AC unsupported");
            }
            return !enabled;
        }, _osds.Add, reportError: errors.Add);
        _state = coordinator.Apply(_state, _preferences, HotkeyActionType.CyclePerformanceMode);
        Assert.Equal(Battery, _state.SelectedPerformanceModeKey);
        await coordinator.Synchronization;
        coordinator.OnAcConnected();
        coordinator.Apply(_state, _preferences);
        Assert.Equal(Battery, coordinator.DescribeSnapshot(new(), _preferences).PerformanceModeKey);
        coordinator.Apply(_state, _preferences, HotkeyActionType.CyclePerformanceMode);
        await coordinator.Synchronization;
        Assert.Equal([Battery, Beast], _writes);
        Assert.Equal([true, false], _windowsWrites);
        Assert.Empty(errors);
        Assert.Equal(2, _osds.Count);
    }

    [Fact]
    public async Task UnplugAtLowChargeRetriesWindowsAfterAcDeclineWithoutAnotherOsd()
    {
        _state.IsAcPowered = true;
        _state.BatteryLevelPercent = 20;
        var coordinator = new BatterySaverCoordinator(mode =>
        {
            _writes.Add(mode);
            return _state;
        }, enabled =>
        {
            _windowsWrites.Add(enabled);
            return !_state.IsAcPowered;
        }, _osds.Add);
        coordinator.Apply(_state, _preferences, WorkerCommandType.EnterBatterySaver);
        await coordinator.Synchronization;
        _state.IsAcPowered = false;
        coordinator.Apply(_state, _preferences);
        await coordinator.Synchronization;
        Assert.Equal([Battery], _writes);
        Assert.Equal([true, true], _windowsWrites);
        Assert.Single(_osds);
    }

    [Theory]
    [InlineData(61, 60, Silent)]
    [InlineData(60, 60, Battery)]
    [InlineData(10, 60, Battery)]
    [InlineData(100, AutoSwitchAlwaysThreshold, Battery)]
    public async Task PowerEdgesChooseFirstCheckedModeUnlessDcThresholdWins(int level, int threshold, string dc)
    {
        _preferences.AcPerformanceCycle = CreateCycle(false, [Silent, Extreme, Smart], [Smart, Extreme]);
        _preferences.DcPerformanceCycle = CreateCycle(false, [Smart, Silent, Extreme], [Silent, Extreme]);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = threshold;
        Apply(Smart);
        await _coordinator.Synchronization;
        _state.IsAcPowered = true;
        Apply();
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal(Beast, _state.PerformanceModeKey);
        _state.IsAcPowered = false;
        _state.BatteryLevelPercent = level;
        Apply();
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal(dc, _state.PerformanceModeKey);
        Assert.Equal([Beast, dc], _writes);
        Assert.Equal([BuiltInOsdAsset.PerformanceBeast, GetPerformanceModeOsdAssetKey(dc)], _osds.Select(osd => osd.AssetKey));
        _state.IsAcPowered = true;
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal(Beast, _state.PerformanceModeKey);
        Assert.Equal(dc == Battery ? [true, false] : Array.Empty<bool>(), _windowsWrites);
    }

    [Fact]
    public async Task ManualSaverEndsOnAcAndDoesNotPersistAfterUnplug()
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchNeverThreshold;
        Apply(WorkerCommandType.EnterBatterySaver);
        await _coordinator.Synchronization;
        _state.IsAcPowered = true;
        Apply();
        await _coordinator.Synchronization;
        _state.IsAcPowered = false;
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([Battery, Silent], _writes);
        Assert.Equal([true, false], _windowsWrites);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualEntryOnAcSurvivesPowerNotificationsUntilExit(bool sync)
    {
        _preferences.SyncWindowsEnergySaver = sync;
        _state.IsAcPowered = true;
        Apply(WorkerCommandType.EnterBatterySaver);
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal(Battery, _state.PerformanceModeKey);
        Apply(WorkerCommandType.ExitBatterySaver);
        await _coordinator.Synchronization;
        Assert.Equal([Battery, Silent], _writes);
        Assert.Equal(2, _osds.Count);
        Assert.Equal(sync ? [true, false] : Array.Empty<bool>(), _windowsWrites);
    }

    [Theory]
    [InlineData(Silent, Silent)]
    [InlineData(Smart, Smart)]
    [InlineData(Extreme, Turbo)]
    public async Task ExplicitModeChoiceReleasesSaverAndHoldsOnDc(string mode, string raw)
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        await _coordinator.Synchronization;
        Apply(mode);
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([Battery, raw], _writes);
        Assert.Equal([true, false], _windowsWrites);
        Assert.Equal(GetPerformanceModeOsdAssetKey(raw), _osds.Last().AssetKey);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(30)]
    [InlineData(40)]
    [InlineData(50)]
    [InlineData(60)]
    public async Task CrossingThresholdEntersOnce(int threshold)
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = threshold;
        _state.BatteryLevelPercent = threshold + 1;
        Apply(Silent);
        await _coordinator.Synchronization;
        _state.BatteryLevelPercent = threshold;
        Apply();
        _state.BatteryLevelPercent--;
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([Silent, Battery], _writes);
        Assert.Equal(0x000A, GetPerformanceRawCode(_writes.Last()));
        Assert.Equal([true], _windowsWrites);
        Assert.Equal([BuiltInOsdAsset.PerformanceSilent, BuiltInOsdAsset.PerformanceBattery],
            _osds.Select(osd => osd.AssetKey));
    }

    [Theory]
    [InlineData("manual", Silent, Silent)]
    [InlineData("manual", Extreme, Turbo)]
    [InlineData("plug", Smart, Smart)]
    [InlineData("plug", Extreme, Beast)]
    [InlineData("lower", Silent, Silent)]
    [InlineData("lower", Smart, Smart)]
    [InlineData("never", Extreme, Turbo)]
    public async Task AllExitsUseFirstCheckedModeAndSyncOnlyTransitions(string source, string first, string raw)
    {
        _state.BatteryLevelPercent = 90;
        _preferences.AcPerformanceCycle = CreateCycle(false, enabled: [first]);
        _preferences.DcPerformanceCycle = CreateCycle(true, enabled: [first]);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([true], _windowsWrites);
        _state.IsAcPowered = source == "plug";
        if (source is "lower" or "never")
        {
            _preferences.SwitchToBatteryModeOnDcThresholdPercent = source == "lower" ? 60 : AutoSwitchNeverThreshold;
        }

        Apply(source == "manual" ? WorkerCommandType.ExitBatterySaver : null);
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([Battery, raw], _writes);
        Assert.Equal([true, false], _windowsWrites);
        Assert.Equal(first, _state.SelectedPerformanceModeKey);
        Assert.Equal([BuiltInOsdAsset.PerformanceBattery, GetPerformanceModeOsdAssetKey(raw)],
            _osds.Select(osd => osd.AssetKey));
    }

    [Theory]
    [InlineData("power")]
    [InlineData("brief")]
    [InlineData("threshold")]
    public void ExitHoldsThroughManualSwitchesAndReloadUntilRearmed(string source)
    {
        _state.BatteryLevelPercent = 25;
        Apply();
        Apply(WorkerCommandType.ExitBatterySaver);
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Apply(Smart);
        _state.BatteryLevelPercent = 15;
        _preferences.PreferredChargeLimitPercent = 80;
        Apply();
        Assert.Equal(Smart, _state.PerformanceModeKey);
        Assert.Equal(60, _preferences.SwitchToBatteryModeOnDcThresholdPercent);
        if (source == "power")
        {
            _state.IsAcPowered = true;
            Apply();
            _state.IsAcPowered = false;
        }
        else if (source == "brief")
        {
            _coordinator.OnAcConnected();
        }
        else
        {
            _preferences.SwitchToBatteryModeOnDcThresholdPercent = 30;
        }

        Apply();
        Assert.Equal(Battery, _state.PerformanceModeKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisabledSyncNeverWritesEvenOnSaverEntryAndExit(bool plug)
    {
        _preferences.SyncWindowsEnergySaver = false;
        _state.BatteryLevelPercent = 10;
        Apply();
        await _coordinator.Synchronization;
        _state.IsAcPowered = plug;
        Apply(plug ? null : WorkerCommandType.ExitBatterySaver);
        await _coordinator.Synchronization;
        Assert.Equal([Battery, Silent], _writes);
        Assert.Empty(_windowsWrites);
    }

    [Fact]
    public async Task DisablingSyncReleasesSaverImmediatelyAndNeverReenablesIt()
    {
        _preferences.SyncWindowsEnergySaver = false;
        _state.BatteryLevelPercent = 10;
        Apply();
        _preferences.SyncWindowsEnergySaver = true;
        Apply();
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([true], _windowsWrites);
        _preferences.SyncWindowsEnergySaver = false;
        Apply();
        await _coordinator.Synchronization;
        Assert.True(_state.IsBatterySaverEnabled);
        Assert.Equal([true, false], _windowsWrites);

        Apply();
        _state.IsAcPowered = true;
        Apply();
        Apply(HotkeyActionType.CyclePerformanceMode);
        _state.IsAcPowered = false;
        Apply();
        Apply(WorkerCommandType.ExitBatterySaver);
        await _coordinator.Synchronization;
        Assert.Equal([true, false], _windowsWrites);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcRetriesAnUnconfirmedReleaseEvenAfterSyncIsDisabled(bool confirmedOn)
    {
        var coordinator = new BatterySaverCoordinator(mode => new BatteryControlState
        {
            Supported = true, PerformanceModeKey = mode, BatteryLevelPercent = 10
        }, enabled =>
        {
            _windowsWrites.Add(enabled);
            return enabled ? confirmedOn : _windowsWrites.Count > 2;
        }, _osds.Add);
        _state.BatteryLevelPercent = 10;
        _state = coordinator.Apply(_state, _preferences);
        await coordinator.Synchronization;
        _preferences.SyncWindowsEnergySaver = false;
        coordinator.Apply(_state, _preferences);
        await coordinator.Synchronization;
        Assert.Equal([true, false], _windowsWrites);

        _state.IsAcPowered = true;
        coordinator.OnAcConnected();
        coordinator.Apply(_state, _preferences);
        await coordinator.Synchronization;
        _state.IsAcPowered = true;
        coordinator.OnAcConnected();
        coordinator.Apply(_state, _preferences);
        await coordinator.Synchronization;
        Assert.Equal([true, false, false], _windowsWrites);
    }

    [Theory]
    [InlineData(true, Silent)]
    [InlineData(false, Silent)]
    [InlineData(true, Smart)]
    [InlineData(false, Smart)]
    [InlineData(false, Battery)]
    public async Task UnplugAtFullChargeSilentlyCorrectsFirmwareDrift(bool sync, string firmwareMode)
    {
        _preferences.SyncWindowsEnergySaver = sync;
        _preferences.AcPerformanceCycle = CreateCycle(false, enabled: [Extreme, Smart]);
        _state.BatteryLevelPercent = 100;
        _state.IsAcPowered = true;
        _state.PerformanceModeKey = Silent;
        Apply();
        _state.IsAcPowered = false;
        _state.PerformanceModeKey = firmwareMode;
        Apply();
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.Equal(firmwareMode == Silent ? Array.Empty<string>() : [Silent], _writes);
        Assert.Empty(_windowsWrites);
        Assert.Empty(_osds);
    }

    [Fact]
    public async Task DesiredModeSurvivesRepeatedDriftAndRemainsAuthoritativeAfterVerification()
    {
        var readings = new Queue<string>([Smart, Smart, Smart, Silent, Silent]);
        var snapshots = new List<string>();
        BatteryControlState Hardware(string raw) => new() { Supported = true, IsAcPowered = true, PerformanceModeKey = raw };
        BatterySaverCoordinator coordinator = null!;
        coordinator = new BatterySaverCoordinator(mode =>
        {
            _writes.Add(mode);
            return Hardware(mode);
        }, RecordWindowsWrite, _osds.Add, () =>
        {
            var raw = readings.Dequeue();
            snapshots.Add(coordinator.DescribeSnapshot(Hardware(raw), _preferences).PerformanceModeKey);
            return Hardware(raw);
        }, verificationDelayMs: 0);

        var accepted = coordinator.Apply(Hardware(Battery), _preferences, Silent);
        Assert.Equal(Silent, accepted.PerformanceModeKey);
        await coordinator.Synchronization;
        Assert.Empty(readings);
        Assert.All(snapshots, mode => Assert.Equal(Silent, mode));
        var late = coordinator.DescribeSnapshot(Hardware(Smart), _preferences);
        Assert.Equal(accepted.PerformanceModeVersion, late.PerformanceModeVersion);
        Assert.Equal(Silent, late.PerformanceModeKey);
        Assert.Equal([Silent, Silent, Silent, Silent], _writes);
        Assert.Equal(BuiltInOsdAsset.PerformanceSilent, Assert.Single(_osds).AssetKey);
    }

    [Fact]
    public async Task AcVerificationRetriesOnlyUnconfirmedWindowsRelease()
    {
        var ac = false;
        var raw = Smart;
        BatteryControlState Read() => new() { Supported = true, IsAcPowered = ac, PerformanceModeKey = raw };
        var coordinator = new BatterySaverCoordinator(mode =>
        {
            raw = mode;
            return Read();
        }, enabled =>
        {
            _windowsWrites.Add(enabled);
            return enabled || _windowsWrites.Count > 2;
        }, _osds.Add, Read, verificationDelayMs: 0);
        coordinator.Apply(Read(), _preferences, WorkerCommandType.EnterBatterySaver);
        await coordinator.Synchronization;
        ac = true;
        coordinator.Apply(Read(), _preferences);
        await coordinator.Synchronization;
        Assert.Equal(Silent, raw);
        Assert.Equal([true, false, false], _windowsWrites);
        Assert.Equal(2, _osds.Count);
    }

    [Fact]
    public async Task BlockedHardwareCannotDelaySelectionsOrRollBackANewerVersion()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        var coordinator = new BatterySaverCoordinator(mode =>
        {
            _writes.Add(mode);
            if (mode == Battery)
            {
                started.SetResult();
                release.Wait(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException("obsolete");
            }

            return new BatteryControlState { Supported = true, PerformanceModeKey = mode };
        }, RecordWindowsWrite, _osds.Add, reportError: errors.Add);
        try
        {
            coordinator.Apply(_state, _preferences, WorkerCommandType.EnterBatterySaver);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var version = coordinator.Version;
            coordinator.Apply(_state, _preferences, HotkeyActionType.CyclePerformanceMode);
            coordinator.Apply(_state, _preferences, HotkeyActionType.CyclePerformanceMode);
            Assert.Equal(version + 2, coordinator.Version);
            Assert.Equal(Smart, coordinator.DescribeSnapshot(new(), _preferences).PerformanceModeKey);
            Assert.Equal([BuiltInOsdAsset.PerformanceBattery, BuiltInOsdAsset.PerformanceSilent,
                BuiltInOsdAsset.PerformanceSmart], _osds.Select(osd => osd.AssetKey));
            Assert.False(coordinator.Synchronization.IsCompleted);
        }
        finally
        {
            release.Set();
            await coordinator.Synchronization;
        }
        Assert.Equal([Battery, Smart], _writes);
        Assert.Empty(errors);
        Assert.Empty(_windowsWrites);
        Assert.Equal(Smart, coordinator.DescribeSnapshot(new(), _preferences).PerformanceModeKey);
    }

    [Fact]
    public async Task ExtremeFollowsPowerSourceWithoutAnnouncingAnotherSelection()
    {
        _preferences.AcPerformanceCycle = CreateCycle(false, enabled: [Extreme]);
        _preferences.DcPerformanceCycle = CreateCycle(true, enabled: [Extreme]);
        _state.IsAcPowered = true;
        Apply(Extreme);
        await _coordinator.Synchronization;
        _state.IsAcPowered = false;
        Apply();
        await _coordinator.Synchronization;
        _state.IsAcPowered = true;
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([Beast, Turbo, Beast], _writes);
        Assert.Equal(BuiltInOsdAsset.PerformanceBeast, Assert.Single(_osds).AssetKey);
    }

    [Theory]
    [InlineData(true, Beast)]
    [InlineData(false, Turbo)]
    public async Task ThreeRapidCyclesAnnounceInlineAndIgnoreStaleFirmwareReads(bool ac, string extreme)
    {
        _preferences.DcPerformanceCycle[^1] = new(Battery, false);
        _state.IsAcPowered = ac;
        _state.PerformanceModeKey = Silent;
        foreach (var mode in new[] { Smart, extreme, Silent })
        {
            // The previous write hasn't settled yet. The next key must use the accepted selection.
            _state.PerformanceModeKey = Silent;
            Apply(HotkeyActionType.CyclePerformanceMode);
            Assert.Equal(mode, _state.PerformanceModeKey);
            Assert.Equal(GetPerformanceModeOsdAssetKey(mode), _osds.Last().AssetKey);
        }

        await _coordinator.Synchronization;
        Assert.Equal(Silent, _writes.Last());
        _state.PerformanceModeKey = extreme;
        Apply();
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.Equal(3, _osds.Count);
        Assert.Equal(PerformanceModeCycleOptionOrder, _preferences.GetPerformanceCycle(ac).Where(item => item.Enabled).Select(item => item.Key));
        Assert.Empty(_windowsWrites);
    }

    [Fact]
    public async Task SlowWindowsVerificationDoesNotBlockOsdOrQueueStaleOverrides()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new BatterySaverCoordinator(mode => new BatteryControlState
        {
            Supported = true, PerformanceModeKey = mode, BatteryLevelPercent = 15
        }, enabled =>
        {
            _windowsWrites.Add(enabled);
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return true;
        }, _osds.Add);
        _state.BatteryLevelPercent = 15;
        try
        {
            _state = coordinator.Apply(_state, _preferences);
            Assert.Equal(BuiltInOsdAsset.PerformanceBattery, Assert.Single(_osds).AssetKey);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            _state = coordinator.Apply(_state, _preferences, WorkerCommandType.ExitBatterySaver);
            _preferences.SwitchToBatteryModeOnDcThresholdPercent = 30;
            _state = coordinator.Apply(_state, _preferences);
            _state = coordinator.Apply(_state, _preferences, WorkerCommandType.ExitBatterySaver);
            _state = coordinator.Apply(_state, _preferences, HotkeyActionType.CyclePerformanceMode);
            Assert.Equal(Smart, _state.PerformanceModeKey);
            Assert.Equal(5, _osds.Count);
            Assert.False(coordinator.Synchronization.IsCompleted);
        }
        finally
        {
            release.Set();
            await coordinator.Synchronization;
        }

        Assert.Equal([true, false], _windowsWrites);
    }

    [Fact]
    public async Task FailedCurrentWriteRollsBackToConfirmedHardwareWithoutAnotherOsd()
    {
        var errors = new List<string>();
        var coordinator = new BatterySaverCoordinator(
            _ => throw new InvalidOperationException("failed"), RecordWindowsWrite, _osds.Add,
            () => new BatteryControlState { Supported = true, PerformanceModeKey = Silent }, errors.Add);
        var accepted = coordinator.Apply(_state, _preferences, WorkerCommandType.EnterBatterySaver);
        Assert.Equal(Battery, accepted.PerformanceModeKey);
        await coordinator.Synchronization;
        Assert.Equal(Silent, coordinator.DescribeSnapshot(new(), _preferences).PerformanceModeKey);
        Assert.True(coordinator.Version > accepted.PerformanceModeVersion);
        Assert.Equal("failed", Assert.Single(errors));
        Assert.Single(_osds);
        Assert.Empty(_windowsWrites);
    }

    [Fact]
    public async Task FailedVerificationReadDoesNotUndoACommittedSelection()
    {
        var errors = new List<string>();
        var coordinator = new BatterySaverCoordinator(
            mode => new BatteryControlState { Supported = true, PerformanceModeKey = mode },
            RecordWindowsWrite, _osds.Add, () => throw new InvalidOperationException("read"), errors.Add,
            verificationDelayMs: 0);
        var accepted = coordinator.Apply(_state, _preferences, Silent);
        await coordinator.Synchronization;
        Assert.Equal(Silent, coordinator.DescribeSnapshot(new(), _preferences).PerformanceModeKey);
        Assert.Equal(accepted.PerformanceModeVersion, coordinator.Version);
        Assert.Equal("read", Assert.Single(errors));
        Assert.Single(_osds);
    }

    [Fact]
    public void UnknownLevelKeepsExistingStateAndAlwaysWorksEvenWithoutALevel()
    {
        _state.BatteryLevelPercent = -1;
        Apply();
        Assert.False(_state.IsBatterySaverEnabled);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        Assert.True(_state.IsBatterySaverEnabled);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = 60;
        Apply();
        Assert.True(_state.IsBatterySaverEnabled);
        _state.IsAcPowered = true;
        Apply();
        Assert.False(_state.IsBatterySaverEnabled);
    }

    [Fact]
    public void PowerServiceOnlyImportsNotificationsFromPowerProfileApi()
    {
        var imports = typeof(WindowsPowerModeService)
            .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Select(method => method.GetCustomAttribute<DllImportAttribute>())
            .Where(import => string.Equals(import?.Value, "powrprof.dll", StringComparison.OrdinalIgnoreCase))
            .Select(import => import!.EntryPoint)
            .Order();
        Assert.Equal(["PowerSettingRegisterNotification", "PowerSettingUnregisterNotification"], imports);
    }

    [Theory]
    [InlineData(Battery, BuiltInOsdAsset.PerformanceBattery)]
    [InlineData(Silent, BuiltInOsdAsset.PerformanceSilent)]
    [InlineData(Smart, BuiltInOsdAsset.PerformanceSmart)]
    [InlineData(Extreme, BuiltInOsdAsset.PerformanceBeast)]
    [InlineData(Beast, BuiltInOsdAsset.PerformanceBeast)]
    [InlineData(Turbo, BuiltInOsdAsset.PerformanceTurbo)]
    public void OsdAssetMatchesMode(string mode, string asset) =>
        Assert.Equal(asset, GetPerformanceModeOsdAssetKey(mode));

    [DllImport("user32.dll")]
    private static extern IntPtr GetSubMenu(IntPtr menu, int position);

    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern uint GetMenuItemID(IntPtr menu, int position);

    [DllImport("user32.dll")]
    private static extern uint GetMenuState(IntPtr menu, int item, uint flags);

    private static uint MenuFlags(IntPtr menu, int position) => GetMenuState(menu, position, 0x400); // MF_BYPOSITION

    private static int CheckedPosition(IntPtr menu) =>
        Assert.Single(Enumerable.Range(0, GetMenuItemCount(menu)), i => (MenuFlags(menu, i) & 8) != 0);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeTrayUsesSystemSubmenusAndEnablesAllModes(bool ac)
    {
        _state.IsAcPowered = ac;
        _state.BatteryLevelPercent = 20;
        _state.ChargeLimitPercent = 80;
        Apply();
        var opened = false;
        var exited = false;
        var limit = 0;
        using var menu = new TrayMenu(_state, _preferences, () => opened = true, Apply, _ => { }, p => limit = p, () => exited = true);
        Assert.Equal(7, GetMenuItemCount(menu.Handle));
        Assert.Equal(0x800u, MenuFlags(menu.Handle, 1) & 0x800);
        Assert.Equal(0x800u, MenuFlags(menu.Handle, 5) & 0x800);
        var modes = GetSubMenu(menu.Handle, 2);
        var thresholds = GetSubMenu(menu.Handle, 3);
        var charging = GetSubMenu(menu.Handle, 4);
        Assert.Equal(4, GetMenuItemCount(modes));
        Assert.Equal(7, GetMenuItemCount(thresholds));
        Assert.Equal(4, GetMenuItemCount(charging));
        Assert.All(new[] { 0, 1, 2, 3 }, i => Assert.Equal(0u, MenuFlags(modes, i) & 3));
        Assert.Equal(ac ? 1 : 3, CheckedPosition(modes));
        Assert.Equal(5, CheckedPosition(thresholds));
        Assert.Equal(1, CheckedPosition(charging));
        menu.Execute(0);
        Assert.False(opened || exited);
        menu.Execute(GetMenuItemID(menu.Handle, 0));
        Assert.True(opened);
        foreach (var (index, expected) in new[] { (0, 60), (1, 80), (2, 90), (3, 100) })
        {
            menu.Execute(GetMenuItemID(charging, index));
            Assert.Equal(expected, limit);
        }
        menu.Execute(GetMenuItemID(menu.Handle, 6));
        Assert.True(exited);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeTrayIncludesUncheckedModesInSourceOrderAndKeepsSaverLast(bool ac)
    {
        _state.IsAcPowered = ac;
        _preferences.AcPerformanceCycle = CreateCycle(false, [Battery, Extreme, Silent, Smart], [Extreme, Smart]);
        _preferences.DcPerformanceCycle = CreateCycle(true, [Smart, Extreme, Silent], [Silent]);
        var commands = new List<string>();
        using var menu = new TrayMenu(_state, _preferences, () => { }, commands.Add, _ => { }, _ => { }, () => { });
        var modes = GetSubMenu(menu.Handle, 2);
        for (var index = 0; index < GetMenuItemCount(modes); index++)
        {
            Assert.Equal(0u, MenuFlags(modes, index) & 3);
            menu.Execute(GetMenuItemID(modes, index));
        }
        Assert.Equal(ac ? [Extreme, Silent, Smart, WorkerCommandType.EnterBatterySaver]
            : new[] { Smart, Extreme, Silent, WorkerCommandType.EnterBatterySaver }, commands);
    }

    [Theory]
    [InlineData(0, Silent)]
    [InlineData(1, Smart)]
    [InlineData(2, Turbo)]
    public async Task TrayModeCommandsEnterAndLeaveManualSaver(int index, string raw)
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchNeverThreshold;
        Apply();
        using (var menu = new TrayMenu(_state, _preferences, () => { }, Apply, _ => { }, _ => { }, () => { }))
        {
            menu.Execute(GetMenuItemID(GetSubMenu(menu.Handle, 2), 3));
        }
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([Battery], _writes);
        using (var menu = new TrayMenu(_state, _preferences, () => { }, Apply, _ => { }, _ => { }, () => { }))
        {
            var modes = GetSubMenu(menu.Handle, 2);
            Assert.Equal(3, CheckedPosition(modes));
            menu.Execute(GetMenuItemID(modes, index));
        }
        Apply();
        await _coordinator.Synchronization;
        Assert.Equal([Battery, raw], _writes);
        Assert.Equal([true, false], _windowsWrites);
    }

    [Fact]
    public void LegacyKeysAloneSupplyOrderAndDefaultDcSaver()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var service = new AppConfigService(directory.FullName);
            File.WriteAllText(service.ConfigPath, """{"Preferences":{"PerformanceModeCycleKeys":["smart","battery","extreme"]}}""");
            var prefs = service.Load().Preferences;
            Assert.Equal([Smart, Extreme, Silent, Battery], prefs.AcPerformanceCycle.Select(item => item.Key));
            Assert.Equal([true, true, false, false], prefs.AcPerformanceCycle.Select(item => item.Enabled));
            Assert.Equal([Smart, Extreme, Silent, Battery], prefs.DcPerformanceCycle.Select(item => item.Key));
            Assert.Equal([true, true, false, true], prefs.DcPerformanceCycle.Select(item => item.Enabled));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyCycleMigratesToIndependentSourceListsAndSavesOnlyNewSchema(bool includeSaver)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var service = new AppConfigService(directory.FullName);
            File.WriteAllText(service.ConfigPath,
                $$$"""{"Preferences":{"EnableTrayQuickHub":true,"PreferredPerformanceModeKey":"extreme","PreferredDcPerformanceModeKey":"silent","PerformanceModeCycleKeys":["smart","battery","extreme"],"PerformanceModeCycleOrder":["smart","silent","extreme"],"IncludePowerSaverInCycle":{{{JsonSerializer.Serialize(includeSaver)}}}}}""");
            var ui = service.Load();
            var prefs = ui.Preferences;
            Assert.True(prefs.SyncWindowsEnergySaver);
            Assert.Equal([Smart, Silent, Extreme, Battery], prefs.AcPerformanceCycle.Select(item => item.Key));
            Assert.Equal([true, false, true, false], prefs.AcPerformanceCycle.Select(item => item.Enabled));
            Assert.Equal([Smart, Silent, Extreme, Battery], prefs.DcPerformanceCycle.Select(item => item.Key));
            Assert.Equal([true, false, true, includeSaver], prefs.DcPerformanceCycle.Select(item => item.Enabled));
            prefs.AcPerformanceCycle = CreateCycle(true, [Extreme, Smart, Silent], [Smart, Silent]);
            service.Save(ui);
            var json = File.ReadAllText(service.ConfigPath);
            Assert.DoesNotContain("EnableTrayQuickHub", json);
            Assert.DoesNotContain("PreferredPerformanceModeKey", json);
            Assert.DoesNotContain("PreferredDcPerformanceModeKey", json);
            Assert.DoesNotContain("PerformanceModeCycleKeys", json);
            Assert.DoesNotContain("PerformanceModeCycleOrder", json);
            Assert.DoesNotContain("IncludePowerSaverInCycle", json);
            var saved = service.Load().Preferences;
            Assert.Equal(prefs.AcPerformanceCycle, saved.AcPerformanceCycle);
            Assert.Equal(prefs.DcPerformanceCycle, saved.DcPerformanceCycle);
            Assert.Equal([Extreme, Smart, Silent, Battery], saved.AcPerformanceCycle.Select(item => item.Key));
            Assert.Equal([Smart, Silent, Extreme, Battery], saved.DcPerformanceCycle.Select(item => item.Key));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void TrayThresholdClicksPersistReevaluateAndSurvivePendingControllerEdits()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var service = new AppConfigService(directory.FullName);
            service.Save(new AppConfiguration { Preferences = _preferences });
            var writer = new ControllerConfigWriter(service);
            var ui = writer.Load();
            writer.SetBaseline(ui);
            ui.Preferences.ShowTrayIcon = false;
            ui.Preferences.SwitchToBatteryModeOnDcThresholdPercent = 30;
            var saveLater = writer.Capture(ui);
            _state.BatteryLevelPercent = 45;
            Apply();
            TrayMenu CreateMenu() => new(_state, _preferences, () => { }, Apply, percent =>
            {
                _preferences.SwitchToBatteryModeOnDcThresholdPercent = service.SetEnergySaverThreshold(percent);
                Apply();
            }, _ => { }, () => { });

            int[] thresholds = [0, 20, 30, 40, 50, 60, -1];
            for (var index = 0; index < thresholds.Length; index++)
            {
                using var menu = CreateMenu();
                menu.Execute(GetMenuItemID(GetSubMenu(menu.Handle, 3), index));
                using var updated = CreateMenu();
                Assert.Equal(index, CheckedPosition(GetSubMenu(updated.Handle, 3)));
                var threshold = thresholds[index];
                Assert.Equal(threshold, service.Load().Preferences.SwitchToBatteryModeOnDcThresholdPercent);
                Assert.Equal(threshold, _state.EnergySaverThresholdPercent);
                Assert.Equal(threshold == -1 || threshold >= 45, _state.IsBatterySaverEnabled);
            }

            Assert.True(saveLater());
            var disk = service.Load();
            Assert.False(disk.Preferences.ShowTrayIcon);
            Assert.Equal(AutoSwitchAlwaysThreshold, disk.Preferences.SwitchToBatteryModeOnDcThresholdPercent);
            using var final = CreateMenu();
            final.Execute(GetMenuItemID(GetSubMenu(final.Handle, 3), 0));
            Assert.False(_state.IsBatterySaverEnabled);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SixtyRoundTripsAndInvalidThresholdIsNormalized()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var service = new AppConfigService(directory.FullName);
            service.Save(new AppConfiguration { Preferences = _preferences });
            var json = File.ReadAllText(service.ConfigPath);
            Assert.Equal(60, JsonSerializer.Deserialize<AppConfiguration>(json)!.Preferences.SwitchToBatteryModeOnDcThresholdPercent);
            Assert.Equal(60, service.Load().Preferences.SwitchToBatteryModeOnDcThresholdPercent);
            service.Update(c => c.Preferences.SwitchToBatteryModeOnDcThresholdPercent = 61);
            Assert.Equal(AutoSwitchNeverThreshold, service.Load().Preferences.SwitchToBatteryModeOnDcThresholdPercent);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
