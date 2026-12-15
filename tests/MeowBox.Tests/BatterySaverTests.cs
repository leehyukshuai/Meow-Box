using System.Text.Json;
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
        });
    }

    private void Apply(string? request = null)
    {
        _state = _coordinator.Apply(_state, _preferences, request);
        Assert.Equal(_state.PerformanceModeKey == Battery, _windowsSaver);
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
        _state.IsAcPowered = false;
        Apply();
        Assert.True(_windowsSaver);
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
    public void ManualEntryDoesNotChangeNeverAndStaleExitDoesNothing()
    {
        _preferences.SwitchToBatteryModeOnDcThresholdPercent = AutoSwitchNeverThreshold;
        Apply(Battery);
        Apply();
        Assert.True(_windowsSaver);
        Apply(WorkerCommandType.ExitBatterySaver);
        Assert.Equal(Smart, _state.PerformanceModeKey);
        Apply(Silent);
        Apply(WorkerCommandType.ExitBatterySaver);
        Assert.Equal(Silent, _state.PerformanceModeKey);
        Assert.Equal(AutoSwitchNeverThreshold, _preferences.SwitchToBatteryModeOnDcThresholdPercent);
    }

    [Fact]
    public void FailedWindowsTransitionRollsBackAndDoesNotCommitOverride()
    {
        _state.BatteryLevelPercent = 20;
        _failWindows = true;
        Assert.Throws<InvalidOperationException>(() => Apply());
        Assert.Equal([Battery, Smart], _writes);
        _failWindows = false;
        Apply();
        _failWindows = true;
        Assert.Throws<InvalidOperationException>(() => Apply(Silent));
        Assert.Equal(Battery, _writes.Last());
        _failWindows = false;
        Apply();
        Assert.True(_windowsSaver);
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
        Apply(Battery);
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
            _ => throw new InvalidOperationException(), enabled => _windowsSaver = enabled);
        Assert.Throws<InvalidOperationException>(() => coordinator.Apply(_state, _preferences));
        Assert.False(_windowsSaver);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QuickHubKeepsThreeModesAndReplacesSaverWithExitOnlyWhileActive(bool dark)
    {
        using var hub = new TrayQuickHubForm(() => { }, _ => { }, _ => { });
        var exit = ResourceStringService.GetString("Battery.Performance.ExitSaver", "Exit battery saver");
        var controls = hub.Controls.Cast<Control>();
        hub.ApplyState(new TrayQuickHubState(true, dark, _state));
        Assert.DoesNotContain(controls, button => button.AccessibleName == exit);
        Apply(Battery);
        hub.ApplyState(new TrayQuickHubState(true, dark, _state));
        Assert.Single(controls, button => button.Enabled && button.AccessibleName == exit);
        foreach (var spec in TrayQuickHubForm.PerformanceButtonsSpec.Where(s => s.ModeKey != Battery))
        {
            var name = ResourceStringService.GetString(spec.ResKey, spec.Fallback);
            Assert.Single(controls, button => button.Enabled && button.AccessibleName == name);
        }

        Apply(WorkerCommandType.ExitBatterySaver);
        hub.ApplyState(new TrayQuickHubState(true, dark, _state));
        Assert.DoesNotContain(controls, button => button.AccessibleName == exit);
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
