using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeowBox.Core.Models;

namespace MeowBox.Core.Services;

public sealed class AppConfigService
{
    private const int IoRetryCount = 8;
    private const int IoRetryDelayMs = 40;
    private const int MutexWaitTimeoutMs = 5000;
    private const string DefaultMutexName = @"Local\MeowBox.Config.Lock";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _mutexName;
    private readonly Action<string, string> _backupCorruptFileAction;

    public AppConfigService()
        : this(configDirectory: null, mutexName: null, backupCorruptFileAction: null)
    {
    }

    internal AppConfigService(
        string? configDirectory,
        string? mutexName = null,
        Action<string, string>? backupCorruptFileAction = null)
    {
        var defaultDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MeowBox");

        ConfigDirectory = string.IsNullOrWhiteSpace(configDirectory)
            ? defaultDirectory
            : Path.GetFullPath(configDirectory);

        _mutexName = !string.IsNullOrWhiteSpace(mutexName)
            ? mutexName
            : string.Equals(ConfigDirectory, Path.GetFullPath(defaultDirectory), StringComparison.OrdinalIgnoreCase)
                ? DefaultMutexName
                : BuildScopedMutexName(ConfigDirectory);

        _backupCorruptFileAction = backupCorruptFileAction ?? DefaultBackupCorruptFile;
    }

    public string ConfigDirectory { get; }

    public string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    public string? GetStoredLanguagePreference()
    {
        if (!File.Exists(ConfigPath))
        {
            return null;
        }

        try
        {
            var json = ExecuteWithRetries(() =>
            {
                using var stream = new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            });

            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("Preferences", out var preferencesElement))
            {
                return null;
            }

            if (!preferencesElement.TryGetProperty("Language", out var languageElement))
            {
                return null;
            }

            return languageElement.GetString();
        }
        catch
        {
            return null;
        }
    }

    public AppConfiguration Load()
    {
        return ExecuteWithMutex(() => LoadUnlocked(throwOnTransientIoError: false));
    }

    /// <summary>
    /// Attempts to load the configuration under the cross-process lock.
    /// On transient I/O errors, leaves the disk file untouched and returns false so callers can retain their last valid in-memory configuration.
    /// </summary>
    public bool TryLoad(out AppConfiguration? configuration, out Exception? error)
    {
        try
        {
            configuration = ExecuteWithMutex(() => LoadUnlocked(throwOnTransientIoError: true));
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            configuration = null;
            error = exception;
            return false;
        }
    }

    public void Save(AppConfiguration configuration)
    {
        ExecuteWithMutex(() =>
        {
            SaveUnlocked(configuration);
            return true;
        });
    }

    /// <summary>
    /// Reads the latest configuration from disk under the cross-process lock, applies a scoped mutation,
    /// and atomically writes the merged result back so concurrent processes never overwrite unrelated fields.
    /// </summary>
    public AppConfiguration Update(Action<AppConfiguration> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);

        return ExecuteWithMutex(() =>
        {
            var latest = LoadUnlocked(throwOnTransientIoError: true);
            mutate(latest);
            return SaveUnlocked(latest);
        });
    }

    public AppConfiguration RestoreDefaultFile()
    {
        return ExecuteWithMutex(() =>
        {
            Directory.CreateDirectory(ConfigDirectory);
            var created = CreateDefaultConfiguration();
            return SaveUnlocked(created);
        });
    }

    private AppConfiguration LoadUnlocked(bool throwOnTransientIoError)
    {
        Directory.CreateDirectory(ConfigDirectory);

        if (!File.Exists(ConfigPath))
        {
            var created = CreateDefaultConfiguration();
            return SaveUnlocked(created);
        }

        try
        {
            return NormalizeConfiguration(ReadConfiguration(ConfigPath), ConfigDirectory);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            BackupCorruptFileBeforeReset(ConfigPath);
            var fallback = CreateDefaultConfiguration();
            return SaveUnlocked(fallback);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (throwOnTransientIoError)
            {
                throw;
            }

            // Never overwrite disk file on transient read I/O failure.
            return CreateDefaultConfiguration();
        }
    }

    private AppConfiguration SaveUnlocked(AppConfiguration configuration)
    {
        Directory.CreateDirectory(ConfigDirectory);
        var normalized = NormalizeConfiguration(configuration, ConfigDirectory);
        var json = JsonSerializer.Serialize(normalized, JsonOptions);
        WriteConfiguration(ConfigPath, json + Environment.NewLine);
        return normalized;
    }

    private void BackupCorruptFileBeforeReset(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        var originalInfo = new FileInfo(path);
        var originalLength = originalInfo.Length;
        var backupPath = BuildUniqueCorruptBackupPath(ConfigDirectory, DateTime.Now);

        // If backup fails for any reason, let the exception propagate so the corrupt original is NEVER overwritten.
        _backupCorruptFileAction(path, backupPath);

        if (!File.Exists(backupPath))
        {
            throw new IOException($"Failed to verify corrupt configuration backup at '{backupPath}'.");
        }

        if (originalLength > 0 && new FileInfo(backupPath).Length != originalLength)
        {
            throw new IOException($"Corrupt configuration backup at '{backupPath}' did not match original file length.");
        }
    }

    private static string BuildUniqueCorruptBackupPath(string directory, DateTime timestamp)
    {
        var stamp = timestamp.ToString("yyyyMMdd-HHmmss");
        var candidate = Path.Combine(directory, $"config.corrupt-{stamp}.json");
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        for (var suffix = 1; suffix < 1000; suffix++)
        {
            candidate = Path.Combine(directory, $"config.corrupt-{stamp}-{suffix}.json");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"config.corrupt-{stamp}-{Guid.NewGuid():N}.json");
    }

    private static void DefaultBackupCorruptFile(string sourcePath, string backupPath)
    {
        ExecuteWithRetries(() =>
        {
            using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var destination = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            source.CopyTo(destination);
            destination.Flush(flushToDisk: true);
        });
    }

    private const uint SddlRevision1 = 1;
    private const uint WaitObject0 = 0x00000000;
    private const uint WaitAbandoned = 0x00000080;

    private T ExecuteWithMutex<T>(Func<T> action)
    {
        var mutexHandle = CreateCrossProcessMutex(_mutexName);
        if (mutexHandle == IntPtr.Zero)
        {
            throw new IOException($"Could not open or create configuration lock '{_mutexName}' (Win32 error {Marshal.GetLastWin32Error()}).");
        }

        var acquired = false;
        try
        {
            var waitResult = WaitForSingleObject(mutexHandle, unchecked((uint)MutexWaitTimeoutMs));
            if (waitResult is WaitObject0 or WaitAbandoned)
            {
                acquired = true;
            }
            else
            {
                throw new IOException($"Timed out waiting for configuration lock '{_mutexName}'.");
            }

            return action();
        }
        finally
        {
            if (acquired)
            {
                _ = ReleaseMutex(mutexHandle);
            }

            _ = CloseHandle(mutexHandle);
        }
    }

    private const uint MutexSyncModifyAccess = 0x00100001;

    private static IntPtr CreateCrossProcessMutex(string mutexName)
    {
        var interactiveUserSid = IpcPipeSecurity.ResolveInteractiveUserSid();
        // Protected DACL granting SYNCHRONIZE | MUTEX_MODIFY_STATE (0x00100001) only to interactive user, Administrators, and SYSTEM.
        var sddl = $"D:P(A;;0x00100001;;;{interactiveUserSid.Value})(A;;0x00100001;;;BA)(A;;0x00100001;;;SY)";

        if (ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, SddlRevision1, out var securityDescriptor, IntPtr.Zero))
        {
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = Marshal.SizeOf<SecurityAttributes>(),
                    SecurityDescriptor = securityDescriptor,
                    InheritHandle = false
                };

                var handle = CreateMutex(ref attributes, initialOwner: false, mutexName);
                if (handle != IntPtr.Zero)
                {
                    return handle;
                }
            }
            finally
            {
                _ = LocalFree(securityDescriptor);
            }
        }

        var existing = OpenMutex(MutexSyncModifyAccess, inheritHandle: false, mutexName);
        if (existing != IntPtr.Zero)
        {
            return existing;
        }

        return CreateMutexDefaultSecurity(IntPtr.Zero, initialOwner: false, mutexName);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor,
        uint stringSdRevision,
        out IntPtr securityDescriptor,
        IntPtr securityDescriptorSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", EntryPoint = "CreateMutexW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateMutex(ref SecurityAttributes mutexAttributes, bool initialOwner, string name);

    [DllImport("kernel32.dll", EntryPoint = "CreateMutexW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateMutexDefaultSecurity(IntPtr mutexAttributes, bool initialOwner, string name);

    [DllImport("kernel32.dll", EntryPoint = "OpenMutexW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenMutex(uint desiredAccess, bool inheritHandle, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReleaseMutex(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static string BuildScopedMutexName(string fullDirectoryPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullDirectoryPath.ToUpperInvariant()));
        return DefaultMutexName + "." + Convert.ToHexString(hash.AsSpan(0, 8));
    }

    private static AppConfiguration ReadConfiguration(string path)
    {
        var json = ExecuteWithRetries(() =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        });

        return JsonSerializer.Deserialize<AppConfiguration>(json, JsonOptions)
            ?? throw new InvalidOperationException("The configuration file is empty.");
    }

    private static void WriteConfiguration(string path, string contents)
    {
        ExecuteWithRetries(() =>
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(contents);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(path))
                {
                    File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }
            }
        });
    }

    private static T ExecuteWithRetries<T>(Func<T> action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt >= IoRetryCount - 1)
                {
                    throw;
                }

                Thread.Sleep(IoRetryDelayMs * (attempt + 1));
            }
        }
    }

    private static void ExecuteWithRetries(Action action)
    {
        ExecuteWithRetries(() =>
        {
            action();
            return true;
        });
    }

    private static AppConfiguration CreateDefaultConfiguration()
    {
        return NormalizeConfiguration(AppConfiguration.CreateDefault(), baseDirectory: null);
    }

    private static AppConfiguration NormalizeConfiguration(AppConfiguration? configuration, string? baseDirectory)
    {
        configuration ??= new AppConfiguration();
        var supportedKeys = SupportedDeviceConfiguration.CreateCustomizableKeys();
        var supportedMappings = SupportedDeviceConfiguration.CreateCustomizableMappings();

        configuration.Theme = configuration.Theme switch
        {
            ThemePreference.Light => ThemePreference.Light,
            ThemePreference.Dark => ThemePreference.Dark,
            _ => ThemePreference.System
        };

        configuration.Preferences ??= new AppPreferences();
        configuration.Preferences.Language = configuration.Preferences.Language switch
        {
            AppLanguagePreference.English => AppLanguagePreference.English,
            AppLanguagePreference.Chinese => AppLanguagePreference.Chinese,
            _ => AppLanguagePreference.System
        };
        configuration.Preferences.PreferredPerformanceModeKey = BatteryControlCatalog.NormalizeSelectedPerformanceModeKey(
            configuration.Preferences.PreferredPerformanceModeKey);
        configuration.Preferences.PerformanceModeCycleKeys = BatteryControlCatalog.NormalizePerformanceModeCycleKeys(
            configuration.Preferences.PerformanceModeCycleKeys);
        configuration.Preferences.PreferredChargeLimitPercent = BatteryControlCatalog.NormalizeChargeLimitPercent(
            configuration.Preferences.PreferredChargeLimitPercent);
        configuration.Preferences.Osd ??= new OsdPreferences();
        configuration.Preferences.Osd.DisplayMode = configuration.Preferences.Osd.DisplayMode switch
        {
            OsdDisplayMode.IconOnly => OsdDisplayMode.IconOnly,
            OsdDisplayMode.TextOnly => OsdDisplayMode.TextOnly,
            _ => OsdDisplayMode.IconAndText
        };
        var osd = configuration.Preferences.Osd;
        osd.DurationMs = OsdPreferences.NormalizeDuration(osd.DurationMs <= 0 ? RuntimeDefaults.DefaultOsdDurationMs : osd.DurationMs);
        osd.BackgroundOpacityPercent = OsdPreferences.NormalizeOpacity(osd.BackgroundOpacityPercent < 0 ? RuntimeDefaults.DefaultOsdBackgroundOpacityPercent : osd.BackgroundOpacityPercent);
        if (osd.ScalePercent <= 0)
        {
            osd.ScalePercent = RuntimeDefaults.DefaultOsdScalePercent;
        }
        osd.SizePercent = OsdPreferences.NormalizeSize(osd.SizePercent);
        configuration.Touchpad = NormalizeTouchpadConfiguration(configuration.Touchpad, baseDirectory);

        configuration.Keys = supportedKeys
            .Select(CloneKey)
            .ToList();

        var mappingByKeyId = new Dictionary<string, KeyActionMappingConfiguration>(StringComparer.OrdinalIgnoreCase);
        var mappingById = new Dictionary<string, KeyActionMappingConfiguration>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in configuration.Mappings ?? [])
        {
            if (mapping is null)
            {
                continue;
            }

            var keyId = NormalizeOptional(mapping.KeyId);
            if (!string.IsNullOrWhiteSpace(keyId) && !mappingByKeyId.ContainsKey(keyId))
            {
                mappingByKeyId[keyId] = mapping;
            }

            var id = NormalizeOptional(mapping.Id);
            if (!string.IsNullOrWhiteSpace(id) && !mappingById.ContainsKey(id))
            {
                mappingById[id] = mapping;
            }
        }

        configuration.Mappings = supportedMappings
            .Select(template =>
            {
                mappingByKeyId.TryGetValue(template.KeyId, out var mappingByKey);
                mappingById.TryGetValue(template.Id, out var mappingByTemplateId);
                return NormalizeFixedMapping(mappingByKey ?? mappingByTemplateId, template);
            })
            .ToList();

        return configuration;
    }

    private static KeyDefinitionConfiguration CloneKey(KeyDefinitionConfiguration key)
    {
        return new KeyDefinitionConfiguration
        {
            Id = NormalizeId(key.Id),
            Name = NormalizeName(key.Name, ResourceStringService.GetString("Key.Unnamed", "Unnamed key")),
            Trigger = key.Trigger ?? new EventMatcherConfiguration()
        };
    }

    private static KeyActionMappingConfiguration NormalizeFixedMapping(
        KeyActionMappingConfiguration? mapping,
        KeyActionMappingConfiguration template)
    {
        var source = mapping ?? template;
        var normalizedAction = NormalizeAction(source.Action ?? template.Action ?? new ActionDefinitionConfiguration());
        var hasAssignedAction = !string.IsNullOrWhiteSpace(normalizedAction.Type);
        var allowEnabledWithoutAssignedAction = SupportedDeviceConfiguration.ShouldRemainEnabledWithoutAssignedAction(template.KeyId);
        var shouldEnable = mapping?.Enabled ?? template.Enabled;

        return new KeyActionMappingConfiguration
        {
            Id = template.Id,
            Name = template.Name,
            Enabled = shouldEnable && (hasAssignedAction || allowEnabledWithoutAssignedAction),
            KeyId = template.KeyId,
            Action = normalizedAction
        };
    }

    private static ActionDefinitionConfiguration NormalizeAction(ActionDefinitionConfiguration? action)
    {
        action ??= new ActionDefinitionConfiguration();
        action.Type = NormalizeActionType(action.Type);
        action.KeyChord = action.Type == HotkeyActionType.SendStandardKey
            ? StandardKeyCatalog.NormalizeChord(action.KeyChord)
            : null;

        var target = NormalizeOptional(action.Target);
        var arguments = NormalizeOptional(action.Arguments);

        action.Target = action.Type == HotkeyActionType.OpenApplication ? target : null;
        action.Arguments = action.Type == HotkeyActionType.OpenApplication ? arguments : null;
        return action;
    }

    private static TouchpadConfiguration NormalizeTouchpadConfiguration(TouchpadConfiguration? touchpad, string? baseDirectory)
    {
        touchpad ??= new TouchpadConfiguration();
        var surfaceWidth = RuntimeDefaults.DefaultTouchpadSurfaceWidth;
        var surfaceHeight = RuntimeDefaults.DefaultTouchpadSurfaceHeight;
        var lightPressThreshold = touchpad.LightPressThreshold > 0
            ? touchpad.LightPressThreshold
            : TouchpadHardwareSettings.MapPressSensitivityLevelToThreshold(touchpad.PressSensitivityLevel);
        var deepPressThreshold = touchpad.DeepPressHapticsEnabled
            ? touchpad.DeepPressThreshold
            : TouchpadHardwareSettings.DeepPressNeverThreshold;
        var pressThresholds = TouchpadHardwareSettings.NormalizeAutomaticPressThresholds(
            lightPressThreshold,
            deepPressThreshold);
        var feedbackStrength = touchpad.FeedbackStrength > 0
            ? touchpad.FeedbackStrength
            : TouchpadHardwareSettings.MapFeedbackLevelToStrength(touchpad.FeedbackLevel);
        var deepPressFeedbackStrength = touchpad.DeepPressFeedbackStrength > 0
            ? touchpad.DeepPressFeedbackStrength
            : TouchpadHardwareSettings.MapFeedbackLevelToDeepPressStrength(touchpad.FeedbackLevel);
        var feedbackStrengths = TouchpadHardwareSettings.NormalizeFeedbackStrengths(
            feedbackStrength,
            deepPressFeedbackStrength);
        var leftEdgeSlideAction = NormalizeAction(touchpad.LeftEdgeSlideAction);
        var rightEdgeSlideAction = NormalizeAction(touchpad.RightEdgeSlideAction);
        if (!HasAssignedAction(leftEdgeSlideAction) &&
            !HasAssignedAction(rightEdgeSlideAction) &&
            touchpad.EdgeSlideEnabled)
        {
            leftEdgeSlideAction = new ActionDefinitionConfiguration
            {
                Type = HotkeyActionType.BrightnessUp
            };
            rightEdgeSlideAction = new ActionDefinitionConfiguration
            {
                Type = HotkeyActionType.VolumeUp
            };
        }

        var edgeSlideEnabled = HasAssignedAction(leftEdgeSlideAction) || HasAssignedAction(rightEdgeSlideAction);

        return new TouchpadConfiguration
        {
            Enabled = touchpad.Enabled,
            LightPressThreshold = pressThresholds.LightStart,
            LightPressReleaseThreshold = pressThresholds.LightRelease,
            PressSensitivityLevel = TouchpadHardwareSettings.MapThresholdToPressSensitivityLevel(pressThresholds.LightStart),
            DeepPressThreshold = pressThresholds.DeepStart,
            DeepPressReleaseThreshold = pressThresholds.DeepRelease,
            LongPressDurationMs = Math.Clamp(
                touchpad.LongPressDurationMs <= 0 ? RuntimeDefaults.DefaultTouchpadCornerLongPressDurationMs : touchpad.LongPressDurationMs,
                200,
                3000),
            FeedbackLevel = TouchpadHardwareSettings.MapFeedbackStrengthToLevel(feedbackStrengths.Normal),
            FeedbackStrength = feedbackStrengths.Normal,
            DeepPressFeedbackStrength = feedbackStrengths.DeepPress,
            DeepPressHapticsEnabled = touchpad.DeepPressHapticsEnabled,
            EdgeSlideEnabled = edgeSlideEnabled,
            SurfaceWidth = surfaceWidth,
            SurfaceHeight = surfaceHeight,
            DeepPressAction = NormalizeAction(touchpad.DeepPressAction),
            FiveFingerPinchInAction = NormalizeAction(touchpad.FiveFingerPinchInAction),
            FiveFingerPinchOutAction = NormalizeAction(touchpad.FiveFingerPinchOutAction),
            LeftEdgeSlideAction = leftEdgeSlideAction,
            RightEdgeSlideAction = rightEdgeSlideAction,
            LeftTopCorner = NormalizeTouchpadCornerRegion(
                touchpad.LeftTopCorner,
                TouchpadCornerRegionConfiguration.CreateLeftTopDefault(),
                surfaceWidth,
                surfaceHeight),
            RightTopCorner = NormalizeTouchpadCornerRegion(
                touchpad.RightTopCorner,
                TouchpadCornerRegionConfiguration.CreateRightTopDefault(),
                surfaceWidth,
                surfaceHeight)
        };
    }

    private static TouchpadCornerRegionConfiguration NormalizeTouchpadCornerRegion(
        TouchpadCornerRegionConfiguration? region,
        TouchpadCornerRegionConfiguration template,
        int surfaceWidth,
        int surfaceHeight)
    {
        var bounds = NormalizeTouchpadBounds(region?.Bounds, template.Bounds, surfaceWidth, surfaceHeight);
        return new TouchpadCornerRegionConfiguration
        {
            Id = template.Id,
            Bounds = bounds,
            DeepPressAction = NormalizeAction(region?.DeepPressAction ?? template.DeepPressAction),
            LongPressAction = NormalizeAction(region?.LongPressAction ?? template.LongPressAction)
        };
    }

    private static TouchpadRegionBoundsConfiguration NormalizeTouchpadBounds(
        TouchpadRegionBoundsConfiguration? bounds,
        TouchpadRegionBoundsConfiguration template,
        int surfaceWidth,
        int surfaceHeight)
    {
        var normalized = new TouchpadRegionBoundsConfiguration
        {
            Left = Math.Clamp(bounds?.Left ?? template.Left, 0, surfaceWidth - 1),
            Top = Math.Clamp(bounds?.Top ?? template.Top, 0, surfaceHeight - 1),
            Right = Math.Clamp(bounds?.Right ?? template.Right, 1, surfaceWidth),
            Bottom = Math.Clamp(bounds?.Bottom ?? template.Bottom, 1, surfaceHeight)
        };

        if (normalized.Right <= normalized.Left || normalized.Bottom <= normalized.Top)
        {
            return new TouchpadRegionBoundsConfiguration
            {
                Left = template.Left,
                Top = template.Top,
                Right = template.Right,
                Bottom = template.Bottom
            };
        }

        return normalized;
    }

    private static bool HasAssignedAction(ActionDefinitionConfiguration? action)
    {
        return !string.IsNullOrWhiteSpace(action?.Type);
    }

    private static string NormalizeId(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? Guid.NewGuid().ToString("N") : value.Trim();
    }

    private static string NormalizeName(string? value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string NormalizeActionType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return HotkeyActionType.None;
        }

        return ActionCatalog.IsKnownActionType(value)
            ? value.Trim()
            : HotkeyActionType.None;
    }
}
