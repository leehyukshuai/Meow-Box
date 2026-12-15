using System.Xml.Linq;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Xunit;

namespace MeowBox.Tests;

public sealed class LocalizationParityTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")) &&
                Directory.Exists(Path.Combine(dir.FullName, "src", "MeowBox.Controller")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static Dictionary<string, string> LoadResw(string path)
    {
        var doc = XDocument.Load(path);
        return doc.Root!
            .Elements("data")
            .ToDictionary(
                e => e.Attribute("name")!.Value,
                e => e.Element("value")?.Value ?? string.Empty,
                StringComparer.Ordinal);
    }

    [Fact]
    public void ResourcesResw_EnUsAndZhCnHaveExactKeyParityNonEmptyValuesAndNoCorruption()
    {
        var root = FindRepoRoot();
        var en = LoadResw(Path.Combine(root, "src", "MeowBox.Controller", "Strings", "en-US", "Resources.resw"));
        var zh = LoadResw(Path.Combine(root, "src", "MeowBox.Controller", "Strings", "zh-CN", "Resources.resw"));

        Assert.NotEmpty(en);
        Assert.Equal(en.Count, zh.Count);
        Assert.Empty(en.Keys.Except(zh.Keys));
        Assert.Empty(zh.Keys.Except(en.Keys));

        foreach (var (key, value) in en)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"en-US key '{key}' is empty.");
            Assert.DoesNotContain('\uFFFD', value);
        }

        foreach (var (key, value) in zh)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"zh-CN key '{key}' is empty.");
            Assert.DoesNotContain('\uFFFD', value);
            Assert.DoesNotContain("??", value);
        }
    }

    [Fact]
    public void BatteryPageListsAllFourModesAndKeepsOnlyThresholdButtonsInAutoSaver()
    {
        var page = XDocument.Load(Path.Combine(FindRepoRoot(), "src", "MeowBox.Controller", "Views", "BatteryPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var modes = page.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "PerformanceModeButtonStackPanel")
            .Elements(ui + "Button").ToArray();
        Assert.Equal(["battery", "silent", "smart", "extreme"], modes.Select(b => (string?)b.Attribute("Tag")));
        Assert.All(modes, b => Assert.Equal("OnPerformanceModeButtonClick", (string?)b.Attribute("Click")));
        var thresholds = page.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "BatterySaverCard")
            .Descendants(ui + "Button").ToArray();
        Assert.Equal(7, thresholds.Length);
        Assert.All(thresholds, b => Assert.Equal("OnBatterySaverThresholdPillClick", (string?)b.Attribute("Click")));
    }

    [Fact]
    public void PowerModeLabelsAreLocalizedAndShortcutIndependent()
    {
        var root = FindRepoRoot();
        foreach (var language in new[] { "en-US", "zh-CN" })
        {
            var labels = LoadResw(Path.Combine(root, "src", "MeowBox.Controller", "Strings", language, "Resources.resw"));
            var chinese = language == "zh-CN";
            Assert.Equal(chinese ? "自动省电" : "Auto Power Saver", labels["BatterySaverCardTitleText.Text"]);
            Assert.Equal(chinese ? "省电模式" : "Power Saver", labels["Osd.Title.PerformanceBatterySaver"]);
            Assert.Equal(chinese ? "省电" : "Power Saver", labels["Battery.Performance.Battery"]);
            Assert.DoesNotContain("Battery.EnergySaver.Exit", labels.Keys);
            Assert.DoesNotContain("Battery.EnergySaver.Enter", labels.Keys);
            Assert.DoesNotContain("Battery.EnergySaver.Active", labels.Keys);
            Assert.Equal(chinese ? "省电模式可降低功耗，延长电池续航。选择其他性能模式即可退出省电模式。" :
                "Power Saver reduces power use to extend battery life. Select another performance mode to exit Power Saver.",
                labels["PerformanceBatteryInfoBar.Message"]);
            Assert.Equal(chinese ? "插电" : "AC", labels["CycleAcPill.Content"]);
            Assert.Equal(chinese ? "离电" : "Battery", labels["CycleDcPill.Content"]);
            if (chinese)
            {
                Assert.Equal("分别为插电与离电设置从左到右的循环顺序；首项为对应供电状态下的默认模式。",
                    labels["PerformanceCycleDescriptionTextBlock.Text"]);
            }
            else
            {
                Assert.Equal("Set left-to-right cycle order separately for AC and battery. The first checked mode is the default for that power state.",
                    labels["PerformanceCycleDescriptionTextBlock.Text"]);
            }

            Assert.Equal(chinese ? "仪表盘" : "Dashboard", labels["Tray.Menu.Dashboard"]);
            Assert.Equal(chinese ? "性能模式" : "Performance Mode", labels["Tray.Menu.Performance"]);
            Assert.Equal(chinese ? "静谧模式" : "Quiet Mode", labels["Tray.Menu.Quiet"]);
            Assert.Equal(chinese ? "智能模式" : "Smart Mode", labels["Tray.Menu.Smart"]);
            Assert.Equal(chinese ? "极限模式" : "Extreme Mode", labels["Tray.Menu.Extreme"]);
            Assert.Equal(labels["Tray.Menu.Quiet"], labels["PerformanceSilentInfoBar.Title"]);
            Assert.Equal(labels["Tray.Menu.Smart"], labels["PerformanceSmartInfoBar.Title"]);
            Assert.Equal(labels["Tray.Menu.Extreme"], labels["PerformanceExtremeInfoBar.Title"]);
            Assert.Equal(chinese ? "智能充电" : "Smart Charging", labels["Tray.Menu.Charging"]);
            Assert.Equal(chinese ? "退出服务" : "Exit Service", labels["Tray.Menu.ExitService"]);
            Assert.Equal(chinese ? "循环顺序" : "Cycle order", labels["PerformanceCycleTitleTextBlock.Text"]);
            Assert.Equal(chinese ? "同步 Windows 节能模式" : "Sync Windows Energy Saver",
                labels["SyncWindowsEnergySaverLabel.Text"]);
            Assert.Equal(chinese ? "进入或退出省电模式时，同步开启或关闭 Windows 节能模式。" :
                "Turn Windows Energy Saver on or off together with Power Saver.", labels["SyncWindowsEnergySaverDescription.Text"]);
            Assert.Equal(chinese ? "持久设置充电上限" : "Persist charge limit", labels["PersistChargeLimitLabel.Text"]);
            Assert.Equal(chinese ? "下次开机时保持当前充电上限，不自动恢复为 100%。" :
                "Keep the current charge limit after restart instead of resetting to 100%.", labels["PersistChargeLimitDescription.Text"]);
            Assert.All(labels.Values, value => Assert.DoesNotMatch(@"(?i)自动节能|battery[ -]saver|fn\s*\+\s*k", value));
        }
    }

    [Fact]
    public void ActionCatalog_ProvidesAll21ActionsInEnglishAndChinese()
    {
        AppLanguageService.Apply(AppLanguagePreference.English);
        Assert.Equal(21, ActionCatalog.All.Count);
        Assert.All(ActionCatalog.All, a => Assert.False(string.IsNullOrWhiteSpace(a.Label)));

        AppLanguageService.Apply(AppLanguagePreference.Chinese);
        Assert.Equal(21, ActionCatalog.All.Count);
        Assert.All(ActionCatalog.All, a => Assert.False(string.IsNullOrWhiteSpace(a.Label)));
    }
}
