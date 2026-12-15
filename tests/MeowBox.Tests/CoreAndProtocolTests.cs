using System.Runtime.InteropServices;
using System.Text.Json;
using MeowBox.Core.Contracts;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using MeowBox.Worker.Services;
using Xunit;

namespace MeowBox.Tests;

public sealed class CoreAndProtocolTests
{
    private static readonly JsonSerializerOptions ProtocolOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void WorkerProtocol_RoundTripsPreviewAndSaverCommands()
    {
        var preview = new WorkerRequest
        {
            Command = WorkerCommandType.PreviewOsd,
            OsdDisplayMode = OsdDisplayMode.IconAndText,
            OsdDurationMs = 900,
            OsdSizePercent = 120
        };

        var json = JsonSerializer.Serialize(preview, ProtocolOptions);
        var parsed = JsonSerializer.Deserialize<WorkerRequest>(json, ProtocolOptions);

        Assert.NotNull(parsed);
        Assert.DoesNotContain("Opacity", json);
        Assert.Equal(WorkerCommandType.PreviewOsd, parsed.Command);
        Assert.Equal(OsdDisplayMode.IconAndText, parsed.OsdDisplayMode);
        Assert.Equal(900, parsed.OsdDurationMs);
        Assert.Equal(120, parsed.OsdSizePercent);

        var saverJson = JsonSerializer.Serialize(new WorkerRequest { Command = WorkerCommandType.EnterBatterySaver }, ProtocolOptions);
        var saverParsed = JsonSerializer.Deserialize<WorkerRequest>(saverJson, ProtocolOptions);
        Assert.Equal(WorkerCommandType.EnterBatterySaver, saverParsed?.Command);
    }

    [Fact]
    public void StandardKeyCatalog_ReverseVirtualKeyLookup_CoversLettersFKeysAndOemKeys()
    {
        Assert.Equal("V", StandardKeyCatalog.GetOptionByVirtualKey(0x56)?.Key);
        Assert.Equal("F1", StandardKeyCatalog.GetOptionByVirtualKey(0x70)?.Key);
        Assert.Equal("OemPipe", StandardKeyCatalog.GetOptionByVirtualKey(0xDC)?.Key);
        Assert.Null(StandardKeyCatalog.GetOptionByVirtualKey(0));

        var chordText = StandardKeyCatalog.BuildKeyChordText("V", [KeyChordModifier.Control, KeyChordModifier.Shift]);
        Assert.Equal("Ctrl + Shift + V", chordText);
    }

    [Fact]
    public void InstalledAppService_FormatFallbackDisplayName_ProducesReadableNames()
    {
        Assert.Equal(
            "steam",
            InstalledAppService.FormatFallbackDisplayName(@"shell:AppsFolder\{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}\Steam\steam.exe"));
        Assert.Equal(
            "WindowsCalculator",
            InstalledAppService.FormatFallbackDisplayName(@"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"));
        Assert.Equal(
            "notepad",
            InstalledAppService.FormatFallbackDisplayName(@"C:\Windows\System32\notepad.exe"));
    }

    [Fact]
    public void TouchpadHardwareSettings_NormalizesPressThresholdsAndFeedback()
    {
        var thresholds = TouchpadHardwareSettings.NormalizeAutomaticPressThresholds(125, 560);
        Assert.Equal(125, thresholds.LightStart);
        Assert.Equal(560, thresholds.DeepStart);
        Assert.True(thresholds.LightRelease < thresholds.LightStart);
        Assert.True(thresholds.DeepRelease < thresholds.DeepStart);

        var strengths = TouchpadHardwareSettings.NormalizeFeedbackStrengths(40, 70);
        Assert.Equal(40, strengths.Normal);
        Assert.Equal(70, strengths.DeepPress);
    }

    [Fact]
    public void OsdPreferences_ClampsBoundsCleanly()
    {
        Assert.Equal(200, OsdPreferences.NormalizeDuration(50));
        Assert.Equal(2000, OsdPreferences.NormalizeDuration(5000));
        Assert.Equal(50, OsdPreferences.NormalizeSize(10));
        Assert.Equal(200, OsdPreferences.NormalizeSize(400));
    }

    [Fact]
    public void AcrylicFallbackKeepsLightTintVisibleAndForegroundContrasting()
    {
        Assert.Equal(1, OsdForm.ResolveAcrylicTint(true).A);
        var light = OsdForm.ResolveAcrylicTint(false);
        Assert.InRange(light.A, (byte)0x55, (byte)0x88);
        Assert.True(light.GetBrightness() > 0.9f);
        Assert.True(OsdForm.GetContentColor(false).GetBrightness() < 0.2f);
        Assert.True(OsdForm.GetContentColor(true).GetBrightness() > 0.8f);
    }

    [Fact]
    public void OsdGlassClearsTheClientAreaToTransparentBlack()
    {
        using var form = new OsdForm();
        // Inspect the native DIB directly. DrawToBitmap converts the result to opaque RGB.
        _ = form.Handle;
        using var surface = new Bitmap(form.Width, form.Height);
        using var graphics = Graphics.FromImage(surface);
        var bounds = form.ClientRectangle;
        var dc = graphics.GetHdc();
        var buffer = OsdForm.BeginBufferedPaint(dc, ref bounds, OsdForm.BpbfTopDownDib, IntPtr.Zero, out var target);
        try
        {
            Assert.NotEqual(IntPtr.Zero, buffer);
            Assert.Equal(0, OsdForm.GetBufferedPaintBits(buffer, out var bits, out var stride));
            var center = (stride * (bounds.Height / 2) + bounds.Width / 2) * 4;
            Marshal.WriteInt32(bits, center, Color.Magenta.ToArgb());
            Assert.True(form.TryPaintGlass(target));
            GdiFlush();
            Assert.Equal(0, Marshal.ReadInt32(bits, center));
        }
        finally
        {
            OsdForm.EndBufferedPaint(buffer, false);
            graphics.ReleaseHdc(dc);
        }
    }

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [Fact]
    public void OldOsdOpacityIsIgnoredAndDroppedOnSave()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var service = new AppConfigService(directory.FullName);
            File.WriteAllText(service.ConfigPath,
                """{"Preferences":{"Osd":{"DurationMs":900,"BackgroundOpacityPercent":100}}}""");
            var config = service.Load();
            Assert.Equal(900, config.Preferences.Osd.DurationMs);
            service.Save(config);
            Assert.DoesNotContain("Opacity", File.ReadAllText(service.ConfigPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void AppConfiguration_DefaultHasExpectedCoreSchema()
    {
        var config = AppConfiguration.CreateDefault();
        var json = JsonSerializer.Serialize(config);
        var roundTrip = JsonSerializer.Deserialize<AppConfiguration>(json);

        Assert.NotNull(roundTrip);
        Assert.NotEmpty(roundTrip.Keys);
        Assert.NotEmpty(roundTrip.Mappings);
        Assert.NotNull(roundTrip.Touchpad);
        Assert.NotNull(roundTrip.Preferences.Osd);
    }

    [Fact]
    public void WindowsPowerModeService_ReadsPowerStatusAndSubscribesCleanly()
    {
        var service = new WindowsPowerModeService();
        Assert.True(service.TryGetPowerStatus(out _, out var percent));
        Assert.InRange(percent, -1, 100);

        using var signaled = new ManualResetEventSlim(false);
        using var subscription = service.SubscribePowerStatusChanges(() => signaled.Set());
        // Windows delivers initial GUID_ACDC_POWER_SOURCE / GUID_BATTERY_PERCENTAGE_REMAINING callback on registration.
        Assert.True(signaled.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(SpinWait.SpinUntil(() => service.EnergySaverEnabled.HasValue, 2000));
    }
}
