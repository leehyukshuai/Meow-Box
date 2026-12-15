using System.Security.Cryptography;

namespace MeowBox.Core.Models;

public static class Ntag5Memory
{
    public const int FirstUserBlock = 0x0000;
    public const int LastI2cUserBlock = 0x01FE;
    public const int LastSramMirrorBlock = 0x003F;
    public const int UserBlockCount = LastI2cUserBlock + 1;
    public const int BytesPerBlock = 4;
    public const int UserByteCount = UserBlockCount * BytesPerBlock;

    public static void ValidateBlockAddress(int blockAddress, string parameterName = "blockAddress")
    {
        if (blockAddress is < FirstUserBlock or > LastI2cUserBlock)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                blockAddress,
                $"NTAG5 user EEPROM block address must be within 0x{FirstUserBlock:X4}..0x{LastI2cUserBlock:X4}.");
        }
    }

    public static void ValidateImage(byte[]? image, string parameterName = "image")
    {
        ArgumentNullException.ThrowIfNull(image, parameterName);
        if (image.Length != UserByteCount)
        {
            throw new ArgumentException(
                $"NTAG5 user memory image must be exactly {UserByteCount} bytes (actual: {image.Length}).",
                parameterName);
        }
    }

    public static IReadOnlyList<int> GetChangedBlocks(ReadOnlySpan<byte> baseline, ReadOnlySpan<byte> target)
    {
        if (baseline.Length != UserByteCount || target.Length != UserByteCount)
        {
            throw new ArgumentException($"Both images must be exactly {UserByteCount} bytes.");
        }

        var changed = new List<int>();
        for (var block = FirstUserBlock; block <= LastI2cUserBlock; block++)
        {
            var offset = block * BytesPerBlock;
            if (!baseline.Slice(offset, BytesPerBlock).SequenceEqual(target.Slice(offset, BytesPerBlock)))
            {
                changed.Add(block);
            }
        }

        return changed;
    }

    public static string Sha256(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));
}

public enum Ntag5ArbiterMode
{
    Normal = 0,
    SramMirror = 1,
    SramPassThrough = 2,
    SramPhdc = 3
}

public enum Ntag5UseCase
{
    I2cTarget = 0,
    I2cController = 1,
    GpioPwm = 2,
    HostInterfaceDisabled = 3
}

public sealed record Ntag5RuntimeStatus(byte Config1Register)
{
    public bool SramEnabled => (Config1Register & 0x02) != 0;

    public Ntag5ArbiterMode ArbiterMode => (Ntag5ArbiterMode)((Config1Register >> 2) & 0x03);

    public Ntag5UseCase UseCase => (Ntag5UseCase)((Config1Register >> 4) & 0x03);

    public bool TransferDirectionNfcToI2c => (Config1Register & 0x01) != 0;

    public bool IsSramMirrorActive => SramEnabled && ArbiterMode == Ntag5ArbiterMode.SramMirror;
}

public static class NfcRecordKind
{
    public const string Text = "Text";
    public const string Uri = "Uri";
    public const string Wifi = "Wifi";
    public const string VCard = "VCard";
    public const string Other = "Other";
}

public enum NfcWifiAuthType
{
    Wpa2Wpa3 = 0,
    Wpa = 1,
    Wep = 2,
    Open = 3
}

public sealed record NfcWifiConfig(
    string Ssid,
    string Password = "",
    NfcWifiAuthType AuthType = NfcWifiAuthType.Wpa2Wpa3);

public sealed record NfcVCardContact(
    string Name,
    string Phone = "",
    string Email = "",
    string Website = "",
    string Organization = "");

public enum NfcTagScenarioKind
{
    Unknown = 0,
    Empty = 1,
    XiaomiShare = 2,
    Wifi = 3,
    WebUrl = 4,
    ContactCard = 5,
    PhoneCall = 6,
    Email = 7,
    TextNote = 8,
    CustomData = 9
}

public sealed record NfcDetectedScenario(
    NfcTagScenarioKind Kind,
    string PrimaryDetail = "",
    string SecondaryDetail = "",
    NfcWifiConfig? WifiConfig = null,
    NfcVCardContact? Contact = null);

public sealed class NfcParsedRecord
{
    public string Kind { get; set; } = NfcRecordKind.Other;

    public int Tnf { get; set; }

    public string Type { get; set; } = string.Empty;

    public string? Language { get; set; }

    public string Value { get; set; } = string.Empty;

    public int PayloadLength { get; set; }

    public string PreviewHex { get; set; } = string.Empty;

    public NfcWifiAuthType? WifiAuthType { get; set; }

    public bool WifiHasPassword { get; set; }
}

public sealed class NfcParsedImage
{
    public bool HasCapabilityContainer { get; set; }

    public byte CcMagic { get; set; }

    public byte CcVersionAccess { get; set; }

    public byte CcMemorySize { get; set; }

    public byte CcFeatureFlags { get; set; }

    public int NdefByteLength { get; set; }

    public int UsedBytes { get; set; }

    public int TotalBytes { get; set; } = Ntag5Memory.UserByteCount;

    public string Sha256 { get; set; } = string.Empty;

    public List<NfcParsedRecord> Records { get; set; } = [];

    public string SummaryText { get; set; } = string.Empty;
}

public sealed class NfcStatusSnapshot
{
    public bool HardwarePresent { get; set; }

    public bool DriverRunning { get; set; }

    public bool DeviceAccessible { get; set; }

    public string? StatusError { get; set; }

    public bool HasRuntimeStatus { get; set; }

    public byte Config1Register { get; set; }

    public bool SramEnabled { get; set; }

    public bool IsSramMirrorActive { get; set; }

    public int ArbiterMode { get; set; }

    public int UseCase { get; set; }

    public bool HasFactoryBackup { get; set; }

    public int BackupCount { get; set; }

    public string BackupDirectory { get; set; } = string.Empty;
}

public sealed class NfcReadResult
{
    public string ImageBase64 { get; set; } = string.Empty;

    public int UsedBytes { get; set; }

    public int TotalBytes { get; set; } = Ntag5Memory.UserByteCount;

    public string Sha256 { get; set; } = string.Empty;

    public bool HasCapabilityContainer { get; set; }

    public int NdefByteLength { get; set; }

    public List<NfcParsedRecord> Records { get; set; } = [];

    public string SummaryText { get; set; } = string.Empty;

    public bool HasRuntimeStatus { get; set; }

    public byte Config1Register { get; set; }

    public bool IsSramMirrorActive { get; set; }

    public bool HasFactoryBackup { get; set; }

    public int BackupCount { get; set; }
}

public sealed class NfcWriteResult
{
    public int BlocksWritten { get; set; }

    public bool Verified { get; set; }

    public string BackupFilePath { get; set; } = string.Empty;

    public bool FactoryBackupCreated { get; set; }

    public NfcReadResult? ReadBack { get; set; }
}
