using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using MeowBox.Core.Models;

namespace MeowBox.Core.Services;

public static class SystemBootIdentityProvider
{
    private const string PrefetchParametersPath =
        @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";

    public static string GetCurrentBootId()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(PrefetchParametersPath);
            if (key is not null)
            {
                var bootId = key.GetValue("BootId");
                var baseTime = key.GetValue("BaseTime");
                if (bootId is not null)
                {
                    return $"boot:{bootId}:{baseTime ?? 0}";
                }
            }
        }
        catch
        {
        }

        // A wall-clock estimate can change within a boot after a clock correction.
        return string.Empty;
    }
}

public sealed class WorkerRuntimeStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _sync = new();

    public WorkerRuntimeStateStore(string? directoryPath = null)
    {
        var directory = string.IsNullOrWhiteSpace(directoryPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeowBox")
            : Path.GetFullPath(directoryPath);
        StatePath = Path.Combine(directory, "runtime-state.json");
    }

    public string StatePath { get; }

    public bool? ObserveBoot(string bootId)
    {
        if (string.IsNullOrWhiteSpace(bootId))
        {
            return null;
        }

        lock (_sync)
        {
            try
            {
                var json = File.ReadAllText(StatePath, Encoding.UTF8);
                var state = JsonSerializer.Deserialize<WorkerRuntimeState>(json, JsonOptions);
                if (string.IsNullOrWhiteSpace(state?.LastColdBootChargeResetBootId))
                {
                    return null;
                }

                if (state.LastColdBootChargeResetBootId == bootId)
                {
                    return false;
                }
            }
            catch (FileNotFoundException)
            {
                // A new install or a deleted record cannot prove that Windows just booted.
                SaveLastColdBootChargeResetBootId(bootId);
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }

            // Reserve this boot before a delay or hardware write. Never retry a possible reset on restart.
            SaveLastColdBootChargeResetBootId(bootId);
            return true;
        }
    }

    private void SaveLastColdBootChargeResetBootId(string bootId)
    {
        if (string.IsNullOrWhiteSpace(bootId))
        {
            return;
        }

        lock (_sync)
        {
            var directory = Path.GetDirectoryName(StatePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var payload = JsonSerializer.Serialize(
                new WorkerRuntimeState { LastColdBootChargeResetBootId = bootId.Trim() },
                JsonOptions) + Environment.NewLine;

            var tempPath = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(payload);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(StatePath))
                {
                    File.Replace(tempPath, StatePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tempPath, StatePath);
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
        }
    }

    private sealed class WorkerRuntimeState
    {
        public string? LastColdBootChargeResetBootId { get; set; }
    }
}

public sealed record ChargeLimitActionOutcome(bool HardwareWritten, int? AppliedChargeLimitPercent, bool ColdBootResetExecuted);

/// <summary>
/// Separates cold-boot startup charge-limit reset from sleep/hibernate resume restoration,
/// preserving tray/controller updates and never overwriting manual changes made during settle delays.
/// </summary>
public sealed class BatteryStartupResumeCoordinator
{
    public const int DefaultSettleDelayMs = 2000;

    private readonly Func<string> _bootIdProvider;
    private readonly WorkerRuntimeStateStore _stateStore;
    private readonly Func<int, CancellationToken, Task> _delayAsync;
    private readonly Func<int?> _queryHardwareChargeLimit;
    private readonly Action<int> _applyHardwareChargeLimit;
    private readonly int _settleDelayMs;
    private readonly object _chargeSync = new();
    private readonly Action<int>? _persistLimit;

    private int _latestDesiredChargeLimitPercent = BatteryControlCatalog.DefaultChargeLimitPercent;
    private long _chargeLimitMutationVersion;

    public BatteryStartupResumeCoordinator(
        Func<int?> queryHardwareChargeLimit,
        Action<int> applyHardwareChargeLimit,
        Func<string>? bootIdProvider = null,
        WorkerRuntimeStateStore? stateStore = null,
        Func<int, CancellationToken, Task>? delayAsync = null,
        int settleDelayMs = DefaultSettleDelayMs,
        Action<int>? persistLimit = null)
    {
        _queryHardwareChargeLimit = queryHardwareChargeLimit ?? throw new ArgumentNullException(nameof(queryHardwareChargeLimit));
        _applyHardwareChargeLimit = applyHardwareChargeLimit ?? throw new ArgumentNullException(nameof(applyHardwareChargeLimit));
        _bootIdProvider = bootIdProvider ?? SystemBootIdentityProvider.GetCurrentBootId;
        _stateStore = stateStore ?? new WorkerRuntimeStateStore();
        _delayAsync = delayAsync ?? ((ms, ct) => Task.Delay(ms, ct));
        _persistLimit = persistLimit;
        _settleDelayMs = Math.Max(0, settleDelayMs);
    }

    public int LatestDesiredChargeLimitPercent => Volatile.Read(ref _latestDesiredChargeLimitPercent);

    public long ChargeLimitMutationVersion => Interlocked.Read(ref _chargeLimitMutationVersion);

    public void SyncConfiguredChargeLimit(int configuredPercent, long? expectedVersion = null)
    {
        lock (_chargeSync)
        {
            if (expectedVersion.HasValue && expectedVersion != _chargeLimitMutationVersion)
            {
                return;
            }

            SetDesiredLimit(BatteryControlCatalog.NormalizeChargeLimitPercent(configuredPercent));
        }
    }

    private void SetDesiredLimit(int limit)
    {
        Volatile.Write(ref _latestDesiredChargeLimitPercent, limit);
        Interlocked.Increment(ref _chargeLimitMutationVersion);
    }

    public void ApplyManualChargeLimit(int percent)
    {
        lock (_chargeSync)
        {
            var limit = BatteryControlCatalog.NormalizeChargeLimitPercent(percent);
            _applyHardwareChargeLimit(limit);
            SetDesiredLimit(limit);
            _persistLimit?.Invoke(limit);
        }
    }

    public Task<ChargeLimitActionOutcome> HandleColdBootStartupAsync(
        bool resetChargeLimitToFullOnStartup, CancellationToken cancellationToken = default)
    {
        lock (_chargeSync)
        {
            var newBoot = _stateStore.ObserveBoot(_bootIdProvider());
            if (newBoot != true)
            {
                return Task.FromResult(new ChargeLimitActionOutcome(false, null, false));
            }

            return RestoreAsync(resetChargeLimitToFullOnStartup, cancellationToken);
        }
    }

    public Task<ChargeLimitActionOutcome> HandleSystemResumeAsync(CancellationToken cancellationToken = default) =>
        RestoreAsync(false, cancellationToken);

    private async Task<ChargeLimitActionOutcome> RestoreAsync(bool reset, CancellationToken cancellationToken)
    {
        long version;
        int desired;
        lock (_chargeSync)
        {
            version = _chargeLimitMutationVersion;
            desired = reset ? BatteryControlCatalog.DefaultChargeLimitPercent : _latestDesiredChargeLimitPercent;
        }

        if (_settleDelayMs > 0)
        {
            await _delayAsync(_settleDelayMs, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (version != ChargeLimitMutationVersion)
        {
            return new ChargeLimitActionOutcome(false, null, false);
        }

        // Do not hold the mutation lock across a slow query. Revalidate under it immediately before writing.
        var current = reset ? null : _queryHardwareChargeLimit();
        lock (_chargeSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (version != _chargeLimitMutationVersion)
            {
                return new ChargeLimitActionOutcome(false, null, false);
            }

            if (!reset && (current is null || current == desired))
            {
                return new ChargeLimitActionOutcome(false, current, false);
            }

            _applyHardwareChargeLimit(desired);
            if (reset)
            {
                SetDesiredLimit(desired);
                _persistLimit?.Invoke(desired);
            }

            return new ChargeLimitActionOutcome(true, desired, reset);
        }
    }
}
