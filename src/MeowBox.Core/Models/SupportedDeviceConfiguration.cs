namespace MeowBox.Core.Models;

public static class SupportedDeviceConfiguration
{
    public const string DeviceDisplayName = "Xiaomi Book Pro 14 2026";

    public static AppConfiguration CreateDefault()
    {
        return new AppConfiguration
        {
            Keys = CreateCustomizableKeys(),
            Mappings = CreateCustomizableMappings()
        };
    }

    public static List<KeyDefinitionConfiguration> CreateCustomizableKeys()
    {
        return
        [
            CreateKey(DefaultKeyIds.ManagerPress, "PC Manager Press", "01-25-01-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00"),
            CreateKey(DefaultKeyIds.XiaoAiPress, "XiaoAi Press", "01-23-01-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00"),
            CreateKey(DefaultKeyIds.SettingsPress, "Settings Press", "01-1B-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00"),
            CreateKey(DefaultKeyIds.Projection, "Projection UI", "01-01-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00"),
            CreateKey(DefaultKeyIds.PerformanceModePress, "Performance mode key", "01-28-01", requireWmiActive: false)
        ];
    }

    public static List<KeyActionMappingConfiguration> CreateCustomizableMappings()
    {
        return
        [
            CreateMapping("mapping-manager-press", DefaultKeyIds.ManagerPress, HotkeyActionType.CyclePerformanceMode),
            CreateMapping("mapping-xiaoai-press", DefaultKeyIds.XiaoAiPress, HotkeyActionType.OpenApplication),
            CreateMapping("mapping-settings", DefaultKeyIds.SettingsPress, HotkeyActionType.OpenSettings),
            CreateMapping("mapping-projection", DefaultKeyIds.Projection, HotkeyActionType.OpenProjection),
            CreateMapping("mapping-performance-mode-press", DefaultKeyIds.PerformanceModePress, HotkeyActionType.None)
        ];
    }

    public static List<KeyDefinitionConfiguration> CreateBuiltInRuntimeKeys()
    {
        return
        [
            CreateKey(DefaultKeyIds.FnLockToggle, "Fn Lock Toggle", "01-07", requireWmiActive: false),
            CreateKey(DefaultKeyIds.CapsLockToggle, "Caps Lock Toggle", "01-09", requireWmiActive: false),
            CreateKey(DefaultKeyIds.MicrophoneMuteOn, "Microphone Mute On", "01-21-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00"),
            CreateKey(DefaultKeyIds.MicrophoneMuteOff, "Microphone Mute Off", "01-21-01-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00-00"),
            CreateKey(DefaultKeyIds.BacklightCycle, "Keyboard Backlight", "01-05", requireWmiActive: false)
        ];
    }

    public static List<KeyActionMappingConfiguration> CreateBuiltInRuntimeMappings()
    {
        return
        [
            CreateMapping("mapping-fn-lock-toggle", DefaultKeyIds.FnLockToggle, HotkeyActionType.ShowFnLockOsd),
            CreateMapping("mapping-caps-lock-toggle", DefaultKeyIds.CapsLockToggle, HotkeyActionType.ShowCapsLockOsd),
            CreateMapping("mapping-mic-on", DefaultKeyIds.MicrophoneMuteOn, HotkeyActionType.MicrophoneMuteOn),
            CreateMapping("mapping-mic-off", DefaultKeyIds.MicrophoneMuteOff, HotkeyActionType.MicrophoneMuteOff),
            CreateMapping("mapping-backlight-cycle", DefaultKeyIds.BacklightCycle, HotkeyActionType.ShowKeyboardBacklightOsd)
        ];
    }

    private static KeyDefinitionConfiguration CreateKey(string id, string name, string reportHex, bool requireWmiActive = true)
    {
        return new KeyDefinitionConfiguration
        {
            Id = id,
            Name = name,
            Trigger = new EventMatcherConfiguration
            {
                Source = InputSourceKind.Wmi,
                WmiClassName = "HID_EVENT20",
                WmiActive = requireWmiActive ? true : null,
                ReportHex = reportHex
            }
        };
    }

    private static KeyActionMappingConfiguration CreateMapping(
        string id,
        string keyId,
        string actionType)
    {
        return new KeyActionMappingConfiguration
        {
            Id = id,
            KeyId = keyId,
            Action = new ActionDefinitionConfiguration
            {
                Type = actionType
            }
        };
    }
}
