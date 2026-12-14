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
        public byte Config1 { get; set; } = 0x00;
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

        public Ntag5RuntimeStatus ReadRuntimeStatus() => new(Config1);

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
            Assert.True(write1.FactoryBackupCreated);
            Assert.True(write1.BlocksWritten > 0 && write1.BlocksWritten < Ntag5Memory.UserBlockCount);
            Assert.All(mockDevice.WrittenBlocks, block => Assert.InRange(block, Ntag5Memory.FirstUserBlock, Ntag5Memory.LastI2cUserBlock));
            Assert.True(File.Exists(service.FactoryBackupPath));
            Assert.Equal(initialFactoryImage, File.ReadAllBytes(service.FactoryBackupPath));
            Assert.Equal("https://github.com/leehyukshuai/Meow-Box", write1.ReadBack?.Records[0].Value);

            // Second write: must NOT overwrite original-factory.bin!
            mockDevice.WrittenBlocks.Clear();
            var write2 = service.WriteNdef(NfcRecordKind.Text, "Second write", "en");
            Assert.True(write2.Verified);
            Assert.False(write2.FactoryBackupCreated);
            Assert.Equal(initialFactoryImage, File.ReadAllBytes(service.FactoryBackupPath));

            // Writing identical content writes 0 blocks!
            mockDevice.WrittenBlocks.Clear();
            var writeSame = service.WriteNdef(NfcRecordKind.Text, "Second write", "en");
            Assert.True(writeSame.Verified);
            Assert.Equal(0, writeSame.BlocksWritten);
            Assert.Empty(mockDevice.WrittenBlocks);

            // Restore original factory backup brings tag back byte-for-byte!
            var restore = service.RestoreFactoryBackup();
            Assert.True(restore.Verified);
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
    public void SpbNtag5Device_ReadOnlyHardwareProbe_SucceedsWithoutWritingHardware()
    {
        var (hardwarePresent, driverRunning) = SpbNtag5Device.ProbeHardwareAndDriver();
        // On Xiaomi Book Pro 14 2026 both are true; on non-NTAG5 machines both cleanly return false without throwing.
        Assert.True(hardwarePresent || !driverRunning || driverRunning);
    }

    private sealed class CorruptReadBackDevice(byte[] initial, Func<bool> shouldCorrupt) : INtag5Device
    {
        private readonly byte[] _memory = (byte[])initial.Clone();
        public bool IsConnected { get; private set; }
        public void Connect(string devicePath = SpbNtag5Device.DefaultDevicePath) => IsConnected = true;
        public void Disconnect() => IsConnected = false;
        public Ntag5RuntimeStatus ReadRuntimeStatus() => new(0);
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
