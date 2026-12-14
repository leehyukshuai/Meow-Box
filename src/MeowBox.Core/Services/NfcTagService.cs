using System.ComponentModel;
using MeowBox.Core.Models;

namespace MeowBox.Core.Services;

public sealed class NfcTagService
{
    public const string FactoryBackupFileName = "original-factory.bin";
    private const int DefaultBlockWriteDelayMs = 8;
    private const int ErrorIoDevice = 1117;

    private readonly object _deviceSync = new();
    private readonly Func<INtag5Device> _deviceFactory;
    private readonly Func<(bool HardwarePresent, bool DriverRunning)> _hardwareProbe;
    private readonly string _backupDirectory;
    private readonly int _blockWriteDelayMs;

    public NfcTagService(
        Func<INtag5Device>? deviceFactory = null,
        string? backupDirectory = null,
        Func<(bool HardwarePresent, bool DriverRunning)>? hardwareProbe = null,
        int blockWriteDelayMs = DefaultBlockWriteDelayMs)
    {
        _deviceFactory = deviceFactory ?? (() => new SpbNtag5Device());
        _hardwareProbe = hardwareProbe ?? SpbNtag5Device.ProbeHardwareAndDriver;
        _backupDirectory = string.IsNullOrWhiteSpace(backupDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MeowBox",
                "nfc-backups")
            : backupDirectory;
        _blockWriteDelayMs = Math.Max(0, blockWriteDelayMs);
    }

    public string BackupDirectory => _backupDirectory;

    public string FactoryBackupPath => Path.Combine(_backupDirectory, FactoryBackupFileName);

    public NfcStatusSnapshot GetStatus()
    {
        var (hardwarePresent, driverRunning) = _hardwareProbe();
        var (hasFactoryBackup, backupCount) = InspectBackups();

        var snapshot = new NfcStatusSnapshot
        {
            HardwarePresent = hardwarePresent,
            DriverRunning = driverRunning,
            HasFactoryBackup = hasFactoryBackup,
            BackupCount = backupCount,
            BackupDirectory = _backupDirectory
        };

        if (!hardwarePresent || !driverRunning)
        {
            return snapshot;
        }

        lock (_deviceSync)
        {
            using var device = _deviceFactory();
            try
            {
                device.Connect();
                snapshot.DeviceAccessible = true;

                try
                {
                    var runtime = device.ReadRuntimeStatus();
                    snapshot.HasRuntimeStatus = true;
                    snapshot.Config1Register = runtime.Config1Register;
                    snapshot.SramEnabled = runtime.SramEnabled;
                    snapshot.IsSramMirrorActive = runtime.IsSramMirrorActive;
                    snapshot.ArbiterMode = (int)runtime.ArbiterMode;
                    snapshot.UseCase = (int)runtime.UseCase;
                }
                catch
                {
                    // Runtime register read is best-effort diagnostics; do not mask connectivity.
                }
            }
            catch (Exception ex)
            {
                snapshot.DeviceAccessible = false;
                snapshot.StatusError = ex.Message;
            }
        }

        return snapshot;
    }

    public NfcReadResult ReadTag(CancellationToken cancellationToken = default)
    {
        lock (_deviceSync)
        {
            using var device = _deviceFactory();
            device.Connect();

            var image = device.ReadUserMemory(cancellationToken);
            Ntag5Memory.ValidateImage(image);

            Ntag5RuntimeStatus? runtime = null;
            try
            {
                runtime = device.ReadRuntimeStatus();
            }
            catch
            {
            }

            return BuildReadResult(image, runtime);
        }
    }

    public NfcWriteResult WriteNdef(string kind, string content, string? language = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new ArgumentException("NDEF content cannot be empty.", nameof(content));
        }

        lock (_deviceSync)
        {
            using var device = _deviceFactory();
            device.Connect();

            var currentImage = device.ReadUserMemory(cancellationToken);
            Ntag5Memory.ValidateImage(currentImage);

            var targetImage = string.Equals(kind, NfcRecordKind.Uri, StringComparison.OrdinalIgnoreCase)
                ? NdefCodec.EncodeType5UriImage(content, currentImage)
                : NdefCodec.EncodeType5TextImage(content, language ?? "en", currentImage);

            return WriteImageCore(device, currentImage, targetImage, cancellationToken);
        }
    }

    public NfcWriteResult RestoreImage(byte[] targetImage, CancellationToken cancellationToken = default)
    {
        Ntag5Memory.ValidateImage(targetImage, nameof(targetImage));

        lock (_deviceSync)
        {
            using var device = _deviceFactory();
            device.Connect();

            var currentImage = device.ReadUserMemory(cancellationToken);
            Ntag5Memory.ValidateImage(currentImage);

            return WriteImageCore(device, currentImage, targetImage, cancellationToken);
        }
    }

    public NfcWriteResult RestoreFactoryBackup(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(FactoryBackupPath))
        {
            throw new FileNotFoundException("No original factory backup was found.", FactoryBackupPath);
        }

        var factoryImage = File.ReadAllBytes(FactoryBackupPath);
        Ntag5Memory.ValidateImage(factoryImage, nameof(factoryImage));
        return RestoreImage(factoryImage, cancellationToken);
    }

    private NfcWriteResult WriteImageCore(
        INtag5Device device,
        byte[] currentImage,
        byte[] targetImage,
        CancellationToken cancellationToken)
    {
        Ntag5Memory.ValidateImage(currentImage, nameof(currentImage));
        Ntag5Memory.ValidateImage(targetImage, nameof(targetImage));

        // Safety invariant: always back up the current 2044B user EEPROM before writing any block.
        var (backupPath, factoryCreated) = SavePreWriteBackups(currentImage);

        var changedBlocks = Ntag5Memory.GetChangedBlocks(currentImage, targetImage);
        foreach (var block in changedBlocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Ntag5Memory.ValidateBlockAddress(block);
            var blockData = targetImage.AsSpan(block * Ntag5Memory.BytesPerBlock, Ntag5Memory.BytesPerBlock);
            WriteBlockWithRetry(device, block, blockData, cancellationToken);
        }

        // Full 2044-byte post-write read-back verification.
        var readBackImage = device.ReadUserMemory(cancellationToken);
        Ntag5Memory.ValidateImage(readBackImage);

        var verified = readBackImage.AsSpan().SequenceEqual(targetImage);
        if (!verified)
        {
            var mismatchBlocks = Ntag5Memory.GetChangedBlocks(readBackImage, targetImage);
            throw new IOException(
                $"NFC read-back verification failed: {mismatchBlocks.Count} block(s) did not match expected data (first mismatch: 0x{mismatchBlocks[0]:X3}).");
        }

        Ntag5RuntimeStatus? runtime = null;
        try
        {
            runtime = device.ReadRuntimeStatus();
        }
        catch
        {
        }

        return new NfcWriteResult
        {
            BlocksWritten = changedBlocks.Count,
            Verified = true,
            BackupFilePath = backupPath,
            FactoryBackupCreated = factoryCreated,
            ReadBack = BuildReadResult(readBackImage, runtime)
        };
    }

    private void WriteBlockWithRetry(
        INtag5Device device,
        int block,
        ReadOnlySpan<byte> data,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                device.WriteBlock(block, data);
                if (_blockWriteDelayMs > 0)
                {
                    Thread.Sleep(_blockWriteDelayMs);
                }

                return;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorIoDevice && attempt < 2)
            {
                if (_blockWriteDelayMs > 0)
                {
                    Thread.Sleep(_blockWriteDelayMs * 2);
                }
            }
        }
    }

    private (string BackupFilePath, bool FactoryCreated) SavePreWriteBackups(byte[] currentImage)
    {
        Directory.CreateDirectory(_backupDirectory);

        var factoryCreated = false;
        if (!File.Exists(FactoryBackupPath))
        {
            File.WriteAllBytes(FactoryBackupPath, currentImage);
            factoryCreated = true;
        }

        var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var shortHash = Ntag5Memory.Sha256(currentImage)[..8];
        var backupFilePath = Path.Combine(_backupDirectory, $"nfc-backup-{timestamp}-{shortHash}.bin");
        File.WriteAllBytes(backupFilePath, currentImage);

        return (backupFilePath, factoryCreated);
    }

    private (bool HasFactoryBackup, int BackupCount) InspectBackups()
    {
        try
        {
            if (!Directory.Exists(_backupDirectory))
            {
                return (false, 0);
            }

            var hasFactory = File.Exists(FactoryBackupPath) &&
                new FileInfo(FactoryBackupPath).Length == Ntag5Memory.UserByteCount;
            var count = Directory.EnumerateFiles(_backupDirectory, "*.bin", SearchOption.TopDirectoryOnly).Count();
            return (hasFactory, count);
        }
        catch
        {
            return (false, 0);
        }
    }

    private NfcReadResult BuildReadResult(byte[] image, Ntag5RuntimeStatus? runtime)
    {
        var parsed = NdefCodec.ParseType5Image(image);
        var (hasFactory, backupCount) = InspectBackups();
        return new NfcReadResult
        {
            ImageBase64 = Convert.ToBase64String(image),
            UsedBytes = parsed.UsedBytes,
            TotalBytes = parsed.TotalBytes,
            Sha256 = parsed.Sha256,
            HasCapabilityContainer = parsed.HasCapabilityContainer,
            NdefByteLength = parsed.NdefByteLength,
            Records = parsed.Records,
            SummaryText = parsed.SummaryText,
            HasRuntimeStatus = runtime is not null,
            Config1Register = runtime?.Config1Register ?? 0,
            IsSramMirrorActive = runtime?.IsSramMirrorActive ?? false,
            HasFactoryBackup = hasFactory,
            BackupCount = backupCount
        };
    }
}
