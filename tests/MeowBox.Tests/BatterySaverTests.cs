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
            _windowsWrites.Add(enabled);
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
        Assert.Equal(_state.PerformanceModeKey == Battery, _state.IsBatterySaverEnabled);
        if (_preferences.SyncWindowsEnergySaver)
        {
            Assert.Equal(_state.IsBatterySaverEnabled, _windowsSaver);
        }
        Assert.Contains(_state.SelectedPerformanceModeKey, GetAvailablePerformanceModes(_state.IsAcPowered));
    }

    [Fact]
    public void CycleFiltersFourOrderedOptionsAndIgnoresAnEmptyPowerSpecificSubset()
    {
        Assert.Equal([Battery, Silent, Smart, Extreme], PerformanceModeCycleOptionOrder);
        Assert.Equal([Battery, Silent, Smart], GetAvailablePerformanceModes(false));
        Assert.Equal([Silent, Smart, Extreme], GetAvailablePerformanceModes(true));
        Assert.Equal([Smart, Extreme, Battery, Silent], NormalizePerformanceModeCycleKeys([Smart, Extreme, Battery, Silent, Smart]));
        Assert.NotEmpty(NormalizePerformanceModeCycleKeys([]));
        Assert.Null(GetNextCyclePerformanceModeKey(Smart, true, [Battery]));
        Assert.Null(GetNextCyclePerformanceModeKey(Smart, false, [Extreme]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Apply(Extreme));
        _state.IsAcPowered = true;
        Assert.Throws<ArgumentOutOfRangeException>(() => Apply(Battery));
        Assert.Empty(_writes);
        Assert.Empty(_osds);
    }

    [Fact]
    public void CyclingIntoAndOutOfSaverTakesOverUntilThresholdOrPowerChanges()
    {
        _preferences.PerformanceModeCycleKeys = [Smart, Extreme, Battery, Silent];
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchNeverThreshold;
        Apply(HotkeyActionType.CyclePerformanceMode);
        Apply();
        Assert.Equal(Battery, _state.SelectedPerformanceModeKey);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        Apply(HotkeyActionType.CyclePerformanceMode);
        Apply();
        Assert.Equal(Silent, _state.SelectedPerformanceModeKey);
        _state.IsAcPowered = true;
        Apply();
        Apply(HotkeyActionType.CyclePerformanceMode);
        Apply(HotkeyActionType.CyclePerformanceMode);
        Assert.Equal([Battery, Silent, Smart, Beast, Silent], _writes);
        _state.IsAcPowered = false;
        Apply();
        Assert.Equal(Battery, _state.SelectedPerformanceModeKey);
    }

    [Fact]
    public void DirectSaverIgnoresNeverUntilThresholdChangesAndKeepsRegularMode()
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchNeverThreshold;
        Apply(Smart);
        Apply(Battery);
        Apply();
        Assert.Equal(Smart, _preferences.PreferredDcPerformanceModeKey);
        Assert.True(_windowsSaver);
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = 60;
        Apply();
        Assert.Equal([Battery, Smart], _writes);
        Assert.False(_windowsSaver);
    }

    [Fact]
    public void DisabledSyncDoesNotTouchWindowsEvenOnPowerChanges()
    {
        _preferences.SyncWindowsEnergySaver = false;
        _windowsSaver = true;
        Apply(Silent);
        Apply(Battery);
        _state.IsAcPowered = true;
        Apply();
        Assert.True(_windowsSaver);
        Assert.Empty(_windowsWrites);
        Assert.Equal([Silent, Battery, Silent], _writes);
    }

    [Fact]
    public void DisablingSyncStopsAllWindowsWritesEvenWhenSaverWasRequested()
    {
        Assert.True(_preferences.SyncWindowsEnergySaver);
        Apply(Battery);
        _preferences.SyncWindowsEnergySaver = false;
        Apply();
        Apply();
        Assert.Equal([true], _windowsWrites);
        Assert.True(_windowsSaver);
        _preferences.SyncWindowsEnergySaver = true;
        Apply();
        Apply(Smart);
        Assert.Equal([true, true, false], _windowsWrites);
        Assert.Equal([Battery, Smart], _writes);
        Assert.Equal(2, _osds.Count);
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
    [InlineData(Silent)]
    [InlineData(Smart)]
    [InlineData(Battery)]
    public void UnplugAtFullChargeSilentlyCorrectsFirmwareDriftWithoutWindowsSync(string firmwareMode)
    {
        _preferences.PreferredPerformanceModeKey = Silent;
        _preferences.PreferredDcPerformanceModeKey = Silent;
        _preferences.SyncWindowsEnergySaver = false;
        _state.BatteryLevelPercent = 100;
        _state.IsAcPowered = true;
        _state.PerformanceModeKey = Silent;
        Apply();
        _state.IsAcPowered = false;
        _state.PerformanceModeKey = firmwareMode;
        Apply();
        Apply();
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.Equal(firmwareMode == Silent ? Array.Empty<string>() : [Silent], _writes);
        Assert.Empty(_windowsWrites);
        Assert.Empty(_osds);
    }

    [Fact]
    public void PowerSourceTransitionAndThresholdCrossingAnnounceOnlyNewTargets()
    {
        _preferences.PreferredPerformanceModeKey = Extreme;
        _preferences.PreferredDcPerformanceModeKey = Silent;
        _state.IsAcPowered = true;
        _state.PerformanceModeKey = Beast;
        Apply();
        _state.IsAcPowered = false;
        Apply();
        _state.PerformanceModeKey = Smart;
        Apply();
        _state.BatteryLevelPercent = 60;
        Apply();
        _state.PerformanceModeKey = Smart;
        Apply();
        Assert.Equal([Silent, Silent, Battery, Battery], _writes);
        Assert.Equal([BuiltInOsdAsset.PerformanceSilent, BuiltInOsdAsset.PerformanceBattery],
            _osds.Select(osd => osd.AssetKey));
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
    public void DirectSelectionLastsUntilPluggedIn(string selected, string raw)
    {
        _state.BatteryLevelPercent = 59;
        Apply();
        Apply(selected);
        Assert.Equal(raw, _state.PerformanceModeKey);
        Assert.False(_windowsSaver);
        _state.BatteryLevelPercent = 12;
        Apply();
        Assert.Equal([Battery, raw], _writes);
        Assert.Equal(60, _preferences.SwitchToBatteryModeOnDcThresholdPercent);
        _state.IsAcPowered = true;
        _windowsSaver = true;
        Apply();
        Assert.False(_windowsSaver);
        Assert.Equal(Silent, _state.PerformanceModeKey);
        _state.IsAcPowered = false;
        Apply();
        Assert.True(_windowsSaver);
    }

    [Theory]
    [InlineData(Silent, Silent)]
    [InlineData(Smart, Smart)]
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
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlugInOrDirectExitShowsOneOsd(bool plugIn)
    {
        _preferences.PreferredPerformanceModeKey = Silent;
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchAlwaysThreshold;
        Apply();
        Assert.Equal(Battery, _state.SelectedPerformanceModeKey);
        _state.IsAcPowered = plugIn;
        Apply(plugIn ? null : Silent);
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
    public void AcAndDcRememberTheirOwnSelectionsAcrossPowerChanges()
    {
        _state.IsAcPowered = true;
        Apply(Extreme);
        _state.IsAcPowered = false;
        Apply();
        Apply(Smart);
        Apply(Battery);
        _state.IsAcPowered = true;
        Apply();
        Assert.Equal(Extreme, _state.SelectedPerformanceModeKey);
        _state.IsAcPowered = false;
        Apply();
        Assert.Equal([Beast, Silent, Smart, Battery, Beast, Smart], _writes);
        Assert.Equal(Extreme, _preferences.PreferredPerformanceModeKey);
        Assert.Equal(Smart, _preferences.PreferredDcPerformanceModeKey);
        Assert.Equal(_writes.Select(GetPerformanceModeOsdAssetKey), _osds.Select(o => o.AssetKey));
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
    public void MissingSelectionsUseFirstEligibleModeOrSourceFallback()
    {
        _preferences.PerformanceModeCycleKeys = [Battery, Extreme, Smart, Silent];
        Assert.Equal(Extreme, GetPreferredPerformanceMode(_preferences, true));
        Assert.Equal(Smart, GetPreferredPerformanceMode(_preferences, false));
        _preferences.PerformanceModeCycleKeys = [Battery];
        Assert.Equal(Smart, GetPreferredPerformanceMode(_preferences, true));
        Assert.Equal(Silent, GetPreferredPerformanceMode(_preferences, false));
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
        Apply();
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.False(_windowsSaver);
        _coordinator.OnAcConnected();
        Apply();
        Assert.True(_windowsSaver);
    }

    [Fact]
    public void StartupInSaverSupportsDirectSelectionAndCorrectsWindowsDrift()
    {
        _state.PerformanceModeKey = Battery;
        _state.BatteryLevelPercent = 25;
        Apply();
        Assert.True(_windowsSaver);
        Apply(Smart);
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
    public void QuickHubUsesOnlyThreeAvailableModesInBothThemes(bool dark)
    {
        using var hub = new TrayQuickHubForm(() => { }, Apply, _ => { });
        foreach (var ac in new[] { false, true, false })
        {
            _state.IsAcPowered = ac;
            hub.ApplyState(new TrayQuickHubState(true, dark, _state));
            var buttons = hub.Controls.Cast<Control>().Where(b => b.Tag is string).ToList();
            Assert.Equal(GetAvailablePerformanceModes(ac), buttons.Select(b => (string)b.Tag!));
            Assert.All(buttons, b => Assert.Equal(GetSelectedPerformanceModeLabel((string)b.Tag!), b.AccessibleName));
        }
    }

    [Fact]
    public void LegacyOrderAndSourcePreferencesRoundTripWithoutControllerOverwrite()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var service = new AppConfigService(directory.FullName);
            File.WriteAllText(service.ConfigPath,
                """{"Preferences":{"PreferredPerformanceModeKey":"extreme","PerformanceModeCycleKeys":["smart","silent","extreme"]}}""");
            var writer = new ControllerConfigWriter(service);
            var ui = writer.Load();
            Assert.True(ui.Preferences.SyncWindowsEnergySaver);
            Assert.Equal([Smart, Silent, Extreme], ui.Preferences.PerformanceModeCycleKeys);
            Assert.Equal(Smart, GetPreferredPerformanceMode(ui.Preferences, false));
            writer.SetBaseline(ui);
            ui.Preferences.SyncWindowsEnergySaver = false;
            var save = writer.Capture(ui);
            service.Update(c =>
            {
                c.Preferences.PreferredPerformanceModeKey = Smart;
                c.Preferences.PreferredDcPerformanceModeKey = Silent;
            });
            Assert.True(save());
            var disk = service.Load().Preferences;
            Assert.False(disk.SyncWindowsEnergySaver);
            Assert.Equal(Smart, disk.PreferredPerformanceModeKey);
            Assert.Equal(Silent, disk.PreferredDcPerformanceModeKey);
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
                () => { }, Apply, percent =>
                {
                    _preferences.SwitchToBatteryModeOnDcThresholdPercent = service.SetEnergySaverThreshold(percent);
                    Apply();
                }, _ => { }, () => { });

            var menus = tray.Menu.Items.OfType<ToolStripMenuItem>().Where(item => item.HasDropDownItems).ToArray();
            Assert.Equal(3, menus.Length);
            var modes = menus[0].DropDownItems.Cast<ToolStripMenuItem>().ToArray();
            Assert.Equal([Battery, Silent, Smart], modes.Select(item => (string)item.Tag!));
            Assert.True(modes[0].Checked);
            _state.IsAcPowered = true;
            Apply();
            tray.UpdateMenuState(_state);
            Assert.Equal([Silent, Smart, Extreme], modes.Select(item => (string)item.Tag!));
            modes[2].PerformClick();
            Assert.Equal(Beast, _state.PerformanceModeKey);
            _state.IsAcPowered = false;
            Apply();
            tray.UpdateMenuState(_state);
            modes[1].PerformClick();
            Assert.Equal(Silent, _state.PerformanceModeKey);
            var presets = menus[1].DropDownItems.Cast<ToolStripMenuItem>().ToArray();
            Assert.Equal([0, 20, 30, 40, 50, 60, -1], presets.Select(item => (int)item.Tag!));

            foreach (var item in presets)
            {
                item.PerformClick();
                tray.UpdateMenuState(_state);
                var threshold = (int)item.Tag!;
                Assert.Same(item, Assert.Single(presets, p => p.Checked));
                Assert.Equal(threshold, service.Load().Preferences.SwitchToBatteryModeOnDcThresholdPercent);
                Assert.Equal(threshold, _state.EnergySaverThresholdPercent);
                Assert.Equal(threshold == -1 || threshold >= 45, _windowsSaver);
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
