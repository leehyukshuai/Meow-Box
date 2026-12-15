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

    [Theory]
    [InlineData(Silent)]
    [InlineData(Smart)]
    [InlineData(Extreme)]
    [InlineData(HotkeyActionType.CyclePerformanceMode)]
    public async Task SaverLocksAllPerformanceCommands(string request)
    {
        _state.BatteryLevelPercent = 60;
        Apply();
        Apply(request);
        await _coordinator.WindowsSync;
        Assert.Equal(Battery, _state.PerformanceModeKey);
        Assert.Equal([Battery], _writes);
        Assert.Equal([true], _windowsWrites);
        Assert.Equal(BuiltInOsdAsset.PerformanceBattery, Assert.Single(_osds).AssetKey);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QuickHubLocksTheSameThreeModesInBothThemes(bool dark)
    {
        using var hub = new TrayQuickHubForm(() => { }, Apply, () => Apply(WorkerCommandType.ExitBatterySaver), _ => { });
        foreach (var ac in new[] { false, true, false })
        {
            _state.IsAcPowered = ac;
            _state.BatteryLevelPercent = 20;
            Apply();
            hub.ApplyState(new TrayQuickHubState(true, dark, _state));
            var buttons = hub.Controls.Cast<Control>().Where(b => b.Tag is string).ToList();
            Assert.All(buttons, button => Assert.Equal(ac, button.Enabled));
            Assert.Equal(PerformanceModeCycleOptionOrder, buttons.Select(b => (string)b.Tag!));
            Assert.All(buttons, b => Assert.Equal(GetSelectedPerformanceModeLabel((string)b.Tag!), b.AccessibleName));
        }
    }

    [Fact]
    public void LegacyCycleDropsBatteryAndObsoleteHiddenPreferences()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var service = new AppConfigService(directory.FullName);
            File.WriteAllText(service.ConfigPath,
                """{"Preferences":{"PreferredPerformanceModeKey":"extreme","PreferredDcPerformanceModeKey":"silent","PerformanceModeCycleKeys":["smart","battery","extreme"]}}""");
            var ui = service.Load();
            Assert.True(ui.Preferences.SyncWindowsEnergySaver);
            Assert.Equal([Smart, Extreme], ui.Preferences.PerformanceModeCycleKeys);
            service.Save(ui);
            var json = File.ReadAllText(service.ConfigPath);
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
            using var tray = new TrayIconService(() => { }, () => { }, () => false, () => _state,
                () => { }, Apply, () => Apply(WorkerCommandType.ExitBatterySaver), percent =>
                {
                    _preferences.SwitchToBatteryModeOnDcThresholdPercent = service.SetEnergySaverThreshold(percent);
                    Apply();
                }, _ => { }, () => { });

            var menus = tray.Menu.Items.OfType<ToolStripMenuItem>().Where(item => item.HasDropDownItems).ToArray();
            Assert.Equal(3, menus.Length);
            var modes = menus[0].DropDownItems.Cast<ToolStripMenuItem>().ToArray();
            Assert.Equal([Silent, Smart, Extreme], modes.Select(item => (string)item.Tag!));
            Assert.All(modes, mode => Assert.False(mode.Enabled));
            var saver = menus[1].DropDownItems;
            Assert.IsType<ToolStripSeparator>(saver[7]);
            Assert.True(saver[8].Enabled);
            saver[8].PerformClick();
            tray.UpdateMenuState(_state);
            Assert.False(saver[8].Enabled);
            Assert.All(modes, mode => Assert.True(mode.Enabled));
            Assert.True(modes[0].Checked);
            modes[2].PerformClick();
            Assert.Equal(Turbo, _state.PerformanceModeKey);
            var presets = saver.OfType<ToolStripMenuItem>().Take(7).ToArray();
            Assert.Equal([0, 20, 30, 40, 50, 60, -1], presets.Select(item => (int)item.Tag!));

            foreach (var item in presets)
            {
                item.PerformClick();
                tray.UpdateMenuState(_state);
                var threshold = (int)item.Tag!;
                Assert.Same(item, Assert.Single(presets, p => p.Checked));
                Assert.Equal(threshold, service.Load().Preferences.SwitchToBatteryModeOnDcThresholdPercent);
                Assert.Equal(threshold, _state.EnergySaverThresholdPercent);
                Assert.Equal(threshold == -1 || threshold >= 45, _state.IsBatterySaverEnabled);
            }

            Assert.True(saveLater());
            var disk = service.Load();
            Assert.False(disk.Preferences.ShowTrayIcon);
            Assert.Equal(AutoSwitchAlwaysThreshold, disk.Preferences.SwitchToBatteryModeOnDcThresholdPercent);
            presets[0].PerformClick();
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
