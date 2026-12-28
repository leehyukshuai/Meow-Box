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

public sealed class BatteryStartupResumeCoordinator(
    Func<int?> queryHardwareChargeLimit,
    Action<int> applyHardwareChargeLimit,
    Func<int, int?, bool> persistLimit,
    Action<bool> refresh,
    Action<string> log,
    CancellationToken shutdown,
    Func<bool?> observeBoot,
    Func<int, bool> resetStillRequested,
    Func<int, CancellationToken, Task>? delayAsync = null)
{
    private readonly object _chargeSync = new();
    private readonly Func<int, CancellationToken, Task> _delay = delayAsync ?? Task.Delay;
    private bool _initialized;
    private bool _resetOnStartup;
    private int _target;
    private long _version;
    private CancellationTokenSource? _pending;
    private Task _flight = Task.CompletedTask;
    private bool _suspended;

    public long ChargeLimitMutationVersion => Interlocked.Read(ref _version);

    public Task SyncConfiguredChargeLimit(int percent, bool resetOnStartup, long expectedVersion)
    {
        lock (_chargeSync)
        {
            if (_version != expectedVersion || (_initialized && _target == percent && _resetOnStartup == resetOnStartup))
            {
                return _flight;
            }

            var first = !_initialized;
            var enablingReset = resetOnStartup && (first || !_resetOnStartup);
            _initialized = true;
            _resetOnStartup = resetOnStartup;
            SetTarget(percent);

            // When opting out mid-session, reserve this boot without resetting until the next one.
            if (enablingReset)
            {
                try
                {
                    if (observeBoot() == true && first)
                    {
                        return StartLocked("cold-boot", reset: true);
                    }
                }
                catch (Exception error)
                {
                    log($"cold-boot target={_target} skipped={error.GetType().Name}");
                }
            }

            return resetOnStartup ? Task.CompletedTask : StartLocked(first ? "startup" : "config");
        }
    }

    private void SetTarget(int percent)
    {
        _pending?.Cancel();
        _pending = null;
        _target = percent;
        Interlocked.Increment(ref _version);
    }

    public Task ApplyManualChargeLimitAsync(int percent)
    {
        lock (_chargeSync)
        {
            // A late first disk read must not reset a choice made after startup.
            _initialized = true;
            SetTarget(BatteryControlCatalog.NormalizeChargeLimitPercent(percent));
            persistLimit(_target, null);
            // Start the first attempt immediately on the command thread.
            return StartLocked("manual", manual: true);
        }
    }

    public void Suspend()
    {
        lock (_chargeSync)
        {
            _suspended = true;
            _pending?.Cancel();
            _pending = null;
        }
    }

    public Task HandleSystemResumeAsync(bool displayOnly = false)
    {
        lock (_chargeSync)
        {
            _suspended = false;
            return displayOnly && _resetOnStartup ? Task.CompletedTask : StartLocked(displayOnly ? "display" : "resume");
        }
    }

    public Task CheckPersistentAsync(string reason, int? observed = null)
    {
        lock (_chargeSync)
        {
            return _resetOnStartup || observed == _target ? Task.CompletedTask : StartLocked(reason);
        }
    }

    private Task StartLocked(string reason, bool reset = false, bool manual = false)
    {
        if ((!manual && (!_initialized || _suspended)) || shutdown.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        if (_pending is not null)
        {
            return _flight;
        }

        var pending = _pending = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var version = _version;
        var desired = reset ? BatteryControlCatalog.DefaultChargeLimitPercent : _target;
        return _flight = RestoreAsync(reason, desired, reset, version, pending, manual);
    }

    private async Task RestoreAsync(string reason, int desired, bool reset, long version,
        CancellationTokenSource pending, bool manual)
    {
        var token = pending.Token;
        int? current = null;
        var result = "unavailable";
        int? mismatch = null;
        var attempts = 0;
        try
        {
            while (attempts < 3)
            {
                if (!manual || attempts > 0)
                {
                    await _delay(attempts == 0 ? 2000 : 700 * attempts, token).ConfigureAwait(false);
                }

                attempts++;
                var stage = "read";
                try
                {
                    token.ThrowIfCancellationRequested();
                    current = null;
                    current = queryHardwareChargeLimit();
                    if (current is null || !BatteryControlCatalog.ChargeLimitOrder.Contains(current.Value))
                    {
                        result = "unavailable";
                        continue;
                    }

                    if (current != desired)
                    {
                        lock (_chargeSync)
                        {
                            token.ThrowIfCancellationRequested();
                            if (version != _version || (reset && (!_resetOnStartup || !resetStillRequested(_target))))
                            {
                                return;
                            }

                            mismatch = current;
                            stage = "write";
                            applyHardwareChargeLimit(desired);
                        }

                        stage = "verify";
                        await _delay(700, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        current = null;
                        current = queryHardwareChargeLimit();
                        if (current != desired)
                        {
                            result = "verify-mismatch";
                            continue;
                        }
                    }

                    if (reset)
                    {
                        lock (_chargeSync)
                        {
                            token.ThrowIfCancellationRequested();
                            if (version != _version || !persistLimit(desired, _target))
                            {
                                return;
                            }

                            _target = desired;
                            Interlocked.Increment(ref _version);
                        }
                    }

                    result = "verified";
                    break;
                }
                catch (Exception error)
                {
                    token.ThrowIfCancellationRequested();
                    result = $"{stage}-{error.GetType().Name}";
                }
            }

            token.ThrowIfCancellationRequested();
            if (mismatch.HasValue || attempts > 1 || reset)
            {
                log($"{reason} target={desired} mismatch={mismatch?.ToString() ?? "-"} read={current?.ToString() ?? "null"} attempts={attempts} result={result}");
            }

            // A repair triggered by a performance read must not start another verification cycle.
            refresh(result == "verified" && reason != "readback");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_chargeSync)
            {
                if (_pending == pending)
                {
                    _pending = null;
                }
                pending.Dispose();
            }
        }
    }
}
