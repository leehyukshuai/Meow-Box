using System.Runtime.InteropServices;
using System.Management;

namespace MeowBox.Core.Services;

public sealed class WindowsPowerModeService
{
    public const string HighPerformanceSchemeAlias = "SCHEME_MIN";
    public const string BalancedSchemeAlias = "SCHEME_BALANCED";
    public const string PowerSaverSchemeAlias = "SCHEME_MAX";

    private static readonly Guid HighPerformanceSchemeGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid BalancedSchemeGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid PowerSaverSchemeGuid = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private static readonly Guid EnergySaverSubgroupGuid = new("de830923-a562-41af-a086-e3a2c6bad2da");
    private static readonly Guid EnergySaverBatteryThresholdSettingGuid = new("e69653ca-cf7f-4f05-aa73-cb833fa90ad4");
    private static readonly Guid AcDcPowerSourceGuid = new("5d3e9a59-e9d5-4b00-a6bd-ff34ff516548");
    private static readonly Guid BatteryPercentageRemainingGuid = new("a7ad8041-b45a-4cae-87a3-eecbb468a9e1");
    private static readonly Guid EnergySaverStatusGuid = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)
        ? new("550e8400-e29b-41d4-a716-446655440000")
        : new("e00958c0-c213-4ace-ac77-fecced2eeea5");

    private int _energySaverStatus = -1;

    internal bool? EnergySaverEnabled => Volatile.Read(ref _energySaverStatus) switch
    {
        0 => false,
        1 or 2 => true,
        _ => null
    };

    public bool TryGetPowerStatus(out bool isAcPowered, out int batteryLevelPercent)
    {
        isAcPowered = false;
        batteryLevelPercent = -1;
        try
        {
            if (!TryGetSystemPowerStatus(out var status))
            {
                return false;
            }

            isAcPowered = status.ACLineStatus == 1;
            batteryLevelPercent = status.BatteryLifePercent == byte.MaxValue
                ? -1
                : Math.Clamp((int)status.BatteryLifePercent, 0, 100);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public IDisposable SubscribePowerStatusChanges(Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        return new PowerSettingSubscription(setting =>
        {
            // POWERBROADCAST_SETTING contains a GUID, the byte count, then the DWORD status.
            if (setting != IntPtr.Zero && Marshal.PtrToStructure<Guid>(setting) == EnergySaverStatusGuid &&
                Marshal.ReadInt32(setting, 16) == sizeof(uint))
            {
                Volatile.Write(ref _energySaverStatus, Marshal.ReadInt32(setting, 20));
            }

            onChanged();
        });
    }

    public bool IsAcPowered()
    {
        try
        {
            return TryGetSystemPowerStatus(out var status) && status.ACLineStatus == 1;
        }
        catch
        {
            return false;
        }
    }

    public int GetBatteryLevelPercent()
    {
        try
        {
            if (!TryGetSystemPowerStatus(out var status) || status.BatteryLifePercent == byte.MaxValue)
            {
                return -1;
            }

            return Math.Clamp((int)status.BatteryLifePercent, 0, 100);
        }
        catch
        {
            return -1;
        }
    }

    public int GetBatteryHealthPercent()
    {
        try
        {
            var designedCapacities = ReadBatteryCapacities("BatteryStaticData", "DesignedCapacity");
            var fullChargeCapacities = ReadBatteryCapacities("BatteryFullChargedCapacity", "FullChargedCapacity");
            ulong totalDesignedCapacity = 0;
            ulong totalFullChargeCapacity = 0;

            foreach (var (instanceName, designedCapacity) in designedCapacities)
            {
                if (designedCapacity is 0 or uint.MaxValue ||
                    !fullChargeCapacities.TryGetValue(instanceName, out var fullChargeCapacity) ||
                    fullChargeCapacity is 0 or uint.MaxValue)
                {
                    continue;
                }

                totalDesignedCapacity += designedCapacity;
                totalFullChargeCapacity += fullChargeCapacity;
            }

            if (totalDesignedCapacity == 0)
            {
                return -1;
            }

            var healthPercent = (int)Math.Round(
                totalFullChargeCapacity * 100d / totalDesignedCapacity,
                MidpointRounding.AwayFromZero);
            return healthPercent;
        }
        catch
        {
            return -1;
        }
    }

    public void SetActiveScheme(string schemeAlias)
    {
        if (string.IsNullOrWhiteSpace(schemeAlias))
        {
            throw new ArgumentException("A power scheme alias is required.", nameof(schemeAlias));
        }

        var schemeGuid = ResolveSchemeGuid(schemeAlias);
        var result = PowerSetActiveScheme(IntPtr.Zero, ref schemeGuid);
        if (result == 0)
        {
            return;
        }

        throw new InvalidOperationException("Failed to set the active Windows power scheme. Win32 error: " + result.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
    }

    public void SetEnergySaverBatteryThresholdPercent(int percent)
    {
        var normalizedPercent = NormalizeEnergySaverBatteryThresholdPercent(percent);
        var activeSchemeGuid = GetActiveSchemeGuid();
        WriteEnergySaverBatteryThresholdPercent(activeSchemeGuid, normalizedPercent);
        ApplyCurrentSchemeSettings(activeSchemeGuid);
    }

    public void SetEnergySaverEnabled(bool enabled)
    {
        // SystemStatusFlag misses standard Energy Saver on Windows 11 24H2 and later.
        bool Matches() => EnergySaverEnabled == enabled;
        if (Matches())
        {
            return;
        }

        // Windows Settings uses WNF_PO_ENERGY_SAVER_OVERRIDE for the live toggle.
        // Publishing is asynchronous. Verify the result independently of the saved DC threshold.
        const ulong energySaverOverride = 0x41C6013DA3BC3075;
        uint value = enabled ? 1u : 0u;
        var result = RtlPublishWnfStateData(energySaverOverride, IntPtr.Zero, ref value, sizeof(uint), IntPtr.Zero);
        if (result < 0 || !SpinWait.SpinUntil(Matches, 750))
        {
            throw new InvalidOperationException(ResourceStringService.GetString(
                "Battery.Error.EnergySaver", "Windows could not switch Energy Saver."));
        }
    }

    private static Guid ResolveSchemeGuid(string schemeAlias)
    {
        return schemeAlias.ToUpperInvariant() switch
        {
            HighPerformanceSchemeAlias => HighPerformanceSchemeGuid,
            BalancedSchemeAlias => BalancedSchemeGuid,
            PowerSaverSchemeAlias => PowerSaverSchemeGuid,
            _ => throw new ArgumentOutOfRangeException(nameof(schemeAlias), schemeAlias, "Unknown Windows power scheme alias.")
        };
    }

    private static Dictionary<string, uint> ReadBatteryCapacities(string className, string propertyName)
    {
        using var searcher = new ManagementObjectSearcher(
            @"\\.\root\wmi",
            $"SELECT InstanceName, {propertyName} FROM {className}");
        using var collection = searcher.Get();
        var capacities = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

        foreach (ManagementObject battery in collection)
        {
            var instanceName = battery["InstanceName"]?.ToString();
            if (!string.IsNullOrWhiteSpace(instanceName) && battery[propertyName] is not null)
            {
                capacities[instanceName] = Convert.ToUInt32(battery[propertyName]);
            }
        }

        return capacities;
    }

    private static int NormalizeEnergySaverBatteryThresholdPercent(int percent)
    {
        if (percent <= 0)
        {
            return percent == -1 ? 100 : 0;
        }

        return Math.Clamp(percent, 0, 100);
    }

    private static void WriteEnergySaverBatteryThresholdPercent(Guid schemeGuid, int percent)
    {
        var subgroupGuid = EnergySaverSubgroupGuid;
        var powerSettingGuid = EnergySaverBatteryThresholdSettingGuid;
        var result = PowerWriteDCValueIndex(
            IntPtr.Zero,
            ref schemeGuid,
            ref subgroupGuid,
            ref powerSettingGuid,
            (uint)percent);
        ThrowIfPowerApiFailed(result, "write the Windows Energy Saver battery threshold");
    }

    private static Guid GetActiveSchemeGuid()
    {
        var result = PowerGetActiveScheme(IntPtr.Zero, out var activeSchemeGuidPointer);
        ThrowIfPowerApiFailed(result, "read the active Windows power scheme");

        if (activeSchemeGuidPointer == IntPtr.Zero)
        {
            throw new InvalidOperationException("Could not read the active Windows power scheme.");
        }

        try
        {
            return Marshal.PtrToStructure<Guid>(activeSchemeGuidPointer);
        }
        finally
        {
            _ = LocalFree(activeSchemeGuidPointer);
        }
    }

    private static void ApplyCurrentSchemeSettings(Guid activeSchemeGuid)
    {
        var result = PowerSetActiveScheme(IntPtr.Zero, ref activeSchemeGuid);
        ThrowIfPowerApiFailed(result, "apply the active Windows power scheme settings");
    }

    private static void ThrowIfPowerApiFailed(uint result, string action)
    {
        if (result == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            "Could not " + action + ". Win32 error: " +
            result.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
    }

    private static bool TryGetSystemPowerStatus(out SystemPowerStatus status)
    {
        return GetSystemPowerStatus(out status);
    }

    private sealed class PowerSettingSubscription : IDisposable
    {
        private const uint DeviceNotifyCallback = 2;
        private readonly Action<IntPtr> _onChanged;
        private readonly DeviceNotifyCallbackRoutine _callbackDelegate;
        private IntPtr _acDcHandle;
        private IntPtr _batteryPercentHandle;
        private IntPtr _energySaverHandle;
        private int _disposed;

        public PowerSettingSubscription(Action<IntPtr> onChanged)
        {
            _onChanged = onChanged;
            _callbackDelegate = OnPowerSettingCallback;

            var acDcGuid = AcDcPowerSourceGuid;
            var acDcParams = new DeviceNotifySubscribeParameters
            {
                Callback = _callbackDelegate,
                Context = IntPtr.Zero
            };
            _ = PowerSettingRegisterNotification(ref acDcGuid, DeviceNotifyCallback, ref acDcParams, out _acDcHandle);

            var percentGuid = BatteryPercentageRemainingGuid;
            var percentParams = new DeviceNotifySubscribeParameters
            {
                Callback = _callbackDelegate,
                Context = IntPtr.Zero
            };
            _ = PowerSettingRegisterNotification(ref percentGuid, DeviceNotifyCallback, ref percentParams, out _batteryPercentHandle);
            var saverGuid = EnergySaverStatusGuid;
            _ = PowerSettingRegisterNotification(ref saverGuid, DeviceNotifyCallback, ref percentParams, out _energySaverHandle);
        }

        private uint OnPowerSettingCallback(IntPtr context, uint type, IntPtr setting)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    _onChanged(setting);
                }
                catch
                {
                }
            }

            return 0;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (_acDcHandle != IntPtr.Zero)
            {
                _ = PowerSettingUnregisterNotification(_acDcHandle);
                _acDcHandle = IntPtr.Zero;
            }

            if (_batteryPercentHandle != IntPtr.Zero)
            {
                _ = PowerSettingUnregisterNotification(_batteryPercentHandle);
                _batteryPercentHandle = IntPtr.Zero;
            }

            if (_energySaverHandle != IntPtr.Zero)
            {
                _ = PowerSettingUnregisterNotification(_energySaverHandle);
                _energySaverHandle = IntPtr.Zero;
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public DeviceNotifyCallbackRoutine Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll", SetLastError = false)]
    private static extern uint PowerSettingRegisterNotification(
        ref Guid settingGuid,
        uint flags,
        ref DeviceNotifySubscribeParameters recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll", SetLastError = false)]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    [DllImport("ntdll.dll")]
    private static extern int RtlPublishWnfStateData(ulong stateName, IntPtr typeId, ref uint value, uint length, IntPtr scope);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subgroupGuid,
        ref Guid powerSettingGuid,
        uint dcValueIndex);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus systemPowerStatus);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }
}
