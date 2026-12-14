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

    public Task<IReadOnlyList<InstalledAppEntry>> GetInstalledAppsAsync()
    {
        lock (_sync)
        {
            if (_scanTask is null ||
                _scanTask.IsFaulted ||
                _scanTask.IsCanceled ||
                (_scanTask.IsCompletedSuccessfully && _scanTask.Result.Count == 0))
            {
                _scanTask = Task.Run(ScanAppsFolder);
            }

            return _scanTask;
        }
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
