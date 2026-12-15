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
    private bool _windowsSaver;
    private bool _failWindows;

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
        }, enabled =>
        {
            if (_failWindows && _windowsSaver != enabled)
            {
                throw new InvalidOperationException();
            }

            _windowsSaver = enabled;
        }, _osds.Add);
    }

    private void Apply(string? request = null)
    {
        _state = _coordinator.Apply(_state, _preferences, request);
        if (request is not null)
        {
            _preferences.PreferredPerformanceModeKey = _state.SelectedPerformanceModeKey;
        }

        Assert.Equal(_state.PerformanceModeKey == Battery, _windowsSaver);
        Assert.Equal(_windowsSaver, _state.IsBatterySaverEnabled);
        Assert.Contains(_state.SelectedPerformanceModeKey, PerformanceModeCycleOptionOrder);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(30)]
    [InlineData(40)]
    [InlineData(50)]
    [InlineData(60)]
    public void CrossingThresholdEntersOnce(int threshold)
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = threshold;
        _state.BatteryLevelPercent = threshold + 1;
        Apply(Silent);
        _state.BatteryLevelPercent = threshold;
        Apply();
        _state.BatteryLevelPercent--;
        Apply();
        Assert.Equal([Silent, Battery], _writes);
        Assert.True(_windowsSaver);
    }

    [Theory]
    [InlineData(Silent, Silent)]
    [InlineData(Smart, Smart)]
    [InlineData(Extreme, Turbo)]
    public void DirectSelectionLastsUntilPluggedIn(string selected, string raw)
    {
        _state.BatteryLevelPercent = 59;
        Apply();
        Apply(selected);
        Assert.Equal(raw, _state.PerformanceModeKey);
        Assert.True(_state.IsBatterySaverPaused);
        Assert.False(_windowsSaver);
        _state.BatteryLevelPercent = 12;
        Apply();
        Assert.Equal([Battery, raw], _writes);
        Assert.Equal(60, _preferences.SwitchToBatteryModeOnDcThresholdPercent);
        _state.IsAcPowered = true;
        _windowsSaver = true;
        Apply();
        Assert.False(_windowsSaver);
        Assert.Equal(selected == Extreme ? Beast : raw, _state.PerformanceModeKey);
        Assert.False(_state.IsBatterySaverPaused);
        _state.IsAcPowered = false;
        Apply();
        Assert.True(_windowsSaver);
    }

    [Theory]
    [InlineData(Silent, Silent)]
    [InlineData(Smart, Smart)]
    [InlineData(Extreme, Turbo)]
    public void AlwaysToSixtyAtNinetyImmediatelyRestoresHardwareAndTurnsWindowsSaverOff(string selected, string raw)
    {
        _state.BatteryLevelPercent = 90;
        Apply(selected);
        _writes.Clear();
        _osds.Clear();
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        Assert.Equal([Battery], _writes);
        Assert.Equal(0x000A, GetPerformanceRawCode(_writes.Single()));
        Apply();
        Assert.Equal(new BuiltInOsdDefinition(GetPerformanceModeLabel(Battery), BuiltInOsdAsset.PerformanceBattery),
            Assert.Single(_osds));
        Assert.True(_windowsSaver);

        _preferences.SwitchToBatteryModeOnDcThresholdPercent = 60;
        Apply();
        Apply();
        Assert.Equal([Battery, raw], _writes);
        Assert.Equal(2, _osds.Count);
        Assert.Equal(new BuiltInOsdDefinition(GetPerformanceModeLabel(raw), GetPerformanceModeOsdAssetKey(raw)), _osds[1]);
        Assert.Equal(selected, _state.SelectedPerformanceModeKey);
        Assert.False(_windowsSaver);
        Assert.False(_state.IsBatterySaverPaused);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlugInOrTemporaryExitRestoresConfiguredSelectionAndShowsOneOsd(bool plugIn)
    {
        _preferences.PreferredPerformanceModeKey = Silent;
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        Assert.Equal(Silent, _state.SelectedPerformanceModeKey);
        _state.IsAcPowered = plugIn;
        Apply(plugIn ? null : WorkerCommandType.ExitBatterySaver);
        Apply();
        Assert.Equal([Battery, Silent], _writes);
        Assert.Equal([BuiltInOsdAsset.PerformanceBattery, BuiltInOsdAsset.PerformanceSilent],
            _osds.Select(osd => osd.AssetKey));
    }

    [Fact]
    public void FirmwareDriftDuringSaverDoesNotReplaceTheUsersSelection()
    {
        Apply(Silent);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        _state.PerformanceModeKey = Smart;
        Apply();
        Assert.Equal([Silent, Battery, Battery], _writes);
        Assert.True(_windowsSaver);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = 60;
        Apply();
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.False(_windowsSaver);
    }

    [Fact]
    public void AlwaysAndExitRestorePreviousSelectionAndRearmOnAc()
    {
        Apply(Extreme);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        _state.BatteryLevelPercent = 100;
        Apply();
        Assert.True(_windowsSaver);
        Apply(WorkerCommandType.ExitBatterySaver);
        Apply();
        Assert.Equal(Turbo, _state.PerformanceModeKey);
        var notification = new WorkerNotification { Status = new WorkerStatus { Battery = _state } };
        var snapshot = JsonSerializer.Deserialize<WorkerNotification>(JsonSerializer.Serialize(notification))!.Status!.Battery!;
        Assert.True(snapshot.IsBatterySaverPaused);
        Assert.False(snapshot.IsBatterySaverEnabled);
        Assert.Equal(Extreme, snapshot.SelectedPerformanceModeKey);
        Assert.Equal(AutoSwitchAlwaysThreshold, snapshot.EnergySaverThresholdPercent);
        Assert.Equal(AutoSwitchAlwaysThreshold, _preferences.SwitchToBatteryModeOnDcThresholdPercent);
        _state.IsAcPowered = true;
        Apply();
        _state.IsAcPowered = false;
        Apply();
        Assert.True(_windowsSaver);
        _state.IsAcPowered = true;
        Apply();
        Assert.Equal(Beast, _state.PerformanceModeKey);
        Assert.False(_windowsSaver);
    }

    [Fact]
    public void CycleFromSaverHonorsUserOrderAndThresholdChangesRearmImmediately()
    {
        _preferences.PerformanceModeCycleKeys = [Silent, Smart];
        _state.BatteryLevelPercent = 35;
        Apply();
        Apply(HotkeyActionType.CyclePerformanceMode);
        Apply();
        Assert.Equal(Silent, _state.PerformanceModeKey);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = 50;
        Apply();
        Assert.True(_windowsSaver);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = 20;
        Apply();
        Assert.Equal(Silent, _state.PerformanceModeKey);
        _state.BatteryLevelPercent = 19;
        Apply();
        Apply(Smart);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        Assert.True(_windowsSaver);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchNeverThreshold;
        Apply();
        Assert.False(_windowsSaver);
    }

    [Fact]
    public void SaverIsNotSelectableAsAPerformanceModeAndStaleExitDoesNothing()
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchNeverThreshold;
        Assert.Equal([Silent, Extreme], NormalizePerformanceModeCycleKeys([Silent, Battery, Extreme]));
        Apply();
        Assert.False(_windowsSaver);
        Apply(WorkerCommandType.ExitBatterySaver);
        Assert.Equal(Smart, _state.PerformanceModeKey);
        Apply(Silent);
        Apply(WorkerCommandType.ExitBatterySaver);
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.Equal(AutoSwitchNeverThreshold, _preferences.SwitchToBatteryModeOnDcThresholdPercent);
    }

    [Fact]
    public void DelayedWindowsTransitionRetriesWithoutUndoingHardwareOrManualPause()
    {
        _state.BatteryLevelPercent = 20;
        _failWindows = true;
        Assert.Throws<InvalidOperationException>(() => Apply());
        Assert.Equal([Battery], _writes);
        _state.PerformanceModeKey = _writes.Last();
        _failWindows = false;
        Apply();
        Assert.True(_windowsSaver);

        _failWindows = true;
        Assert.Throws<InvalidOperationException>(() => Apply(Silent));
        Assert.Equal([Battery, Silent], _writes);
        _state.PerformanceModeKey = _writes.Last();
        _failWindows = false;
        Apply();
        Assert.True(_state.IsBatterySaverPaused);
        Assert.False(_windowsSaver);
        Assert.Equal([Battery, Silent], _writes);
        Assert.Equal([BuiltInOsdAsset.PerformanceBattery, BuiltInOsdAsset.PerformanceSilent],
            _osds.Select(osd => osd.AssetKey));
    }

    [Fact]
    public void UnknownLevelKeepsExistingStateAndAlwaysWorksEvenWithoutALevel()
    {
        _state.BatteryLevelPercent = -1;
        Apply();
        Assert.False(_windowsSaver);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        Assert.True(_windowsSaver);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = 60;
        Apply();
        Assert.True(_windowsSaver);
        _state.IsAcPowered = true;
        Apply();
        Assert.False(_windowsSaver);
    }

    [Fact]
    public void ResumeAndUnrelatedReloadPreserveExitButBriefAcRearmsIt()
    {
        _state.BatteryLevelPercent = 35;
        Apply();
        Apply(Silent);
        _preferences.PreferredChargeLimitPercent = 80;
        _state = _coordinator.Apply(_state, _preferences, startupMode: Smart);
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.False(_windowsSaver);
        _coordinator.OnAcConnected();
        Apply();
        Assert.True(_windowsSaver);
    }

    [Fact]
    public void StartupInSaverFallsBackToSmartAndCorrectsWindowsDrift()
    {
        _state.PerformanceModeKey = Battery;
        _state.BatteryLevelPercent = 25;
        Apply();
        Assert.True(_windowsSaver);
        Apply(WorkerCommandType.ExitBatterySaver);
        Assert.Equal(Smart, _state.PerformanceModeKey);
        _windowsSaver = true;
        Apply();
        Assert.False(_windowsSaver);
        Assert.Equal([Smart], _writes);
    }

    [Fact]
    public void FailedHardwareEntryUndoesWindowsAutomaticActivation()
    {
        _state.BatteryLevelPercent = 20;
        _windowsSaver = true;
        var coordinator = new BatterySaverCoordinator(
            _ => throw new InvalidOperationException(), enabled => _windowsSaver = enabled, _osds.Add);
        Assert.Throws<InvalidOperationException>(() => coordinator.Apply(_state, _preferences));
        Assert.Empty(_osds);
        Assert.False(_windowsSaver);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QuickHubKeepsThreeModesAndOnlyOffersExitWhileActive(bool dark)
    {
        using var hub = new TrayQuickHubForm(() => { }, Apply, () => Apply(WorkerCommandType.ExitBatterySaver), _ => { });
        var exit = ResourceStringService.GetString("Battery.EnergySaver.Exit", "Exit Energy Saver");
        var controls = hub.Controls.Cast<Control>();
        hub.ApplyState(new TrayQuickHubState(true, dark, _state));
        Assert.DoesNotContain(controls, button => button.AccessibleName == exit);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        hub.ApplyState(new TrayQuickHubState(true, dark, _state));
        Assert.Single(controls, button => button.Enabled && button.AccessibleName == exit);
        Assert.Equal([Silent, Smart, Extreme], TrayQuickHubForm.PerformanceButtonsSpec.Select(s => s.ModeKey));
        foreach (var spec in TrayQuickHubForm.PerformanceButtonsSpec)
        {
            var name = ResourceStringService.GetString(spec.ResKey, spec.Fallback);
            Assert.Single(controls, button => button.Enabled && button.AccessibleName == name);
        }

        Apply(WorkerCommandType.ExitBatterySaver);
        hub.ApplyState(new TrayQuickHubState(true, dark, _state));
        Assert.DoesNotContain(controls, button => button.AccessibleName == exit);
    }

    [Fact]
    public void CycleAdvancesFromTheUnderlyingSelection()
    {
        Apply(Silent);
        _state.BatteryLevelPercent = 40;
        Apply();
        Assert.Equal(Silent, _state.SelectedPerformanceModeKey);
        Apply(HotkeyActionType.CyclePerformanceMode);
        Assert.False(_windowsSaver);
        Assert.True(_state.IsBatterySaverPaused);
        Assert.Equal(Extreme, _state.SelectedPerformanceModeKey);
    }

    [Fact]
    public void StartupInSaverRestoresSavedSelection()
    {
        _preferences.PreferredPerformanceModeKey = Extreme;
        _state.PerformanceModeKey = Battery;
        _state.BatteryLevelPercent = 35;
        Apply();
        Assert.Equal(Extreme, _state.SelectedPerformanceModeKey);
        Apply(WorkerCommandType.ExitBatterySaver);
        Assert.Equal(Turbo, _state.PerformanceModeKey);
        Assert.False(_windowsSaver);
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
            Assert.Equal([Silent, Smart, Extreme], menus[0].DropDownItems.Cast<ToolStripMenuItem>().Select(item => (string)item.Tag!));
            var items = menus[1].DropDownItems;
            Assert.Equal(9, items.Count);
            var presets = items.Cast<ToolStripItem>().Take(7).Cast<ToolStripMenuItem>().ToArray();
            Assert.Equal([0, 20, 30, 40, 50, 60, -1], presets.Select(item => (int)item.Tag!));
            Assert.IsType<ToolStripSeparator>(items[7]);
            var exit = items[8];
            Assert.True(exit.Enabled);
            exit.PerformClick();
            tray.UpdateMenuState(_state);
            Assert.True(exit.Available);
            Assert.False(exit.Enabled);
            Assert.False(_windowsSaver);
            Assert.True(_state.IsBatterySaverPaused);
            Assert.Equal(60, service.Load().Preferences.SwitchToBatteryModeOnDcThresholdPercent);

            foreach (var item in presets)
            {
                item.PerformClick();
                tray.UpdateMenuState(_state);
                var threshold = (int)item.Tag!;
                Assert.Same(item, Assert.Single(presets, p => p.Checked));
                Assert.Equal(threshold, service.Load().Preferences.SwitchToBatteryModeOnDcThresholdPercent);
                Assert.Equal(threshold, _state.EnergySaverThresholdPercent);
                Assert.False(_state.IsBatterySaverPaused);
                Assert.Equal(threshold == -1 || threshold >= 45, _windowsSaver);
                Assert.Equal(_windowsSaver, exit.Enabled);
            }

            Assert.True(saveLater());
            var disk = service.Load();
            Assert.False(disk.Preferences.ShowTrayIcon);
            Assert.Equal(AutoSwitchAlwaysThreshold, disk.Preferences.SwitchToBatteryModeOnDcThresholdPercent);
            presets[0].PerformClick();
            Assert.False(_windowsSaver);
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
