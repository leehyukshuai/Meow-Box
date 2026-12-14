using System.Runtime.InteropServices;

namespace MeowBox.Core.Services;

public sealed class InstalledAppEntry
{
    public string Name { get; set; } = string.Empty;

    public string AppId { get; set; } = string.Empty;

    public string LaunchTarget => @"shell:AppsFolder\" + AppId;
}

public sealed class InstalledAppService
{
    private readonly object _sync = new();
    private Task<IReadOnlyList<InstalledAppEntry>>? _scanTask;
    private Dictionary<string, string>? _displayNameByTarget;

    public Task<IReadOnlyList<InstalledAppEntry>> GetInstalledAppsAsync()
    {
        lock (_sync)
        {
            if (_scanTask is null ||
                _scanTask.IsFaulted ||
                _scanTask.IsCanceled ||
                (_scanTask.IsCompletedSuccessfully && _scanTask.Result.Count == 0))
            {
                _scanTask = Task.Run(() =>
                {
                    var apps = ScanAppsFolder();
                    var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var app in apps)
                    {
                        if (!string.IsNullOrWhiteSpace(app.LaunchTarget) && !string.IsNullOrWhiteSpace(app.Name))
                        {
                            lookup.TryAdd(app.LaunchTarget, app.Name);
                        }

                        if (!string.IsNullOrWhiteSpace(app.AppId) && !string.IsNullOrWhiteSpace(app.Name))
                        {
                            lookup.TryAdd(app.AppId, app.Name);
                        }
                    }

                    lock (_sync)
                    {
                        _displayNameByTarget = lookup;
                    }

                    return apps;
                });
            }

            return _scanTask;
        }
    }

    public string? TryResolveDisplayName(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        var trimmed = target.Trim().Trim('"');
        Dictionary<string, string>? lookup;
        lock (_sync)
        {
            lookup = _displayNameByTarget;
        }

        if (lookup is not null)
        {
            if (lookup.TryGetValue(trimmed, out var exactName))
            {
                return exactName;
            }

            const string prefix = @"shell:AppsFolder\";
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                lookup.TryGetValue(trimmed[prefix.Length..], out var appIdName))
            {
                return appIdName;
            }
        }

        return FormatFallbackDisplayName(trimmed);
    }

    public static string? FormatFallbackDisplayName(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        var trimmed = target.Trim().Trim('"');
        const string prefix = @"shell:AppsFolder\";
        var candidate = trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[prefix.Length..]
            : trimmed;

        // If it looks like a file path or contains path separators, take the clean file stem.
        var lastSep = candidate.LastIndexOfAny(['\\', '/']);
        if (lastSep >= 0 && lastSep < candidate.Length - 1)
        {
            candidate = candidate[(lastSep + 1)..];
        }

        var ext = Path.GetExtension(candidate);
        if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileNameWithoutExtension(candidate);
            if (!string.IsNullOrWhiteSpace(stem))
            {
                return stem;
            }
        }

        // For UWP AUMIDs like Microsoft.WindowsCalculator_8wekyb3d8bbwe!App, extract the friendly package prefix.
        var bangIndex = candidate.IndexOf('!');
        if (bangIndex > 0)
        {
            var packagePart = candidate[..bangIndex];
            var underscoreIndex = packagePart.IndexOf('_');
            if (underscoreIndex > 0)
            {
                packagePart = packagePart[..underscoreIndex];
            }

            var lastDot = packagePart.LastIndexOf('.');
            if (lastDot >= 0 && lastDot < packagePart.Length - 1)
            {
                packagePart = packagePart[(lastDot + 1)..];
            }

            if (!string.IsNullOrWhiteSpace(packagePart))
            {
                return packagePart;
            }
        }

        return candidate;
    }

    private static IReadOnlyList<InstalledAppEntry> ScanAppsFolder()
    {
        var apps = new Dictionary<string, InstalledAppEntry>(StringComparer.OrdinalIgnoreCase);
        var appsFolderId = new Guid("1E87508D-89C2-42F0-8A7E-645A0F50CA58");
        var enumItemsHandler = new Guid("94F60519-2850-4924-AA5A-D15E84868039");
        var appUserModelIdKey = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);

        IShellItem? folder = null;
        IEnumShellItems? items = null;
        try
        {
            SHGetKnownFolderItem(appsFolderId, 0, 0, typeof(IShellItem).GUID, out folder);
            items = folder.BindToHandler(0, enumItemsHandler, typeof(IEnumShellItems).GUID);
            while (items.Next(1, out var item, out _) == 0)
            {
                try
                {
                    var appId = ((IShellItem2)item).GetString(appUserModelIdKey);
                    var displayName = item.GetDisplayName(0);
                    if (!string.IsNullOrWhiteSpace(appId) && !string.IsNullOrWhiteSpace(displayName))
                    {
                        apps.TryAdd(appId, new InstalledAppEntry
                        {
                            Name = displayName,
                            AppId = appId
                        });
                    }
                }
                catch (COMException)
                {
                    // Some items in AppsFolder do not expose an AppUserModelID.
                }
                finally
                {
                    Marshal.ReleaseComObject(item);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
        {
            return Array.Empty<InstalledAppEntry>();
        }
        finally
        {
            if (items is not null)
            {
                Marshal.ReleaseComObject(items);
            }

            if (folder is not null)
            {
                Marshal.ReleaseComObject(folder);
            }
        }

        return apps.Values
            .OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly record struct PropertyKey(Guid Format, uint Id);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        IEnumShellItems BindToHandler(nint context, in Guid handler, in Guid iid);
        void GetParent();
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetDisplayName(uint flags);
    }

    [ComImport, Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        // Five IShellItem methods and nine IShellItem2 methods precede GetString.
        void _VtblGap1_14();
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetString(in PropertyKey key);
    }

    [ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        [PreserveSig] int Next(uint count, out IShellItem item, out uint fetched);
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHGetKnownFolderItem(
        in Guid id,
        uint flags,
        nint token,
        in Guid iid,
        out IShellItem folder);
}
