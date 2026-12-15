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
    private long _now;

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
        }, RecordWindowsWrite, _osds.Add, () => _now);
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
    public void PerformanceSelectorRequiresConfirmedDcOnlyForPowerSaver()
    {
        Assert.True(CanSelectPerformanceMode(Battery, false));
        Assert.False(CanSelectPerformanceMode(Battery, true));
        Assert.False(CanSelectPerformanceMode(Battery, null));
        foreach (var mode in new[] { Silent, Smart, Extreme })
        {
            Assert.True(CanSelectPerformanceMode(mode, false));
            Assert.True(CanSelectPerformanceMode(mode, true));
        }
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
        await _coordinator.WindowsSync;
        Assert.Equal(Battery, _state.SelectedPerformanceModeKey);

        _state.BatteryLevelPercent = 10;
        var select = WorkerRequest.ForPerformanceMode(mode);
        Assert.Equal(WorkerCommandType.SetPerformanceMode, select.Command);
        Apply(select.PerformanceModeKey);
        Apply();
        await _coordinator.WindowsSync;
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
        Assert.Equal(Smart, GetNextCyclePerformanceModeKey(Silent, [Battery, Smart, Extreme]));
        Assert.Equal(Extreme, GetNextCyclePerformanceModeKey(Smart, [Battery, Smart, Extreme]));
        Assert.Equal(Smart, GetNextCyclePerformanceModeKey(Extreme, [Battery, Smart, Extreme]));
        Apply(Battery);
        Assert.Empty(_writes);
    }

    [Fact]
    public async Task SaverStillLocksPerformanceHotkey()
    {
        _state.BatteryLevelPercent = 60;
        Apply();
        Apply(HotkeyActionType.CyclePerformanceMode);
        await _coordinator.WindowsSync;
        Assert.Equal(Battery, _state.PerformanceModeKey);
        Assert.Equal([Battery], _writes);
        Assert.Equal([true], _windowsWrites);
        Assert.Equal(BuiltInOsdAsset.PerformanceBattery, Assert.Single(_osds).AssetKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualEntryHoldsAboveThresholdUntilExit(bool sync)
    {
        _preferences.SyncWindowsEnergySaver = sync;
        _preferences.PerformanceModeCycleKeys = [Extreme, Smart];
        Apply(WorkerCommandType.EnterBatterySaver);
        Assert.Equal(BuiltInOsdAsset.PerformanceBattery, Assert.Single(_osds).AssetKey);
        Apply();
        Apply(HotkeyActionType.CyclePerformanceMode);
        await _coordinator.WindowsSync;
        Assert.Equal([Battery], _writes);
        Assert.Equal(sync ? [true] : Array.Empty<bool>(), _windowsWrites);
        _state.BatteryLevelPercent = 10;
        Apply(WorkerCommandType.ExitBatterySaver);
        Apply();
        await _coordinator.WindowsSync;
        Assert.Equal([Battery, Turbo], _writes);
        Assert.Equal(BuiltInOsdAsset.PerformanceTurbo, _osds.Last().AssetKey);
        Assert.Equal(sync ? [true, false] : Array.Empty<bool>(), _windowsWrites);
    }

    [Fact]
    public async Task ManualSaverEndsOnAcAndDoesNotPersistAfterUnplug()
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchNeverThreshold;
        Apply(WorkerCommandType.EnterBatterySaver);
        await _coordinator.WindowsSync;
        _state.IsAcPowered = true;
        Apply();
        _state.IsAcPowered = false;
        Apply();
        await _coordinator.WindowsSync;
        Assert.Equal([Battery, Silent], _writes);
        Assert.Equal([true, false], _windowsWrites);
    }

    [Fact]
    public async Task ManualEntryOnAcIsRejectedWithoutSideEffects()
    {
        _state.IsAcPowered = true;
        Assert.Throws<InvalidOperationException>(() => Apply(WorkerCommandType.EnterBatterySaver));
        await _coordinator.WindowsSync;
        Assert.Empty(_writes);
        Assert.Empty(_osds);
        Assert.Empty(_windowsWrites);
    }

    [Theory]
    [InlineData(Silent, Silent)]
    [InlineData(Smart, Smart)]
    [InlineData(Extreme, Turbo)]
    public async Task ExplicitModeChoiceReleasesSaverAndHoldsOnDc(string mode, string raw)
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        await _coordinator.WindowsSync;
        Apply(mode);
        Apply();
        await _coordinator.WindowsSync;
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
        _state.BatteryLevelPercent = threshold;
        Apply();
        _state.BatteryLevelPercent--;
        Apply();
        await _coordinator.WindowsSync;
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
        _preferences.PerformanceModeCycleKeys = [first, first == Silent ? Smart : Silent];
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        await _coordinator.WindowsSync;
        Assert.Equal([true], _windowsWrites);
        _state.IsAcPowered = source == "plug";
        if (source is "lower" or "never")
        {
            _preferences.SwitchToBatteryModeOnDcThresholdPercent = source == "lower" ? 60 : AutoSwitchNeverThreshold;
        }

        Apply(source == "manual" ? WorkerCommandType.ExitBatterySaver : null);
        Apply();
        await _coordinator.WindowsSync;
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
        _state.IsAcPowered = plug;
        Apply(plug ? null : WorkerCommandType.ExitBatterySaver);
        await _coordinator.WindowsSync;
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
        await _coordinator.WindowsSync;
        Assert.Equal([true], _windowsWrites);
        _preferences.SyncWindowsEnergySaver = false;
        Apply();
        await _coordinator.WindowsSync;
        Assert.True(_state.IsBatterySaverEnabled);
        Assert.Equal([true, false], _windowsWrites);

        Apply();
        _state.IsAcPowered = true;
        Apply();
        Apply(HotkeyActionType.CyclePerformanceMode);
        _state.IsAcPowered = false;
        Apply();
        Apply(WorkerCommandType.ExitBatterySaver);
        await _coordinator.WindowsSync;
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
        await coordinator.WindowsSync;
        _preferences.SyncWindowsEnergySaver = false;
        coordinator.Apply(_state, _preferences);
        await coordinator.WindowsSync;
        Assert.Equal([true, false], _windowsWrites);

        coordinator.OnAcConnected();
        await coordinator.WindowsSync;
        coordinator.OnAcConnected();
        await coordinator.WindowsSync;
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
        _preferences.PerformanceModeCycleKeys = [Extreme, Smart];
        _state.BatteryLevelPercent = 100;
        _state.IsAcPowered = true;
        _state.PerformanceModeKey = Silent;
        Apply();
        _state.IsAcPowered = false;
        _state.PerformanceModeKey = firmwareMode;
        Apply();
        Apply();
        await _coordinator.WindowsSync;
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.Equal(firmwareMode == Silent ? Array.Empty<string>() : [Silent], _writes);
        Assert.Empty(_windowsWrites);
        Assert.Empty(_osds);
    }

    [Fact]
    public async Task AcRecoveryHidesFirmwareDriftAndRepairsItWithoutRepeatedAnnouncements()
    {
        _preferences.PerformanceModeCycleKeys = [Silent, Smart];
        Apply(WorkerCommandType.EnterBatterySaver);
        await _coordinator.WindowsSync;
        _state.IsAcPowered = true;
        _state.PerformanceModeKey = Smart;
        _coordinator.OnAcConnected();
        Apply();
        var recovery = Assert.IsType<BatterySaverCoordinator.AcRecovery>(_coordinator.Recovery);

        BatteryControlState Snapshot(string raw) => _coordinator.DescribeSnapshot(new BatteryControlState
        {
            Supported = true, IsAcPowered = true, PerformanceModeKey = raw, ChargeLimitPercent = 80
        }, _preferences);

        foreach (var at in new[] { 0, 200, 300, 450, 600, 800, 1300 })
        {
            _now = at;
            if (at is 0 or 200 or 600)
            {
                _state.PerformanceModeKey = Smart;
                // Duplicate power broadcasts must neither start a new window nor write hardware.
                var count = _writes.Count;
                _coordinator.Apply(new BatteryControlState
                {
                    Supported = true, IsAcPowered = true, PerformanceModeKey = Smart
                }, _preferences);
                Assert.Equal(count, _writes.Count);
                Assert.Same(recovery, _coordinator.Recovery);
            }

            var snapshot = Snapshot(_state.PerformanceModeKey);
            Assert.Equal(Silent, snapshot.PerformanceModeKey);
            Assert.Equal(Silent, snapshot.SelectedPerformanceModeKey);
            Assert.False(snapshot.IsBatterySaverEnabled);
            Assert.Equal(80, snapshot.ChargeLimitPercent);
            if (at is 300 or 800 or 1300)
            {
                _coordinator.RecheckAcRecovery(recovery.Version, _state);
                _state.PerformanceModeKey = _writes.Last();
                Assert.Equal(Silent, _state.PerformanceModeKey);
            }
        }

        await _coordinator.WindowsSync;
        Assert.Equal([Battery, Silent, Silent, Silent], _writes);
        Assert.Equal([true, false], _windowsWrites);
        Assert.Equal([BuiltInOsdAsset.PerformanceBattery, BuiltInOsdAsset.PerformanceSilent],
            _osds.Select(osd => osd.AssetKey));
        _now = 1500;
        Assert.Null(_coordinator.Recovery);
        Assert.Equal(Smart, Snapshot(Smart).PerformanceModeKey);
    }

    [Theory]
    [InlineData(Smart)]
    [InlineData(HotkeyActionType.CyclePerformanceMode)]
    public void ManualSelectionCancelsStaleAcRepairsImmediately(string request)
    {
        Apply(WorkerCommandType.EnterBatterySaver);
        _state.IsAcPowered = true;
        Apply();
        var recovery = Assert.IsType<BatterySaverCoordinator.AcRecovery>(_coordinator.Recovery);
        _now = 200;
        Apply(request);
        Assert.Null(_coordinator.Recovery);
        _now = 800;
        _coordinator.RecheckAcRecovery(recovery.Version, _state);
        Assert.Equal(Smart, _coordinator.DescribeSnapshot(_state, _preferences).SelectedPerformanceModeKey);
        Assert.Equal([Battery, Silent, Smart], _writes);
        Assert.Equal(BuiltInOsdAsset.PerformanceSmart, _osds.Last().AssetKey);
    }

    [Fact]
    public void UnplugAndReconnectInvalidateTheFirstAcRecovery()
    {
        _state.BatteryLevelPercent = 10;
        Apply();
        _state.IsAcPowered = true;
        Apply();
        var first = Assert.IsType<BatterySaverCoordinator.AcRecovery>(_coordinator.Recovery);
        _state.IsAcPowered = false;
        Apply();
        Assert.Null(_coordinator.Recovery);
        _preferences.PerformanceModeCycleKeys = [Extreme, Silent];
        _state.IsAcPowered = true;
        Apply();
        var second = Assert.IsType<BatterySaverCoordinator.AcRecovery>(_coordinator.Recovery);
        Assert.NotEqual(first.Version, second.Version);
        _state.PerformanceModeKey = Smart;
        _coordinator.RecheckAcRecovery(first.Version, _state);
        Assert.Equal([Battery, Silent, Battery, Beast], _writes);
        var snapshot = _coordinator.DescribeSnapshot(_state, _preferences);
        Assert.Equal(Beast, snapshot.PerformanceModeKey);
        Assert.Equal(Extreme, snapshot.SelectedPerformanceModeKey);
    }

    [Fact]
    public void ExtremeFollowsPowerSourceWithoutAnnouncingAnotherSelection()
    {
        _state.IsAcPowered = true;
        Apply(Extreme);
        _state.IsAcPowered = false;
        Apply();
        _state.IsAcPowered = true;
        Apply();
        Assert.Equal([Beast, Turbo, Beast], _writes);
        Assert.Equal(BuiltInOsdAsset.PerformanceBeast, Assert.Single(_osds).AssetKey);
    }

    [Theory]
    [InlineData(true, Beast)]
    [InlineData(false, Turbo)]
    public void ThreeRapidCyclesAnnounceInlineAndIgnoreStaleFirmwareReads(bool ac, string extreme)
    {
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

        Assert.Equal([Smart, extreme, Silent], _writes);
        _state.PerformanceModeKey = extreme;
        Apply();
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.Equal(3, _osds.Count);
        Assert.Equal(PerformanceModeCycleOptionOrder, _preferences.PerformanceModeCycleKeys);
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
            Assert.False(coordinator.WindowsSync.IsCompleted);
        }
        finally
        {
            release.Set();
            await coordinator.WindowsSync;
        }

        Assert.Equal([true, false], _windowsWrites);
    }

    [Fact]
    public void FailedHardwareWriteDoesNotAnnounceOrChangeWindows()
    {
        _state.BatteryLevelPercent = 20;
        var coordinator = new BatterySaverCoordinator(
            _ => throw new InvalidOperationException(), RecordWindowsWrite, _osds.Add);
        Assert.Throws<InvalidOperationException>(() => coordinator.Apply(_state, _preferences));
        Assert.Empty(_osds);
        Assert.Empty(_windowsWrites);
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
    public void NativeTrayUsesSystemSubmenusChecksAndAcGating(bool ac)
    {
        _state.IsAcPowered = ac;
        _state.BatteryLevelPercent = 20;
        _state.ChargeLimitPercent = 80;
        Apply();
        var opened = false;
        var exited = false;
        var limit = 0;
        using var menu = new TrayMenu(_state, () => opened = true, Apply, _ => { }, p => limit = p, () => exited = true);
        Assert.Equal(7, GetMenuItemCount(menu.Handle));
        Assert.Equal(0x800u, MenuFlags(menu.Handle, 1) & 0x800);
        Assert.Equal(0x800u, MenuFlags(menu.Handle, 5) & 0x800);
        var modes = GetSubMenu(menu.Handle, 2);
        var thresholds = GetSubMenu(menu.Handle, 3);
        var charging = GetSubMenu(menu.Handle, 4);
        Assert.Equal(4, GetMenuItemCount(modes));
        Assert.Equal(7, GetMenuItemCount(thresholds));
        Assert.Equal(4, GetMenuItemCount(charging));
        Assert.Equal(ac, (MenuFlags(modes, 0) & 1) != 0);
        Assert.All(new[] { 1, 2, 3 }, i => Assert.Equal(0u, MenuFlags(modes, i) & 3));
        Assert.Equal(ac ? 2 : 0, CheckedPosition(modes));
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
    [InlineData(1, Silent)]
    [InlineData(2, Smart)]
    [InlineData(3, Turbo)]
    public async Task TrayModeCommandsEnterAndLeaveManualSaver(int index, string raw)
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchNeverThreshold;
        Apply();
        using (var menu = new TrayMenu(_state, () => { }, Apply, _ => { }, _ => { }, () => { }))
        {
            menu.Execute(GetMenuItemID(GetSubMenu(menu.Handle, 2), 0));
        }
        Apply();
        await _coordinator.WindowsSync;
        Assert.Equal([Battery], _writes);
        using (var menu = new TrayMenu(_state, () => { }, Apply, _ => { }, _ => { }, () => { }))
        {
            var modes = GetSubMenu(menu.Handle, 2);
            Assert.Equal(0, CheckedPosition(modes));
            menu.Execute(GetMenuItemID(modes, index));
        }
        Apply();
        await _coordinator.WindowsSync;
        Assert.Equal([Battery, raw], _writes);
        Assert.Equal([true, false], _windowsWrites);
    }

    [Fact]
    public void LegacyCycleDropsBatteryAndObsoleteHiddenPreferences()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var service = new AppConfigService(directory.FullName);
            File.WriteAllText(service.ConfigPath,
                """{"Preferences":{"EnableTrayQuickHub":true,"PreferredPerformanceModeKey":"extreme","PreferredDcPerformanceModeKey":"silent","PerformanceModeCycleKeys":["smart","battery","extreme"]}}""");
            var ui = service.Load();
            Assert.True(ui.Preferences.SyncWindowsEnergySaver);
            Assert.Equal([Smart, Extreme], ui.Preferences.PerformanceModeCycleKeys);
            service.Save(ui);
            var json = File.ReadAllText(service.ConfigPath);
            Assert.DoesNotContain("EnableTrayQuickHub", json);
            Assert.DoesNotContain("PreferredPerformanceModeKey", json);
            Assert.DoesNotContain("PreferredDcPerformanceModeKey", json);
            Assert.Equal([Smart, Extreme], service.Load().Preferences.PerformanceModeCycleKeys);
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
            TrayMenu CreateMenu() => new(_state, () => { }, Apply, percent =>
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
