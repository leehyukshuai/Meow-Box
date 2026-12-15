using MeowBox.Core.Services;

namespace MeowBox.Core.Models;

public sealed class BatteryControlState
{
    public bool Supported { get; set; }

    public string InstanceName { get; set; } = string.Empty;

    public string PerformanceModeKey { get; set; } = BatteryControlCatalog.DefaultPerformanceModeKey;

    public string SelectedPerformanceModeKey { get; set; } = BatteryControlCatalog.DefaultSelectedPerformanceModeKey;

    public bool IsBatterySaverEnabled { get; set; }

    public int EnergySaverThresholdPercent { get; set; }

    public bool IsAcPowered { get; set; }

    public int BatteryLevelPercent { get; set; } = -1;

    public int BatteryHealthPercent { get; set; } = -1;

    public int ChargeLimitPercent { get; set; } = BatteryControlCatalog.DefaultChargeLimitPercent;
}

public static class BatteryControlCatalog
{
    public const string Battery = "battery";
    public const string Silent = "silent";
    public const string Smart = "smart";
    public const string Turbo = "turbo";
    public const string Beast = "beast";
    public const string Extreme = "extreme";
    public const int AutoSwitchNeverThreshold = 0;
    public const int AutoSwitchAlwaysThreshold = -1;

    public const string DefaultPerformanceModeKey = Smart;
    public const string DefaultSelectedPerformanceModeKey = Smart;
    public const int DefaultChargeLimitPercent = 100;

    public static IReadOnlyList<string> PerformanceModeOrder { get; } =
    [
        Battery,
        Silent,
        Smart,
        Turbo,
        Beast
    ];

    public static IReadOnlyList<string> PerformanceModeCycleOptionOrder { get; } = [Battery, Silent, Smart, Extreme];
    private static readonly string[] AcModes = [Silent, Smart, Extreme];
    private static readonly string[] DcModes = [Battery, Silent, Smart];

    public static IReadOnlyList<string> GetAvailablePerformanceModes(bool isAcPowered) =>
        isAcPowered ? AcModes : DcModes;

    public static string GetPreferredPerformanceMode(AppPreferences preferences, bool isAcPowered)
    {
        var saved = isAcPowered ? preferences.PreferredPerformanceModeKey : preferences.PreferredDcPerformanceModeKey;
        var modes = GetAvailablePerformanceModes(isAcPowered);
        if (saved is not null && saved != Battery && modes.Contains(saved))
        {
            return saved;
        }

        return preferences.PerformanceModeCycleKeys.FirstOrDefault(key => key != Battery && modes.Contains(key))
            ?? (isAcPowered ? Smart : Silent);
    }

    public static IReadOnlyList<int> ChargeLimitOrder { get; } =
    [
        40,
        50,
        60,
        70,
        80,
        90,
        100
    ];

    public static IReadOnlyList<int> BatteryModeOnDcThresholdOrder { get; } =
        [AutoSwitchNeverThreshold, 20, 30, 40, 50, 60, AutoSwitchAlwaysThreshold];

    public static string GetPerformanceModeLabel(string modeKey)
    {
        return modeKey.ToLowerInvariant() switch
        {
            Battery => ResourceStringService.GetString("Osd.Title.PerformanceBatterySaver", "Power Saver"),
            Silent => ResourceStringService.GetString("Osd.Title.PerformanceSilent", "Silent"),
            Smart => ResourceStringService.GetString("Osd.Title.PerformanceSmart", "Smart"),
            Turbo or Beast or Extreme => ResourceStringService.GetString("Osd.Title.PerformanceExtreme", "Extreme"),
            _ => ResourceStringService.GetString("Osd.Title.PerformanceUnknown", "Unknown")
        };
    }

    public static string GetSelectedPerformanceModeLabel(string modeKey)
    {
        return NormalizeSelectedPerformanceModeKey(modeKey) switch
        {
            Battery => ResourceStringService.GetString("Battery.Performance.Battery", "Power Saver"),
            Silent => ResourceStringService.GetString("Battery.Performance.Silent", "Silent"),
            Smart => ResourceStringService.GetString("Battery.Performance.Smart", "Smart"),
            Extreme => ResourceStringService.GetString("Battery.Performance.Extreme", "Extreme"),
            _ => ResourceStringService.GetString("Battery.Performance.Smart", "Smart")
        };
    }

    public static string GetPerformanceModeCycleLabel(string modeKey)
    {
        return GetSelectedPerformanceModeLabel(modeKey);
    }

    public static string? GetNextCyclePerformanceModeKey(string currentMode, bool isAcPowered, IEnumerable<string> cycleModeKeys)
    {
        var available = GetAvailablePerformanceModes(isAcPowered);
        var order = cycleModeKeys.Where(available.Contains).ToList();
        return order.Count == 0 ? null : order[(order.IndexOf(currentMode) + 1) % order.Count];
    }

    public static string? GetPerformanceModeOsdAssetKey(string? modeKey)
    {
        return modeKey?.ToLowerInvariant() switch
        {
            Battery => BuiltInOsdAsset.PerformanceBattery,
            Silent => BuiltInOsdAsset.PerformanceSilent,
            Smart => BuiltInOsdAsset.PerformanceSmart,
            Turbo => BuiltInOsdAsset.PerformanceTurbo,
            Beast or Extreme => BuiltInOsdAsset.PerformanceBeast,
            _ => null
        };
    }

    public static string GetEnergySaverThresholdLabel(int percent) => percent switch
    {
        AutoSwitchNeverThreshold => ResourceStringService.GetString("SwitchToBatteryModeOnDcNeverItem.Content", "Never"),
        AutoSwitchAlwaysThreshold => ResourceStringService.GetString("SwitchToBatteryModeOnDcAlwaysItem.Content", "Always"),
        _ => $"{percent}%"
    };

    public static string GetChargeLimitLabel(int percent)
    {
        return percent >= 100
            ? ResourceStringService.GetString("Battery.ChargeLimit.Off", "100% (off)")
            : percent.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
    }

    public static ushort GetPerformanceRawCode(string modeKey)
    {
        return modeKey.ToLowerInvariant() switch
        {
            Battery => 0x000A,
            Silent => 0x0002,
            Smart => 0x0009,
            Turbo => 0x0003,
            Beast => 0x0004,
            _ => throw new ArgumentOutOfRangeException(nameof(modeKey), modeKey, "Unknown performance mode.")
        };
    }

    public static string GetPerformanceModeKey(ushort rawCode)
    {
        return rawCode switch
        {
            0x000A => Battery,
            0x0002 => Silent,
            0x0009 => Smart,
            0x0003 => Turbo,
            0x0004 => Beast,
            _ => throw new InvalidOperationException("Unknown performance mode code: 0x" + rawCode.ToString("X4", System.Globalization.CultureInfo.InvariantCulture))
        };
    }

    public static string ResolveRawPerformanceModeKey(string? selectedModeKey, bool isAcPowered)
    {
        if (selectedModeKey is null || !GetAvailablePerformanceModes(isAcPowered).Contains(selectedModeKey))
        {
            throw new ArgumentOutOfRangeException(nameof(selectedModeKey));
        }

        return selectedModeKey == Extreme ? Beast : selectedModeKey;
    }

    public static string ResolveSelectedPerformanceModeKey(string? rawModeKey, string? fallbackSelectedModeKey = null)
    {
        return string.IsNullOrWhiteSpace(rawModeKey)
            ? NormalizeSelectedPerformanceModeKey(fallbackSelectedModeKey)
            : NormalizePerformanceModeKey(rawModeKey) switch
            {
                Turbo or Beast => Extreme,
                var normalizedModeKey => normalizedModeKey
            };
    }

    public static uint GetChargeLimitRawCode(int percent)
    {
        return percent switch
        {
            100 => 0,
            80 => 1,
            90 => 4,
            70 => 5,
            60 => 6,
            50 => 7,
            40 => 8,
            _ => throw new ArgumentOutOfRangeException(nameof(percent), percent, "Unsupported charge limit percent.")
        };
    }

    public static int GetChargeLimitPercent(uint rawCode)
    {
        return rawCode switch
        {
            0 => 100,
            1 => 80,
            4 => 90,
            5 => 70,
            6 => 60,
            7 => 50,
            8 => 40,
            _ => throw new InvalidOperationException("Unknown charge limit code: " + rawCode.ToString(System.Globalization.CultureInfo.InvariantCulture))
        };
    }

    public static int NormalizeChargeLimitPercent(int percent)
    {
        return ChargeLimitOrder.Contains(percent)
            ? percent
            : DefaultChargeLimitPercent;
    }

    public static int NormalizeBatteryModeOnDcThresholdPercent(int percent)
    {
        return BatteryModeOnDcThresholdOrder.Contains(percent)
            ? percent
            : AutoSwitchNeverThreshold;
    }

    public static string NormalizePerformanceModeKey(string? modeKey)
    {
        if (string.IsNullOrWhiteSpace(modeKey))
        {
            return DefaultPerformanceModeKey;
        }

        return PerformanceModeOrder.FirstOrDefault(item => string.Equals(item, modeKey, StringComparison.OrdinalIgnoreCase))
            ?? DefaultPerformanceModeKey;
    }

    public static string NormalizeSelectedPerformanceModeKey(string? modeKey)
    {
        if (string.IsNullOrWhiteSpace(modeKey))
        {
            return DefaultSelectedPerformanceModeKey;
        }

        if (string.Equals(modeKey, Extreme, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modeKey, Turbo, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modeKey, Beast, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(modeKey, "turbo-beast-auto", StringComparison.OrdinalIgnoreCase))
        {
            return Extreme;
        }

        return modeKey.ToLowerInvariant() switch
        {
            Battery => Battery,
            Silent => Silent,
            Smart => Smart,
            _ => DefaultSelectedPerformanceModeKey
        };
    }

    public static string NormalizePerformanceModeCycleKey(string? modeKey)
    {
        return NormalizeSelectedPerformanceModeKey(modeKey);
    }

    public static List<string> NormalizePerformanceModeCycleKeys(IEnumerable<string>? modeKeys)
    {
        var orderedKeys = new List<string>();
        foreach (var modeKey in modeKeys ?? [])
        {
            if (!PerformanceModeCycleOptionOrder.Contains(modeKey, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var normalizedModeKey = NormalizePerformanceModeCycleKey(modeKey);
            if (orderedKeys.Contains(normalizedModeKey, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            orderedKeys.Add(normalizedModeKey);
        }

        if (orderedKeys.Count == 0)
        {
            orderedKeys.AddRange(PerformanceModeCycleOptionOrder);
        }

        return orderedKeys;
    }
}
