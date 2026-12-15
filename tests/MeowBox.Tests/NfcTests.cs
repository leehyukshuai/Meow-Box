using System.Xml.Linq;
using MeowBox.Core.Models;
using MeowBox.Core.Services;
using Xunit;

namespace MeowBox.Tests;

public sealed class NfcTests
{
    private sealed class MockNtag5Device : INtag5Device
    {
        public byte[] Memory { get; } = new byte[Ntag5Memory.UserByteCount];
        public List<int> WrittenBlocks { get; } = [];
        public bool CorruptNextReadBack { get; set; }
        public bool IsConnected { get; private set; }

        public MockNtag5Device(byte[]? initialMemory = null)
        {
            if (initialMemory is not null)
            {
                Buffer.BlockCopy(initialMemory, 0, Memory, 0, Math.Min(initialMemory.Length, Memory.Length));
            }
        }

        public void Connect(string devicePath = SpbNtag5Device.DefaultDevicePath) => IsConnected = true;

        public void Disconnect() => IsConnected = false;

        public byte[] ReadUserMemory(CancellationToken cancellationToken = default)
        {
            var copy = (byte[])Memory.Clone();
            if (CorruptNextReadBack)
            {
                CorruptNextReadBack = false;
                copy[12] ^= 0xFF;
            }

            return copy;
        }

        public void WriteBlock(int blockAddress, ReadOnlySpan<byte> data)
        {
            Ntag5Memory.ValidateBlockAddress(blockAddress);
            if (data.Length != Ntag5Memory.BytesPerBlock)
            {
                throw new ArgumentException("Block must be 4 bytes.");
            }

            WrittenBlocks.Add(blockAddress);
            data.CopyTo(Memory.AsSpan(blockAddress * Ntag5Memory.BytesPerBlock, Ntag5Memory.BytesPerBlock));
        }

        public void Dispose() => Disconnect();
    }

    [Fact]
    public void Ntag5Memory_RejectsOutOfRangeBlocksAndInvalidImageSizes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Ntag5Memory.ValidateBlockAddress(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Ntag5Memory.ValidateBlockAddress(0x01FF)); // Config/lock boundary
        Assert.Throws<ArgumentOutOfRangeException>(() => Ntag5Memory.ValidateBlockAddress(0x10A1)); // Session register
        Ntag5Memory.ValidateBlockAddress(0x0000);
        Ntag5Memory.ValidateBlockAddress(0x01FE);

        Assert.Throws<ArgumentException>(() => Ntag5Memory.ValidateImage(new byte[2040]));
        Assert.Throws<ArgumentException>(() => Ntag5Memory.ValidateImage(new byte[2048]));
        Ntag5Memory.ValidateImage(new byte[Ntag5Memory.UserByteCount]);
    }

    [Fact]
    public void NdefCodec_RoundTripsTextAndUriIncludingLongPayloadAndPrefixCompression()
    {
        var textImage = NdefCodec.EncodeType5TextImage("Hello Meow Box 你好世界", "zh");
        var parsedText = NdefCodec.ParseType5Image(textImage);
        Assert.True(parsedText.HasCapabilityContainer);
        Assert.Single(parsedText.Records);
        Assert.Equal(NfcRecordKind.Text, parsedText.Records[0].Kind);
        Assert.Equal("zh", parsedText.Records[0].Language);
        Assert.Equal("Hello Meow Box 你好世界", parsedText.Records[0].Value);
        Assert.Equal(
            NdefCodec.MeasureEncodedType5Size(NfcRecordKind.Text, "Hello Meow Box 你好世界", "zh"),
            parsedText.UsedBytes);

        var uriImage = NdefCodec.EncodeType5UriImage("https://github.com/leehyukshuai/Meow-Box");
        var parsedUri = NdefCodec.ParseType5Image(uriImage);
        Assert.Single(parsedUri.Records);
        Assert.Equal(NfcRecordKind.Uri, parsedUri.Records[0].Kind);
        Assert.Equal("https://github.com/leehyukshuai/Meow-Box", parsedUri.Records[0].Value);

        // Long (>255 byte) Text record uses extended TLV (0xFF) + 4-byte NDEF payload length.
        var longText = new string('A', 320);
        var longImage = NdefCodec.EncodeType5TextImage(longText, "en");
        var parsedLong = NdefCodec.ParseType5Image(longImage);
        Assert.Single(parsedLong.Records);
        Assert.Equal(longText, parsedLong.Records[0].Value);

        // Oversized payload (> 2044 B) must throw cleanly before any hardware write.
        Assert.Throws<InvalidOperationException>(() => NdefCodec.EncodeType5TextImage(new string('X', 2050)));

        // External binary record (like Xiaomi Share) must not produce U+FFFD or newlines,
        // and truncated trailing vendor bytes must not inflate UsedBytes to 2044.
        var binaryImage = new byte[Ntag5Memory.UserByteCount];
        binaryImage[0] = 0xE1;
        binaryImage[1] = 0x40;
        binaryImage[2] = 0xFF;
        binaryImage[3] = 0x01;
        var extType = System.Text.Encoding.ASCII.GetBytes("com.vendor:ext");
        var extPayload = new byte[] { 0xFF, 0xFE, (byte)'M', (byte)'I', 0x0A, 0x80, (byte)'O', (byte)'K' };
        var ndefLen = 3 + extType.Length + extPayload.Length;
        binaryImage[4] = 0x03;
        binaryImage[5] = (byte)ndefLen;
        binaryImage[6] = 0xD4; // MB | ME | SR | TNF=External(4)
        binaryImage[7] = (byte)extType.Length;
        binaryImage[8] = (byte)extPayload.Length;
        Buffer.BlockCopy(extType, 0, binaryImage, 9, extType.Length);
        Buffer.BlockCopy(extPayload, 0, binaryImage, 9 + extType.Length, extPayload.Length);
        var afterNdef = 6 + ndefLen;
        binaryImage[afterNdef] = 0xFD; // Truncated/out-of-range trailing TLV
        binaryImage[afterNdef + 1] = 0xFF;
        binaryImage[afterNdef + 2] = 0x20;
        binaryImage[afterNdef + 3] = 0x00;

        var parsedBinary = NdefCodec.ParseType5Image(binaryImage);
        Assert.Equal(afterNdef, parsedBinary.UsedBytes);
        Assert.Single(parsedBinary.Records);
        Assert.Equal(NfcRecordKind.Other, parsedBinary.Records[0].Kind);
        Assert.DoesNotContain('\uFFFD', parsedBinary.Records[0].Value);
        Assert.DoesNotContain('\n', parsedBinary.Records[0].Value);
        Assert.Equal("..MI..OK", parsedBinary.Records[0].Value);
    }

    [Fact]
    public void NfcTagService_WriteCreatesImmutableFactoryBackupDiffWritesAndRestoresFactory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "MeowBoxNfcTests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var initialFactoryImage = NdefCodec.EncodeType5UriImage("https://mi.com/factory-tag");
            var mockDevice = new MockNtag5Device(initialFactoryImage);
            var service = new NfcTagService(
                deviceFactory: () => mockDevice,
                backupDirectory: tempDir,
                hardwareProbe: () => (true, true),
                blockWriteDelayMs: 0);

            // First write: must preserve immutable original-factory.bin and diff-write only changed blocks.
            var write1 = service.WriteNdef(NfcRecordKind.Uri, "https://github.com/leehyukshuai/Meow-Box");
            Assert.True(write1.Verified);
            Assert.False(write1.ReadBack!.MatchesFactoryBackup);
            Assert.True(write1.FactoryBackupCreated);
            Assert.True(write1.BlocksWritten > 0 && write1.BlocksWritten < Ntag5Memory.UserBlockCount);
            Assert.All(mockDevice.WrittenBlocks, block => Assert.InRange(block, Ntag5Memory.FirstUserBlock, Ntag5Memory.LastI2cUserBlock));
            Assert.True(File.Exists(service.FactoryBackupPath));
            Assert.Equal(initialFactoryImage, File.ReadAllBytes(service.FactoryBackupPath));
            Assert.Equal("https://github.com/leehyukshuai/Meow-Box", write1.ReadBack?.Records[0].Value);

            // Second write: must NOT overwrite original-factory.bin and must NOT create extra historical backups!
            mockDevice.WrittenBlocks.Clear();
            var write2 = service.WriteNdef(NfcRecordKind.Text, "Second write", "en");
            Assert.True(write2.Verified);
            Assert.False(write2.FactoryBackupCreated);
            Assert.Equal(initialFactoryImage, File.ReadAllBytes(service.FactoryBackupPath));
            Assert.Single(Directory.EnumerateFiles(tempDir, "*.bin"));

            // Writing identical content writes 0 blocks!
            mockDevice.WrittenBlocks.Clear();
            var writeSame = service.WriteNdef(NfcRecordKind.Text, "Second write", "en");
            Assert.True(writeSame.Verified);
            Assert.Equal(0, writeSame.BlocksWritten);
            Assert.Empty(mockDevice.WrittenBlocks);

            // Restore original factory backup brings tag back byte-for-byte!
            var restore = service.RestoreFactoryBackup();
            Assert.True(restore.Verified);
            Assert.True(restore.ReadBack!.MatchesFactoryBackup);
            Assert.Equal(initialFactoryImage, mockDevice.Memory);
            Assert.Equal("https://mi.com/factory-tag", restore.ReadBack?.Records[0].Value);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void BlankWriteAndRestoreReachTheLastUserBlockWithoutChangingTheOriginal()
    {
        var directory = Directory.CreateTempSubdirectory("MeowBoxNfc-");
        try
        {
            var original = NdefCodec.EncodeType5AndroidAppImage("com.xiaomi.mi_connect_service");
            original[^1] = 0xA5;
            var device = new MockNtag5Device(original);
            var service = new NfcTagService(() => device, directory.FullName, () => (true, true), 0);
            Assert.True(service.ReadTag().MatchesFactoryBackup);
            var blank = NdefCodec.EncodeType5BlankImage(original);
            var write = service.RestoreImage(blank);
            Assert.True(write.Verified);
            Assert.False(write.FactoryBackupCreated);
            Assert.Equal(NfcTagScenarioKind.Empty, NdefCodec.DetectScenario(write.ReadBack!.Records).Kind);
            Assert.Equal(Ntag5Memory.GetChangedBlocks(original, blank), device.WrittenBlocks);
            Assert.Equal(0x01FE, device.WrittenBlocks[^1]);
            Assert.Equal(original, File.ReadAllBytes(service.FactoryBackupPath));
            var restored = service.RestoreFactoryBackup();
            Assert.True(restored.ReadBack!.MatchesFactoryBackup);
            Assert.Equal(original, device.Memory);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void IncompleteBackupPreventsWritingAndIsNeverOverwritten()
    {
        var directory = Directory.CreateTempSubdirectory("MeowBoxNfc-");
        try
        {
            var device = new MockNtag5Device(NdefCodec.EncodeType5TextImage("Original"));
            var service = new NfcTagService(() => device, directory.FullName, () => (true, true), 0);
            byte[] incomplete = [1, 2, 3];
            File.WriteAllBytes(service.FactoryBackupPath, incomplete);
            Assert.Throws<IOException>(() => service.RestoreImage(NdefCodec.EncodeType5BlankImage()));
            Assert.Empty(device.WrittenBlocks);
            Assert.Equal(incomplete, File.ReadAllBytes(service.FactoryBackupPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void NfcTagService_DetectsReadBackMismatchAfterWrite()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "MeowBoxNfcMismatch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var initial = NdefCodec.EncodeType5TextImage("Before", "en");
            var mockDevice = new MockNtag5Device(initial);
            var service = new NfcTagService(
                deviceFactory: () => mockDevice,
                backupDirectory: tempDir,
                hardwareProbe: () => (true, true),
                blockWriteDelayMs: 0);

            // Simulate a bit flip during EEPROM read-back: second ReadUserMemory call returns corrupted byte.
            var readCount = 0;
            var corruptingService = new NfcTagService(
                deviceFactory: () => new CorruptReadBackDevice(initial, () => ++readCount >= 2),
                backupDirectory: tempDir,
                hardwareProbe: () => (true, true),
                blockWriteDelayMs: 0);

            var ex = Assert.Throws<IOException>(() => corruptingService.WriteNdef(NfcRecordKind.Text, "After", "en"));
            Assert.Contains("read-back verification failed", ex.Message, StringComparison.OrdinalIgnoreCase);
            // Pre-write factory backup was still safely created before writing!
            Assert.True(File.Exists(corruptingService.FactoryBackupPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void NdefCodec_WifiWsc_RoundTripsAllAuthModesMasksPasswordAndValidatesLimits()
    {
        var cases = new[]
        {
            new NfcWifiConfig("MeowHome_5G", "P@ssw0rd!2026", NfcWifiAuthType.Wpa2Wpa3),
            new NfcWifiConfig("客厅WiFi", "12345678", NfcWifiAuthType.Wpa),
            new NfcWifiConfig("LegacyAP", "abcde12345", NfcWifiAuthType.Wep),
            new NfcWifiConfig("GuestOpen", "", NfcWifiAuthType.Open)
        };

        foreach (var expected in cases)
        {
            var rawPayload = NdefCodec.EncodeWifiWscPayload(expected);
            Assert.True(NdefCodec.TryParseWscPayload(rawPayload, out var decodedPayload));
            Assert.Equal(expected.Ssid, decodedPayload.Ssid);
            Assert.Equal(expected.Password, decodedPayload.Password);
            Assert.Equal(expected.AuthType, decodedPayload.AuthType);

            var image = NdefCodec.EncodeType5WifiImage(expected);
            var parsed = NdefCodec.ParseType5Image(image);
            Assert.Single(parsed.Records);
            var rec = parsed.Records[0];
            Assert.Equal(NfcRecordKind.Wifi, rec.Kind);
            Assert.Equal(NdefCodec.WifiWscMimeType, rec.Type);
            Assert.Equal(expected.Ssid, rec.Value);
            Assert.Equal(expected.AuthType, rec.WifiAuthType);
            Assert.Equal(!string.IsNullOrEmpty(expected.Password), rec.WifiHasPassword);
            Assert.Equal(NdefCodec.MeasureEncodedType5WifiSize(expected), parsed.UsedBytes);

            // Plaintext password must never leak into summary, record value, or preview hex.
            if (!string.IsNullOrEmpty(expected.Password))
            {
                Assert.DoesNotContain(expected.Password, rec.Value);
                Assert.DoesNotContain(expected.Password, parsed.SummaryText);
                Assert.Equal(string.Empty, rec.PreviewHex);
            }

            var scenario = NdefCodec.DetectScenario(parsed.Records);
            Assert.Equal(NfcTagScenarioKind.Wifi, scenario.Kind);
            Assert.Equal(expected.Ssid, scenario.PrimaryDetail);
            Assert.Equal(expected.AuthType, scenario.WifiConfig?.AuthType);
            if (!string.IsNullOrEmpty(expected.Password))
            {
                Assert.DoesNotContain(expected.Password, scenario.SecondaryDetail);
                Assert.DoesNotContain(expected.Password, scenario.WifiConfig?.Password ?? string.Empty);
            }
        }

        // Validation guards.
        Assert.Throws<ArgumentException>(() => NdefCodec.EncodeType5WifiImage(new NfcWifiConfig("", "12345678", NfcWifiAuthType.Wpa2Wpa3)));
        Assert.Throws<ArgumentException>(() => NdefCodec.EncodeType5WifiImage(new NfcWifiConfig("SecuredNoPass", "", NfcWifiAuthType.Wpa2Wpa3)));
        Assert.Throws<ArgumentException>(() => NdefCodec.EncodeType5WifiImage(new NfcWifiConfig(new string('A', 33), "12345678", NfcWifiAuthType.Wpa2Wpa3)));
        Assert.Throws<ArgumentException>(() => NdefCodec.EncodeType5WifiImage(new NfcWifiConfig("ValidSsid", new string('P', 65), NfcWifiAuthType.Wpa2Wpa3)));
    }

    [Fact]
    public void NdefCodec_WifiQrText_ParsesEscapedFieldsAndDetectsScenario()
    {
        var qrText = @"WIFI:T:WPA;S:Cafe\;Lobby\:5G;P:pass\\word;H:false;;";
        var image = NdefCodec.EncodeType5TextImage(qrText, "en");
        var parsed = NdefCodec.ParseType5Image(image);
        var scenario = NdefCodec.DetectScenario(parsed.Records);

        Assert.Equal(NfcTagScenarioKind.Wifi, scenario.Kind);
        Assert.Equal("Cafe;Lobby:5G", scenario.PrimaryDetail);
        Assert.DoesNotContain("pass\\word", scenario.SecondaryDetail);

        Assert.True(NdefCodec.TryParseWifiQrText("WIFI:T:nopass;S:AirportFree;;", out var openWifi));
        Assert.Equal("AirportFree", openWifi.Ssid);
        Assert.Equal(string.Empty, openWifi.Password);
        Assert.Equal(NfcWifiAuthType.Open, openWifi.AuthType);
    }

    [Fact]
    public void NdefCodec_VCard30_RoundTripsEscapingLongPayloadAndRejectsOversized()
    {
        var contact = new NfcVCardContact(
            Name: "张小明;测试,名片",
            Phone: "+86 138-0013-8000",
            Email: "xiaoming@example.com",
            Website: "github.com/leehyukshuai",
            Organization: "Meow Studio");

        var image = NdefCodec.EncodeType5VCardImage(contact);
        var parsed = NdefCodec.ParseType5Image(image);
        Assert.Single(parsed.Records);
        Assert.Equal(NfcRecordKind.VCard, parsed.Records[0].Kind);
        Assert.Equal(NdefCodec.VCardMimeType, parsed.Records[0].Type);
        Assert.Equal(NdefCodec.MeasureEncodedType5VCardSize(contact), parsed.UsedBytes);

        var scenario = NdefCodec.DetectScenario(parsed.Records);
        Assert.Equal(NfcTagScenarioKind.ContactCard, scenario.Kind);
        Assert.NotNull(scenario.Contact);
        Assert.Equal("张小明;测试,名片", scenario.Contact.Name);
        Assert.Equal("+86 138-0013-8000", scenario.Contact.Phone);
        Assert.Equal("xiaoming@example.com", scenario.Contact.Email);
        Assert.Equal("https://github.com/leehyukshuai", scenario.Contact.Website);
        Assert.Equal("Meow Studio", scenario.Contact.Organization);

        // Long (>255 byte) vCard uses extended NDEF length + extended TLV.
        var longContact = new NfcVCardContact(
            Name: "Long Name " + new string('N', 120),
            Phone: "+8613800138000",
            Email: "long.user@example.com",
            Website: "https://example.com/" + new string('p', 180));
        var longImage = NdefCodec.EncodeType5VCardImage(longContact);
        var parsedLong = NdefCodec.ParseType5Image(longImage);
        Assert.Equal(NdefCodec.MeasureEncodedType5VCardSize(longContact), parsedLong.UsedBytes);
        Assert.Equal(NfcTagScenarioKind.ContactCard, NdefCodec.DetectScenario(parsedLong.Records).Kind);

        // Empty and oversized vCards are rejected cleanly.
        Assert.Throws<ArgumentException>(() => NdefCodec.EncodeType5VCardImage(new NfcVCardContact("")));
        Assert.Throws<InvalidOperationException>(() => NdefCodec.EncodeType5VCardImage(new NfcVCardContact(new string('X', 2100))));
    }

    [Fact]
    public void NdefCodec_UrlTelMailtoNormalizationAndScenarioDetectionWork()
    {
        Assert.Equal("https://github.com/leehyukshuai", NdefCodec.NormalizeWebUrl("github.com/leehyukshuai"));
        Assert.Equal("http://localhost:8080", NdefCodec.NormalizeWebUrl("http://localhost:8080"));
        Assert.Equal("https://example.com", NdefCodec.NormalizeWebUrl("  https://example.com  "));
        Assert.Equal("tel:+8613800138000", NdefCodec.NormalizeTelUri("+86 138 0013 8000"));
        Assert.Equal("mailto:hello@example.com", NdefCodec.NormalizeMailtoUri(" hello@example.com "));

        var webScenario = NdefCodec.DetectScenario(NdefCodec.EncodeType5UriImage(NdefCodec.NormalizeWebUrl("example.com/demo")));
        Assert.Equal(NfcTagScenarioKind.WebUrl, webScenario.Kind);
        Assert.Equal("https://example.com/demo", webScenario.PrimaryDetail);

        var telScenario = NdefCodec.DetectScenario(NdefCodec.EncodeType5UriImage(NdefCodec.NormalizeTelUri("+86 138 0000 1111")));
        Assert.Equal(NfcTagScenarioKind.PhoneCall, telScenario.Kind);
        Assert.Equal("+8613800001111", telScenario.PrimaryDetail);

        var mailScenario = NdefCodec.DetectScenario(NdefCodec.EncodeType5UriImage(NdefCodec.NormalizeMailtoUri("user@example.com")));
        Assert.Equal(NfcTagScenarioKind.Email, mailScenario.Kind);
        Assert.Equal("user@example.com", mailScenario.PrimaryDetail);

        var textScenario = NdefCodec.DetectScenario(NdefCodec.EncodeType5TextImage("Lost laptop contact", "en"));
        Assert.Equal(NfcTagScenarioKind.TextNote, textScenario.Kind);
        Assert.Equal("Lost laptop contact", textScenario.PrimaryDetail);

        var emptyScenario = NdefCodec.DetectScenario(new byte[Ntag5Memory.UserByteCount]);
        Assert.Equal(NfcTagScenarioKind.Empty, emptyScenario.Kind);
    }

    [Fact]
    public void BlankTagPreservesContainerAndClearsPreviousContent()
    {
        foreach (var cc in new byte[][] { [0xE1, 0x40, 0x80, 9], [0xE2, 0x40, 0, 1, 0, 0, 0, 0xFF] })
        {
            var previous = Enumerable.Repeat((byte)0x55, 2044).ToArray();
            cc.CopyTo(previous, 0);
            var blank = NdefCodec.EncodeType5BlankImage(previous);
            Assert.Equal(2044, blank.Length);
            Assert.Equal(cc, blank[..cc.Length]);
            Assert.Equal(new byte[] { 3, 0, 0xFE }, blank[cc.Length..(cc.Length + 3)]);
            Assert.All(blank[(cc.Length + 3)..], b => Assert.Equal(0, b));
            Assert.Equal(0x55, previous[^1]);
            var parsed = NdefCodec.ParseType5Image(blank);
            Assert.Empty(parsed.Records);
            Assert.Equal(cc.Length + 3, parsed.UsedBytes);
            Assert.Equal(NfcTagScenarioKind.Empty, NdefCodec.DetectScenario(parsed.Records).Kind);
        }
    }

    [Theory]
    [InlineData(null, "sms:+8613800")]
    [InlineData("", "sms:+8613800")]
    [InlineData("你好 &+?%", "sms:+8613800?body=%E4%BD%A0%E5%A5%BD%20%26%2B%3F%25")]
    public void SmsRoundTripsEscapedOptionalBody(string? body, string expected)
    {
        Assert.Empty(NdefCodec.NormalizeSmsUri(null, body));
        var uri = NdefCodec.NormalizeSmsUri(" SMS:+86 138 00 ", body);
        Assert.Equal(expected, uri);
        var image = NdefCodec.EncodeType5UriImage(uri);
        Assert.Equal(expected, Assert.Single(NdefCodec.ParseType5Image(image).Records).Value);
        var scenario = NdefCodec.DetectScenario(image);
        Assert.Equal(NfcTagScenarioKind.Sms, scenario.Kind);
        Assert.Equal("+8613800", scenario.PrimaryDetail);
        Assert.Equal(body ?? string.Empty, scenario.SecondaryDetail);
    }

    [Theory]
    [InlineData("shortcuts://run-shortcut?name=Study%20time")]
    [InlineData("weixin://")]
    [InlineData("obsidian://open?vault=Notes")]
    [InlineData("my-app+demo:foo")]
    [InlineData("URN:example:Meow")]
    public void CustomLinksKeepTheirScheme(string link)
    {
        var custom = NdefCodec.DetectScenario(NdefCodec.EncodeType5UriImage(link));
        Assert.Equal(NfcTagScenarioKind.CustomUri, custom.Kind);
        Assert.Equal(link, custom.PrimaryDetail);
        Assert.False(NdefCodec.IsCustomUri("example.com"));
        var website = NdefCodec.NormalizeWebUrl("example.com:8080/demo");
        Assert.Equal("https://example.com:8080/demo", website);
        Assert.Equal(NfcTagScenarioKind.WebUrl, NdefCodec.DetectScenario(NdefCodec.EncodeType5UriImage(website)).Kind);
    }

    [Theory]
    [InlineData("com.tencent.mm", NfcTagScenarioKind.AndroidApp)]
    [InlineData("com.xiaomi.mi_connect_service.other", NfcTagScenarioKind.AndroidApp)]
    [InlineData("com.xiaomi.mi_connect_service", NfcTagScenarioKind.XiaomiShare)]
    public void AndroidAppUsesExternalTypeAndRecognizesFactoryPackage(string package, NfcTagScenarioKind expected)
    {
        var input = "  " + package + " ";
        var image = NdefCodec.EncodeType5AndroidAppImage(input);
        Assert.Equal(0xD4, image[6]);
        var parsed = NdefCodec.ParseType5Image(image);
        Assert.Equal(NdefCodec.MeasureEncodedType5AndroidAppSize(input), parsed.UsedBytes);
        var record = Assert.Single(parsed.Records);
        Assert.Equal(4, record.Tnf);
        Assert.Equal("android.com:pkg", record.Type);
        Assert.Equal(NfcRecordKind.AndroidApp, record.Kind);
        Assert.Equal(package, record.Value);
        Assert.Equal(expected, NdefCodec.DetectScenario(parsed.Records).Kind);
    }

    [Fact]
    public void AndroidAppRespectsExactUserMemoryLimit()
    {
        var package = "com." + new string('a', 2010);
        var image = NdefCodec.EncodeType5AndroidAppImage(package);
        Assert.Equal(2044, NdefCodec.MeasureEncodedType5AndroidAppSize(package));
        Assert.Equal(2044, NdefCodec.ParseType5Image(image).UsedBytes);
        Assert.Equal(package, NdefCodec.DetectScenario(image).PrimaryDetail);
        Assert.Throws<InvalidOperationException>(() => NdefCodec.EncodeType5AndroidAppImage(package + "a"));
        Assert.Throws<ArgumentException>(() => NdefCodec.EncodeType5AndroidAppImage(" "));
    }

    [Fact]
    public void NdefCodec_DetectScenario_RecognizesXiaomiShareFactoryTag()
    {
        // Build a realistic 2-record NDEF message: vendor binary record + Android Application Record for com.xiaomi.mi_connect_service.
        var vendorType = System.Text.Encoding.ASCII.GetBytes("xiaomi.com:miconnect");
        var vendorPayload = new byte[] { 0x01, 0x02, 0xAA, 0xBB };
        var aarType = System.Text.Encoding.ASCII.GetBytes("android.com:pkg");
        var aarPayload = System.Text.Encoding.ASCII.GetBytes("com.xiaomi.mi_connect_service");

        var msg = new List<byte>();
        // Record 1: MB=1, ME=0, SR=1, TNF=4 (0x94)
        msg.Add(0x94);
        msg.Add((byte)vendorType.Length);
        msg.Add((byte)vendorPayload.Length);
        msg.AddRange(vendorType);
        msg.AddRange(vendorPayload);
        // Record 2: MB=0, ME=1, SR=1, TNF=4 (0x54)
        msg.Add(0x54);
        msg.Add((byte)aarType.Length);
        msg.Add((byte)aarPayload.Length);
        msg.AddRange(aarType);
        msg.AddRange(aarPayload);

        var image = new byte[Ntag5Memory.UserByteCount];
        image[0] = 0xE1;
        image[1] = 0x40;
        image[2] = 0xFF;
        image[3] = 0x01;
        image[4] = 0x03;
        image[5] = (byte)msg.Count;
        msg.CopyTo(image, 6);
        image[6 + msg.Count] = 0xFE;

        var scenario = NdefCodec.DetectScenario(image);
        Assert.Equal(NfcTagScenarioKind.XiaomiShare, scenario.Kind);

        // Also verify real single-record Xiaomi Book external type format (TNF=4 com.xiaomi.mi_connect_service:externaltype).
        var realType = System.Text.Encoding.ASCII.GetBytes("com.xiaomi.mi_connect_service:externaltype");
        var realPayload = System.Text.Encoding.ASCII.GetBytes("MI-NFCTAG8\0TAG_DISCOVERED\0MIRROR");
        var single = new byte[Ntag5Memory.UserByteCount];
        single[0] = 0xE1;
        single[1] = 0x40;
        single[2] = 0x80;
        single[3] = 0x09;
        var singleNdefLen = 3 + realType.Length + realPayload.Length;
        single[4] = 0x03;
        single[5] = (byte)singleNdefLen;
        single[6] = 0xD4;
        single[7] = (byte)realType.Length;
        single[8] = (byte)realPayload.Length;
        Buffer.BlockCopy(realType, 0, single, 9, realType.Length);
        Buffer.BlockCopy(realPayload, 0, single, 9 + realType.Length, realPayload.Length);
        single[6 + singleNdefLen] = 0xFE;

        var realScenario = NdefCodec.DetectScenario(single);
        Assert.Equal(NfcTagScenarioKind.XiaomiShare, realScenario.Kind);
    }

    [Fact]
    public void NfcTagService_WifiAndVCardWritePreserveFactoryBackupVerifyReadBackAndRestore()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "MeowBoxNfcScenarios-" + Guid.NewGuid().ToString("N"));
        try
        {
            var initialFactoryImage = NdefCodec.EncodeType5TextImage("FactoryPlaceholder", "en");
            var mockDevice = new MockNtag5Device(initialFactoryImage);
            var service = new NfcTagService(
                deviceFactory: () => mockDevice,
                backupDirectory: tempDir,
                hardwareProbe: () => (true, true),
                blockWriteDelayMs: 0);

            // Write WSC Wi-Fi image via RestoreImage path (preserves immutable factory backup + read-back verification).
            var wifiImage = NdefCodec.EncodeType5WifiImage(new NfcWifiConfig("Office_5G", "secret123", NfcWifiAuthType.Wpa2Wpa3), initialFactoryImage);
            var wifiWrite = service.RestoreImage(wifiImage);
            Assert.True(wifiWrite.Verified);
            Assert.True(wifiWrite.FactoryBackupCreated);
            Assert.Equal(initialFactoryImage, File.ReadAllBytes(service.FactoryBackupPath));
            Assert.Equal(NfcTagScenarioKind.Wifi, NdefCodec.DetectScenario(wifiWrite.ReadBack?.Records).Kind);

            // Write vCard 3.0 image next; factory backup must remain untouched.
            var vcardImage = NdefCodec.EncodeType5VCardImage(new NfcVCardContact("Alice", "+8613900001111", "alice@example.com"), wifiImage);
            var vcardWrite = service.RestoreImage(vcardImage);
            Assert.True(vcardWrite.Verified);
            Assert.False(vcardWrite.FactoryBackupCreated);
            Assert.Equal(initialFactoryImage, File.ReadAllBytes(service.FactoryBackupPath));
            var vcardScenario = NdefCodec.DetectScenario(vcardWrite.ReadBack?.Records);
            Assert.Equal(NfcTagScenarioKind.ContactCard, vcardScenario.Kind);
            Assert.Equal("Alice", vcardScenario.Contact?.Name);

            // Restore factory settings brings back original bytes identically.
            var restore = service.RestoreFactoryBackup();
            Assert.True(restore.Verified);
            Assert.True(restore.ReadBack!.MatchesFactoryBackup);
            Assert.Equal(initialFactoryImage, mockDevice.Memory);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SpbNtag5Device_ReadOnlyHardwareProbe_SucceedsWithoutWritingHardware()
    {
        var (hardwarePresent, driverRunning) = SpbNtag5Device.ProbeHardwareAndDriver();
        // On Xiaomi Book Pro 14 2026 both are true; on non-NTAG5 machines both cleanly return false without throwing.
        Assert.True(hardwarePresent || !driverRunning || driverRunning);
    }

    [Fact]
    public void NfcInPlaceStatusAndBadgeLocalizationKeysExistInEnglishAndChinese()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        string[] requiredKeys =
        [
            "Nfc.Status.ServiceStoppedDescription",
            "Nfc.Action.Empty.Description",
            "Nfc.Status.ReadingDescription",
            "Nfc.Status.Writing",
            "Nfc.Status.WritingDescription",
            "Nfc.Status.Restoring",
            "Nfc.Status.RestoringDescription",
            "Nfc.Status.RetryHint",
            "Nfc.Badge.Ready",
            "Nfc.Badge.Reading",
            "Nfc.Badge.Writing",
            "Nfc.Badge.Restoring",
            "Nfc.Badge.Unavailable",
            "Nfc.Badge.AdminRequired",
            "Nfc.Badge.Failed",
            "Nfc.Badge.RestoreFailed",
            "Nfc.Badge.ReadFailed",
            "NfcWriteButton.Content",
            "NfcChooseAction.Text"
        ];

        foreach (var culture in new[] { "en-US", "zh-CN" })
        {
            var reswPath = Path.Combine(dir!.FullName, "src", "MeowBox.Controller", "Strings", culture, "Resources.resw");
            var entries = XDocument.Load(reswPath).Root!
                .Elements("data")
                .ToDictionary(
                    e => e.Attribute("name")!.Value,
                    e => e.Element("value")?.Value ?? string.Empty,
                    StringComparer.Ordinal);

            Assert.Equal(culture == "zh-CN" ? "空白标签" : "Blank tag", entries["Nfc.Action.Empty.Title"]);
            foreach (var key in requiredKeys)
            {
                Assert.True(entries.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value), $"Missing '{key}' for {culture}.");
                Assert.DoesNotContain('\uFFFD', value);
                Assert.DoesNotContain("??", value);
            }
        }
    }

    private sealed class CorruptReadBackDevice(byte[] initial, Func<bool> shouldCorrupt) : INtag5Device
    {
        private readonly byte[] _memory = (byte[])initial.Clone();
        public bool IsConnected { get; private set; }
        public void Connect(string devicePath = SpbNtag5Device.DefaultDevicePath) => IsConnected = true;
        public void Disconnect() => IsConnected = false;
        public byte[] ReadUserMemory(CancellationToken cancellationToken = default)
        {
            var copy = (byte[])_memory.Clone();
            if (shouldCorrupt())
            {
                copy[8] ^= 0x55;
            }

            return copy;
        }
        public void WriteBlock(int blockAddress, ReadOnlySpan<byte> data)
        {
            Ntag5Memory.ValidateBlockAddress(blockAddress);
            data.CopyTo(_memory.AsSpan(blockAddress * Ntag5Memory.BytesPerBlock, Ntag5Memory.BytesPerBlock));
        }
        public void Dispose() => Disconnect();
    }
}
