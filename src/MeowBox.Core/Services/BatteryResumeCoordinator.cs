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

        // Quantize to 60s buckets so minor sub-second tick jitter does not look like a new boot.
        var approxBootMinute = (DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)).ToUnixTimeSeconds() / 60;
        return $"tick:{approxBootMinute}";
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

    public string? ReadLastColdBootChargeResetBootId()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(StatePath))
                {
                    return null;
                }

                var json = File.ReadAllText(StatePath, Encoding.UTF8);
                var state = JsonSerializer.Deserialize<WorkerRuntimeState>(json, JsonOptions);
                return string.IsNullOrWhiteSpace(state?.LastColdBootChargeResetBootId)
                    ? null
                    : state.LastColdBootChargeResetBootId.Trim();
            }
            catch
            {
                return null;
            }
        }
    }

    public void SaveLastColdBootChargeResetBootId(string bootId)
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

    private int _latestDesiredChargeLimitPercent = BatteryControlCatalog.DefaultChargeLimitPercent;
    private long _chargeLimitMutationVersion;

    public BatteryStartupResumeCoordinator(
        Func<int?> queryHardwareChargeLimit,
        Action<int> applyHardwareChargeLimit,
        Func<string>? bootIdProvider = null,
        WorkerRuntimeStateStore? stateStore = null,
        Func<int, CancellationToken, Task>? delayAsync = null,
        int settleDelayMs = DefaultSettleDelayMs)
    {
        _queryHardwareChargeLimit = queryHardwareChargeLimit ?? throw new ArgumentNullException(nameof(queryHardwareChargeLimit));
        _applyHardwareChargeLimit = applyHardwareChargeLimit ?? throw new ArgumentNullException(nameof(applyHardwareChargeLimit));
        _bootIdProvider = bootIdProvider ?? SystemBootIdentityProvider.GetCurrentBootId;
        _stateStore = stateStore ?? new WorkerRuntimeStateStore();
        _delayAsync = delayAsync ?? ((ms, ct) => Task.Delay(ms, ct));
        _settleDelayMs = Math.Max(0, settleDelayMs);
    }

    public int LatestDesiredChargeLimitPercent => Volatile.Read(ref _latestDesiredChargeLimitPercent);

    public long ChargeLimitMutationVersion => Interlocked.Read(ref _chargeLimitMutationVersion);

    public void SyncConfiguredChargeLimit(int configuredPercent)
    {
        Volatile.Write(
            ref _latestDesiredChargeLimitPercent,
            BatteryControlCatalog.NormalizeChargeLimitPercent(configuredPercent));
    }

    public int RecordManualChargeLimitChange(int percent)
    {
        var normalized = BatteryControlCatalog.NormalizeChargeLimitPercent(percent);
        Volatile.Write(ref _latestDesiredChargeLimitPercent, normalized);
        Interlocked.Increment(ref _chargeLimitMutationVersion);
        return normalized;
    }

    public async Task<ChargeLimitActionOutcome> HandleColdBootStartupAsync(
        bool resetChargeLimitToFullOnStartup,
        CancellationToken cancellationToken = default)
    {
        var versionBeforeDelay = Interlocked.Read(ref _chargeLimitMutationVersion);
        var currentBootId = _bootIdProvider();
        var lastHandledBootId = _stateStore.ReadLastColdBootChargeResetBootId();
        var isUnhandledColdBoot = !string.Equals(currentBootId, lastHandledBootId, StringComparison.Ordinal);
        var shouldResetToFull = resetChargeLimitToFullOnStartup && isUnhandledColdBoot;

        if (_settleDelayMs > 0)
        {
            await _delayAsync(_settleDelayMs, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (Interlocked.Read(ref _chargeLimitMutationVersion) != versionBeforeDelay)
        {
            if (shouldResetToFull)
            {
                _stateStore.SaveLastColdBootChargeResetBootId(currentBootId);
            }

            return new ChargeLimitActionOutcome(HardwareWritten: false, AppliedChargeLimitPercent: null, ColdBootResetExecuted: false);
        }

        if (shouldResetToFull)
        {
            var fullLimit = BatteryControlCatalog.DefaultChargeLimitPercent;
            _applyHardwareChargeLimit(fullLimit);
            Volatile.Write(ref _latestDesiredChargeLimitPercent, fullLimit);
            _stateStore.SaveLastColdBootChargeResetBootId(currentBootId);
            return new ChargeLimitActionOutcome(HardwareWritten: true, AppliedChargeLimitPercent: fullLimit, ColdBootResetExecuted: true);
        }

        var desiredLimit = Volatile.Read(ref _latestDesiredChargeLimitPercent);
        var currentHardwareLimit = _queryHardwareChargeLimit();
        if (currentHardwareLimit.HasValue && currentHardwareLimit.Value == desiredLimit)
        {
            return new ChargeLimitActionOutcome(HardwareWritten: false, AppliedChargeLimitPercent: desiredLimit, ColdBootResetExecuted: false);
        }

        _applyHardwareChargeLimit(desiredLimit);
        return new ChargeLimitActionOutcome(HardwareWritten: true, AppliedChargeLimitPercent: desiredLimit, ColdBootResetExecuted: false);
    }

    /// <summary>
    /// Handles sleep/hibernate resume strictly WITHOUT applying the cold-boot 100% full-charge reset.
    /// Restores the latest pre-sleep charge limit (including tray changes) only if hardware drifted and the user did not manually change it during settle delay.
    /// </summary>
    public async Task<ChargeLimitActionOutcome> HandleSystemResumeAsync(CancellationToken cancellationToken = default)
    {
        var versionBeforeDelay = Interlocked.Read(ref _chargeLimitMutationVersion);
        var expectedPreSleepLimit = Volatile.Read(ref _latestDesiredChargeLimitPercent);

        if (_settleDelayMs > 0)
        {
            await _delayAsync(_settleDelayMs, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (Interlocked.Read(ref _chargeLimitMutationVersion) != versionBeforeDelay)
        {
            return new ChargeLimitActionOutcome(HardwareWritten: false, AppliedChargeLimitPercent: null, ColdBootResetExecuted: false);
        }

        var currentHardwareLimit = _queryHardwareChargeLimit();
        if (currentHardwareLimit.HasValue && currentHardwareLimit.Value == expectedPreSleepLimit)
        {
            return new ChargeLimitActionOutcome(HardwareWritten: false, AppliedChargeLimitPercent: expectedPreSleepLimit, ColdBootResetExecuted: false);
        }

        _applyHardwareChargeLimit(expectedPreSleepLimit);
        return new ChargeLimitActionOutcome(HardwareWritten: true, AppliedChargeLimitPercent: expectedPreSleepLimit, ColdBootResetExecuted: false);
    }
}
