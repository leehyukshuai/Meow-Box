using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using MeowBox.Core.Models;

namespace MeowBox.Core.Services;

public interface INtag5Device : IDisposable
{
    bool IsConnected { get; }

    void Connect(string devicePath = SpbNtag5Device.DefaultDevicePath);

    void Disconnect();

    byte[] ReadUserMemory(CancellationToken cancellationToken = default);

    Ntag5RuntimeStatus ReadRuntimeStatus();

    void WriteBlock(int blockAddress, ReadOnlySpan<byte> data);
}

public sealed class SpbNtag5Device : INtag5Device
{
    public const string DefaultDevicePath = @"\\.\SPBNFC01";
    public const string HardwarePnpRegistryPath = @"SYSTEM\CurrentControlSet\Enum\ACPI\NTAG5332";
    public const string DriverServiceName = "NTAG5Driver";

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint IoctlOpen = 0x04000400;
    private const uint IoctlClose = 0x04000404;
    private const uint IoctlWriteRead = 0x04000410;
    private const int ConfigSessionBlockAddress = 0x10A1;
    private const byte Config1RegisterAddress = 0x01;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceRunningState = 4;

    private SafeFileHandle? _handle;

    public bool IsConnected => _handle is { IsInvalid: false, IsClosed: false };

    public static (bool HardwarePresent, bool DriverRunning) ProbeHardwareAndDriver()
    {
        var hardwarePresent = false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(HardwarePnpRegistryPath);
            hardwarePresent = key is not null && key.SubKeyCount > 0;
        }
        catch
        {
        }

        var driverRunning = false;
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm != IntPtr.Zero)
        {
            try
            {
                var svc = OpenService(scm, DriverServiceName, ServiceQueryStatus);
                if (svc != IntPtr.Zero)
                {
                    try
                    {
                        if (QueryServiceStatus(svc, out var status))
                        {
                            driverRunning = status.CurrentState == ServiceRunningState;
                        }
                    }
                    finally
                    {
                        CloseServiceHandle(svc);
                    }
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        return (hardwarePresent, driverRunning);
    }

    public void Connect(string devicePath = DefaultDevicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            throw new ArgumentException("Device path cannot be empty.", nameof(devicePath));
        }

        Disconnect();
        var handle = CreateFile(
            devicePath.Trim(),
            GenericRead | GenericWrite,
            0,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw CreateDriverException("Failed to open NTAG5 driver device", error);
        }

        _handle = handle;
        try
        {
            Control(IoctlOpen, null, null, out _);
        }
        catch
        {
            _handle.Dispose();
            _handle = null;
            throw;
        }
    }

    public void Disconnect()
    {
        if (!IsConnected)
        {
            _handle?.Dispose();
            _handle = null;
            return;
        }

        try
        {
            Control(IoctlClose, null, null, out _);
        }
        catch
        {
        }
        finally
        {
            _handle?.Dispose();
            _handle = null;
        }
    }

    public byte[] ReadUserMemory(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var result = new byte[Ntag5Memory.UserByteCount];
        const int blocksPerRequest = 16;

        for (var block = Ntag5Memory.FirstUserBlock; block <= Ntag5Memory.LastI2cUserBlock;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blockCount = Math.Min(blocksPerRequest, Ntag5Memory.UserBlockCount - block);
            var chunk = ReadMemory(block, blockCount * Ntag5Memory.BytesPerBlock);
            Buffer.BlockCopy(chunk, 0, result, block * Ntag5Memory.BytesPerBlock, chunk.Length);
            block += blockCount;
        }

        return result;
    }

    public Ntag5RuntimeStatus ReadRuntimeStatus()
    {
        var config1 = ReadRegister(ConfigSessionBlockAddress, Config1RegisterAddress);
        return new Ntag5RuntimeStatus(config1);
    }

    public void WriteBlock(int blockAddress, ReadOnlySpan<byte> data)
    {
        EnsureConnected();
        // Hard safety boundary: NEVER allow writes outside user EEPROM 0x0000..0x01FE.
        Ntag5Memory.ValidateBlockAddress(blockAddress);
        if (data.Length != Ntag5Memory.BytesPerBlock)
        {
            throw new ArgumentException($"Each NTAG5 block write must be exactly {Ntag5Memory.BytesPerBlock} bytes.", nameof(data));
        }

        var request = new byte[2 + Ntag5Memory.BytesPerBlock];
        request[0] = (byte)(blockAddress >> 8);
        request[1] = (byte)blockAddress;
        data.CopyTo(request.AsSpan(2));

        if (!WriteFile(Handle, request, request.Length, out var written, IntPtr.Zero))
        {
            throw CreateDriverException($"Failed to write block 0x{blockAddress:X3}", Marshal.GetLastWin32Error());
        }

        if (written != request.Length)
        {
            throw new IOException($"Driver accepted {written}/{request.Length} bytes while writing block 0x{blockAddress:X3}.");
        }
    }

    public void Dispose()
    {
        Disconnect();
        GC.SuppressFinalize(this);
    }

    private byte[] ReadMemory(int blockAddress, int byteCount)
    {
        EnsureConnected();
        Ntag5Memory.ValidateBlockAddress(blockAddress);

        var startOffset = blockAddress * Ntag5Memory.BytesPerBlock;
        if (byteCount < 1 || startOffset + byteCount > Ntag5Memory.UserByteCount)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        }

        var address = new[] { (byte)(blockAddress >> 8), (byte)blockAddress };
        var output = new byte[byteCount];
        Control(IoctlWriteRead, address, output, out var returned);
        if (returned != byteCount)
        {
            throw new IOException($"Driver returned {returned} bytes, expected {byteCount} bytes.");
        }

        return output;
    }

    private byte ReadRegister(int blockAddress, byte registerAddress)
    {
        EnsureConnected();
        if (blockAddress is < 0 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(blockAddress));
        }

        var request = new[]
        {
            (byte)(blockAddress >> 8),
            (byte)blockAddress,
            registerAddress
        };
        var output = new byte[1];
        Control(IoctlWriteRead, request, output, out var returned);
        if (returned != output.Length)
        {
            throw new IOException($"Driver returned {returned} bytes while reading register.");
        }

        return output[0];
    }

    private SafeFileHandle Handle => IsConnected
        ? _handle!
        : throw new InvalidOperationException("NTAG5 device is not connected.");

    private void EnsureConnected() => _ = Handle;

    private void Control(uint code, byte[]? input, byte[]? output, out int returned)
    {
        if (!DeviceIoControl(
                Handle,
                code,
                input,
                input?.Length ?? 0,
                output,
                output?.Length ?? 0,
                out returned,
                IntPtr.Zero))
        {
            throw CreateDriverException($"Driver IOCTL 0x{code:X8} failed", Marshal.GetLastWin32Error());
        }
    }

    private static Exception CreateDriverException(string operation, int error)
    {
        var hint = error switch
        {
            2 or 3 => @"NTAG5Driver device \\.\SPBNFC01 was not found.",
            5 => "Access denied. Ensure the background service is running with administrator rights.",
            31 => "Device could not complete the request.",
            1117 => "I2C bus did not respond (EEPROM write cycle or NFC RF arbitration busy).",
            _ => "Check ACPI\\NTAG5332 device and NTAG5Driver status."
        };
        return new Win32Exception(error, $"{operation}: {hint} (Win32 error {error})");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        byte[]? inputBuffer,
        int inputLength,
        byte[]? outputBuffer,
        int outputLength,
        out int bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(
        SafeFileHandle file,
        byte[] buffer,
        int bytesToWrite,
        out int bytesWritten,
        IntPtr overlapped);

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
