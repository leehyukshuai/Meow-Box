using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using MeowBox.Core.Models;

namespace MeowBox.Core.Services;

public sealed class NativeActionService
{
    private static readonly object BrightnessDeviceSync = new();
    private readonly Func<UnelevatedLaunchRequest, (bool Success, string ErrorMessage)> _unelevatedLauncher;

    public NativeActionService()
        : this(DefaultUnelevatedLaunch)
    {
    }

    internal NativeActionService(Func<UnelevatedLaunchRequest, (bool Success, string ErrorMessage)> unelevatedLauncher)
    {
        _unelevatedLauncher = unelevatedLauncher ?? throw new ArgumentNullException(nameof(unelevatedLauncher));
    }

    private static (bool Success, string ErrorMessage) DefaultUnelevatedLaunch(UnelevatedLaunchRequest request)
    {
        var started = UnelevatedProcessLauncher.TryStart(request, out var errorMessage);
        return (started, errorMessage);
    }

    public void OpenSettings()
    {
        SendKeyChord(VkLetterI, [VkLeftWindows]);
    }

    public void OpenProjection()
    {
        Launch(@"C:\Windows\System32\DisplaySwitch.exe");
    }

    public void OpenCalculator()
    {
        Launch("calc.exe");
    }

    public bool? ToggleTouchpad()
    {
        SendKeyChord(VkF24, [VkLeftControl, VkLeftWindows]);
        Thread.Sleep(120);
        return TryGetTouchpadEnabled();
    }

    public bool ToggleTouchscreen()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT DeviceID, HardwareID, CompatibleID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPClass = 'HIDClass'");
        using var results = searcher.Get();
        var touchscreens = results.Cast<ManagementObject>()
            .Where(IsTouchscreenDevice)
            .ToList();

        if (touchscreens.Count == 0)
        {
            throw new InvalidOperationException(ResourceStringService.GetString(
                "Worker.TouchscreenNotFound",
                "No HID touchscreen was found."));
        }

        try
        {
            var shouldEnable = touchscreens.All(IsDisabledDevice);

            foreach (var touchscreen in touchscreens.Where(device => IsDisabledDevice(device) == shouldEnable))
            {
                var deviceId = Convert.ToString(touchscreen["DeviceID"]);
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    throw new InvalidOperationException(ResourceStringService.GetString(
                        "Worker.TouchscreenToggleFailed",
                        "Windows could not change the touchscreen state."));
                }

                SetPnpDeviceEnabled(deviceId, shouldEnable);
            }

            return shouldEnable;
        }
        finally
        {
            foreach (var touchscreen in touchscreens)
            {
                touchscreen.Dispose();
            }
        }
    }

    public void SendConfiguredKeyChord(KeyChordConfiguration? keyChord)
    {
        var normalizedChord = StandardKeyCatalog.NormalizeChord(keyChord);
        if (normalizedChord is null ||
            !StandardKeyCatalog.TryGetVirtualKey(normalizedChord.PrimaryKey, out var primaryKey))
        {
            return;
        }

        var modifiers = new List<ushort>();
        foreach (var modifierKey in normalizedChord.Modifiers)
        {
            if (StandardKeyCatalog.TryGetModifierVirtualKey(modifierKey, out var modifierVirtualKey))
            {
                modifiers.Add(modifierVirtualKey);
            }
        }

        SendKeyChord(primaryKey, modifiers);
    }

    public void VolumeUp()
    {
        SendRepeatedVirtualKey(VkVolumeUp, 5);
    }

    public void VolumeDown()
    {
        SendRepeatedVirtualKey(VkVolumeDown, 5);
    }

    public void VolumeMute()
    {
        SendVirtualKey(VkVolumeMute);
    }

    public void EdgeSlideVolumeUp()
    {
        SendVirtualKey(VkVolumeUp);
    }

    public void EdgeSlideVolumeDown()
    {
        SendVirtualKey(VkVolumeDown);
    }

    public void MediaPrevious()
    {
        SendVirtualKey(VkMediaPrevious);
    }

    public void MediaNext()
    {
        SendVirtualKey(VkMediaNext);
    }

    public void MediaPlayPause()
    {
        SendVirtualKey(VkMediaPlayPause);
    }

    public void LockWindows()
    {
        LockWorkStation();
    }

    public void Screenshot()
    {
        Launch("ms-screenclip:");
    }

    public void BrightnessUp()
    {
        StepBrightness(+1);
    }

    public void BrightnessDown()
    {
        StepBrightness(-1);
    }

    public void BrightnessEdgeSlideUp()
    {
        StepBrightnessWmi(+2);
    }

    public void BrightnessEdgeSlideDown()
    {
        StepBrightnessWmi(-2);
    }

    public void ReleaseBrightnessAdjustment()
    {
        TryReleaseBrightnessDevice();
    }

    // The per-medium COM classes registered under Control\RadioManagement.
    internal static readonly Guid[] RadioManagers =
    [
        new("833A69FB-5E17-4893-85A5-1EF469217372"), // WLAN
        new("AFD198AC-5F30-4E89-A789-5DDF60A69366"), // Bluetooth
        new("1910E202-236A-43E6-9469-FE0B3149F3D9")  // WWAN
    ];

    public Task ToggleAirplaneModeAsync() => Task.Run(() =>
    {
        var radios = new List<IRadioInstance>();
        try
        {
            foreach (var manager in RadioManagers)
            {
                try
                {
                    CollectRadios(manager, radios);
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
                {
                    // Some Windows editions do not install all three radio managers.
                }
            }

            var states = radios.Select(radio => radio.GetRadioState(out var state) == 0 ? state : RadioState.Invalid).ToArray();
            var target = states.Contains(RadioState.On) ? RadioState.SoftwareOff : RadioState.On;
            for (var i = 0; i < radios.Count; i++)
            {
                if (states[i] is RadioState.On or RadioState.SoftwareOff && states[i] != target)
                {
                    _ = radios[i].SetRadioState(target, timeoutSeconds: 5);
                }
            }
        }
        finally
        {
            foreach (var radio in radios)
            {
                Marshal.ReleaseComObject(radio);
            }
        }
    });

    internal static void CollectRadios(Guid classId, List<IRadioInstance> radios)
    {
        var manager = Activator.CreateInstance(Type.GetTypeFromCLSID(classId, true)!)!;
        IRadioInstanceCollection? collection = null;
        try
        {
            collection = ((IMediaRadioManager)manager).GetRadioInstances();
            var count = collection.GetCount();
            for (uint i = 0; i < count; i++)
            {
                radios.Add(collection.GetAt(i));
            }
        }
        finally
        {
            if (collection is not null)
            {
                Marshal.ReleaseComObject(collection);
            }

            Marshal.ReleaseComObject(manager);
        }
    }

    // RadioMgr.idl, DEVICE_RADIO_STATE. Other values are not software-toggleable.
    internal enum RadioState
    {
        On = 0,
        SoftwareOff = 1,
        Invalid = 5
    }

    [ComImport, Guid("6CFDCAB5-FC47-42A5-9241-074B58830E73"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMediaRadioManager
    {
        IRadioInstanceCollection GetRadioInstances();
    }

    [ComImport, Guid("E5791FAE-5665-4E0C-95BE-5FDE31644185"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IRadioInstanceCollection
    {
        uint GetCount();
        IRadioInstance GetAt(uint index);
    }

    [ComImport, Guid("70AA1C9E-F2B4-4C61-86D3-6B9FB75FD1A2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IRadioInstance
    {
        void _VtblGap1_3(); // Manager signature, instance signature, friendly name.
        [PreserveSig] int GetRadioState(out RadioState state);
        [PreserveSig] int SetRadioState(RadioState state, uint timeoutSeconds);
    }

    public void LaunchConfiguredTarget(string target, string? arguments)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        var request = BuildConfiguredLaunchRequest(target, arguments);
        LaunchUnelevated(request);
    }

    internal static UnelevatedLaunchRequest BuildConfiguredLaunchRequest(string target, string? arguments)
    {
        var normalizedTarget = target.Trim();
        if (normalizedTarget.StartsWith("shell:AppsFolder", StringComparison.OrdinalIgnoreCase))
        {
            if (!UnelevatedProcessLauncher.IsAppsFolderTarget(normalizedTarget) || !string.IsNullOrWhiteSpace(arguments))
            {
                throw new ArgumentException("Expected a single AppsFolder application ID without arguments.", nameof(target));
            }

            return new UnelevatedLaunchRequest(Target: normalizedTarget);
        }

        return new UnelevatedLaunchRequest(
            Target: normalizedTarget,
            Arguments: string.IsNullOrEmpty(arguments) ? null : arguments,
            WorkingDirectory: ResolveWorkingDirectory(normalizedTarget),
            Verb: "open",
            ShowCommand: 1);
    }

    private void Launch(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        var normalizedTarget = target.Trim();
        LaunchUnelevated(new UnelevatedLaunchRequest(
            Target: normalizedTarget,
            Arguments: null,
            WorkingDirectory: ResolveWorkingDirectory(normalizedTarget),
            Verb: "open",
            ShowCommand: 1));
    }

    private void LaunchUnelevated(UnelevatedLaunchRequest request)
    {
        var (success, errorMessage) = _unelevatedLauncher(request);
        if (!success)
        {
            // Never fall back to elevated Process.Start for standard user applications or targets.
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(errorMessage)
                    ? $"Failed to launch '{request.Target}' as a standard user."
                    : errorMessage);
        }
    }

    internal static string? ResolveWorkingDirectory(string target)
    {
        try
        {
            if (!Path.IsPathFullyQualified(target))
            {
                return null;
            }

            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                return directory;
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool? TryGetTouchpadEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status");
            var value = key?.GetValue("Enabled");
            return value switch
            {
                int intValue => intValue != 0,
                uint uintValue => uintValue != 0,
                long longValue => longValue != 0,
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool IsTouchscreenDevice(ManagementObject device)
    {
        return ContainsTouchscreenUsage(device["HardwareID"] as string[]) ||
               ContainsTouchscreenUsage(device["CompatibleID"] as string[]);
    }

    private static bool ContainsTouchscreenUsage(IEnumerable<string>? ids)
    {
        return ids?.Any(id => id.Contains(TouchscreenHidUsage, StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static bool IsDisabledDevice(ManagementObject device)
    {
        return Convert.ToUInt32(device["ConfigManagerErrorCode"] ?? 0u) == DeviceDisabledErrorCode;
    }

    private static void SetPnpDeviceEnabled(string deviceId, bool enabled)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "pnputil.exe"),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(enabled ? "/enable-device" : "/disable-device");
        startInfo.ArgumentList.Add(deviceId);

        using var process = Process.Start(startInfo);
        if (process is null || !process.WaitForExit(PnpDeviceOperationTimeoutMs) || process.ExitCode != 0)
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }

            throw new InvalidOperationException(ResourceStringService.GetString(
                "Worker.TouchscreenToggleFailed",
                "Windows could not change the touchscreen state."));
        }
    }

    private static void StepBrightness(int delta)
    {
        if (delta == 0)
        {
            return;
        }

        StepBrightnessWmi(delta > 0 ? +5 : -5);
    }

    private static void StepBrightnessWmi(int delta)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightness");
            var current = searcher.Get().Cast<ManagementObject>().FirstOrDefault();
            if (current is null)
            {
                return;
            }

            var brightness = Convert.ToInt32((byte)current["CurrentBrightness"]);
            var target = Math.Clamp(brightness + delta, 0, 100);

            using var methods = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (var method in methods.Get().Cast<ManagementObject>())
            {
                method.InvokeMethod("WmiSetBrightness", new object[] { 0u, (byte)target });
            }
        }
        catch
        {
        }
    }

    private static bool TryStepBrightnessDevice(bool up)
    {
        try
        {
            lock (BrightnessDeviceSync)
            {
                using var handle = OpenBrightnessDevice();
                var pressPacket = up ? BrightnessUpPacket : BrightnessDownPacket;
                if (!WriteBrightnessPacket(handle, pressPacket))
                {
                    return false;
                }

                Thread.Sleep(BrightnessPressHoldMs);
                return WriteBrightnessPacket(handle, BrightnessReleasePacket) &&
                       WriteBrightnessPacket(handle, BrightnessReleasePacket);
            }
        }
        catch
        {
            try
            {
                TryReleaseBrightnessDevice();
            }
            catch
            {
            }

            return false;
        }
    }

    private static bool TryReleaseBrightnessDevice()
    {
        try
        {
            lock (BrightnessDeviceSync)
            {
                using var handle = OpenBrightnessDevice();
                return WriteBrightnessPacket(handle, BrightnessReleasePacket) &&
                       WriteBrightnessPacket(handle, BrightnessReleasePacket) &&
                       WriteBrightnessPacket(handle, BrightnessReleasePacket);
            }
        }
        catch
        {
            return false;
        }
    }

    private static SafeFileHandle OpenBrightnessDevice()
    {
        var handle = CreateFile(
            BrightnessDevicePath,
            GenericWrite,
            FileShareRead | FileShareWrite,
            nint.Zero,
            OpenExisting,
            0,
            nint.Zero);

        if (handle.IsInvalid)
        {
            throw new InvalidOperationException("Failed to open brightness control device.");
        }

        return handle;
    }

    private static bool WriteBrightnessPacket(SafeFileHandle handle, byte[] packet)
    {
        return WriteFile(handle, packet, packet.Length, out var written, nint.Zero) && written == packet.Length;
    }

    private static void SendVirtualKey(ushort key)
    {
        SendKeyChord(key, []);
    }

    private static void SendRepeatedVirtualKey(ushort key, int repeatCount)
    {
        for (var index = 0; index < Math.Max(1, repeatCount); index++)
        {
            SendVirtualKey(key);
        }
    }

    private static void SendKeyChord(ushort primaryKey, IReadOnlyList<ushort> modifiers)
    {
        foreach (var modifier in modifiers)
        {
            keybd_event((byte)modifier, 0, 0, 0);
        }

        keybd_event((byte)primaryKey, 0, 0, 0);
        keybd_event((byte)primaryKey, 0, KeyEventF.KeyUp, 0);

        for (var index = modifiers.Count - 1; index >= 0; index--)
        {
            keybd_event((byte)modifiers[index], 0, KeyEventF.KeyUp, 0);
        }
    }

    private const ushort VkLeftControl = 0xA2;
    private const ushort VkLeftWindows = 0x5B;
    private const ushort VkLetterI = 0x49;
    private const ushort VkF24 = 0x87;
    private const ushort VkVolumeMute = 0xAD;
    private const ushort VkVolumeDown = 0xAE;
    private const ushort VkVolumeUp = 0xAF;
    private const ushort VkMediaNext = 0xB0;
    private const ushort VkMediaPrevious = 0xB1;
    private const ushort VkMediaPlayPause = 0xB3;
    private const string TouchscreenHidUsage = "UP:000D_U:0004";
    private const uint DeviceDisabledErrorCode = 22;
    private const int PnpDeviceOperationTimeoutMs = 10000;
    private const string BrightnessDevicePath = @"\\?\ROOT#SYSTEM#0001#{8888f630-72b2-11d2-b852-00c04fad5171}";
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint OpenExisting = 3;
    private const int BrightnessPressHoldMs = 12;
    private static readonly byte[] BrightnessUpPacket = [0x01, 0x70, 0x00];
    private static readonly byte[] BrightnessDownPacket = [0x01, 0x6F, 0x00];
    private static readonly byte[] BrightnessReleasePacket = [0x00, 0x00, 0x00];

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, KeyEventF dwFlags, nuint dwExtraInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, nint securityAttributes, uint creationDisposition, int flagsAndAttributes, nint templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeFileHandle file, byte[] buffer, int numberOfBytesToWrite, out int numberOfBytesWritten, nint overlapped);

    [Flags]
    private enum KeyEventF : uint
    {
        KeyUp = 0x0002
    }
}
