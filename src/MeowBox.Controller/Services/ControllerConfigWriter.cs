using System.Text.Json;
using System.Text.Json.Nodes;
using MeowBox.Core.Models;
using MeowBox.Core.Services;

namespace MeowBox.Controller.Services;

internal sealed class ControllerConfigWriter(AppConfigService service)
{
    private readonly object _sync = new();
    private JsonObject? _baseline;
    private long _sequence;

    public bool IsDegraded { get; private set; }

    public AppConfiguration Load()
    {
        IsDegraded = !service.TryLoad(out var loaded, out _);
        return loaded ?? AppConfiguration.CreateDefault();
    }

    public AppConfiguration RestoreDefaults()
    {
        lock (_sync)
        {
            Interlocked.Increment(ref _sequence);
            var restored = service.RestoreDefaultFile();
            IsDegraded = false;
            return restored;
        }
    }

    // Capture the UI's normalized values, which may differ from the serialized defaults.
    public void SetBaseline(AppConfiguration configuration) => _baseline = Snapshot(configuration);

    public Func<bool> Capture(AppConfiguration configuration)
    {
        var snapshot = Snapshot(configuration);
        var version = Interlocked.Increment(ref _sequence);
        return () =>
        {
            lock (_sync)
            {
                if (version != Interlocked.Read(ref _sequence) || _baseline is null ||
                    JsonNode.DeepEquals(_baseline, snapshot))
                {
                    return false;
                }

                if (IsDegraded && !service.TryLoad(out _, out _))
                {
                    return false;
                }

                service.Update(disk =>
                {
                    var latest = JsonSerializer.SerializeToNode(disk)!.AsObject();
                    MergeChanges(_baseline, snapshot, latest);
                    var merged = latest.Deserialize<AppConfiguration>()!;
                    disk.Theme = merged.Theme;
                    disk.Preferences = merged.Preferences;
                    disk.Touchpad = merged.Touchpad;
                    disk.Mappings = merged.Mappings;
                    disk.Keys = merged.Keys;
                });
                IsDegraded = false;
                _baseline = snapshot;
                return true;
            }
        };
    }

    private static JsonObject Snapshot(AppConfiguration configuration)
    {
        var copy = JsonSerializer.SerializeToNode(configuration)!.AsObject();
        // These preferences have dedicated writes shared with the tray.
        var preferences = copy[nameof(AppConfiguration.Preferences)]!.AsObject();
        preferences.Remove(nameof(AppPreferences.SwitchToBatteryModeOnDcThresholdPercent));
        preferences.Remove(nameof(AppPreferences.PreferredChargeLimitPercent));
        preferences.Remove(nameof(AppPreferences.PreferredPerformanceModeKey));
        preferences.Remove(nameof(AppPreferences.PreferredDcPerformanceModeKey));
        return copy;
    }

    private static void MergeChanges(JsonObject before, JsonObject after, JsonObject latest)
    {
        foreach (var key in before.Select(p => p.Key).Union(after.Select(p => p.Key)))
        {
            if (JsonNode.DeepEquals(before[key], after[key]))
            {
                continue;
            }

            if (before[key] is JsonObject previous && after[key] is JsonObject current && latest[key] is JsonObject target)
            {
                MergeChanges(previous, current, target);
            }
            else if (key == nameof(AppConfiguration.Mappings) && before[key] is JsonArray oldMappings &&
                     after[key] is JsonArray newMappings && latest[key] is JsonArray mappings)
            {
                // Mapping IDs are fixed by the device catalog. Order is not an identity.
                foreach (var item in newMappings.OfType<JsonObject>())
                {
                    var id = item["Id"]?.GetValue<string>();
                    if (oldMappings.OfType<JsonObject>().FirstOrDefault(x => x["Id"]?.GetValue<string>() == id) is { } old &&
                        mappings.OfType<JsonObject>().FirstOrDefault(x => x["Id"]?.GetValue<string>() == id) is { } mapping)
                    {
                        MergeChanges(old, item, mapping);
                    }
                }
            }
            else
            {
                latest[key] = after[key]?.DeepClone();
            }
        }
    }
}
