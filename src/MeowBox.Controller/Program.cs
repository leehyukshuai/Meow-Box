using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace MeowBox.Controller;

public static class Program
{
    private static ITfThreadMgrEx? _desktopTsfThreadMgr;

    [STAThread]
    private static void Main(string[] args)
    {
        ActivateDesktopTsf();
        try
        {
            ComWrappersSupport.InitializeComWrappers();
            Application.Start(_ =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });
        }
        finally
        {
            DeactivateDesktopTsf();
        }
    }

    private static void ActivateDesktopTsf()
    {
        try
        {
            // Activate TSF on the UI thread in desktop mode (dwFlags = 0, without TF_TMF_IMMERSIVEMODE)
            // before WinUI 3's Application.Start initializes TextInputFramework. This ensures third-party
            // TSF IMEs (e.g., WeType) and built-in IMEs attach their native candidate UI cleanly in
            // unpackaged WinUI 3 apps on Windows 11 26H2 (Build 26300+).
            if (TF_CreateThreadMgr(out var threadMgrObj) == 0 && threadMgrObj is ITfThreadMgrEx threadMgr)
            {
                if (threadMgr.ActivateEx(out _, 0) == 0)
                {
                    _desktopTsfThreadMgr = threadMgr;
                }
            }
        }
        catch
        {
        }
    }

    private static void DeactivateDesktopTsf()
    {
        var threadMgr = _desktopTsfThreadMgr;
        _desktopTsfThreadMgr = null;
        if (threadMgr is null)
        {
            return;
        }

        try
        {
            _ = threadMgr.Deactivate();
        }
        catch
        {
        }
    }

    [ComImport]
    [Guid("3e90ade3-7594-4cb0-bb58-69628f5f458c")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfThreadMgrEx
    {
        [PreserveSig] int Activate(out uint clientId);
        [PreserveSig] int Deactivate();
        [PreserveSig] int CreateDocumentMgr(out IntPtr docMgr);
        [PreserveSig] int EnumDocumentMgrs(out IntPtr enumDocMgrs);
        [PreserveSig] int GetFocus(out IntPtr docMgr);
        [PreserveSig] int SetFocus(IntPtr docMgr);
        [PreserveSig] int AssociateFocus(IntPtr hwnd, IntPtr newDocMgr, out IntPtr prevDocMgr);
        [PreserveSig] int IsThreadFocus([MarshalAs(UnmanagedType.Bool)] out bool isFocus);
        [PreserveSig] int GetFunctionProvider(ref Guid clsid, out IntPtr provider);
        [PreserveSig] int EnumFunctionProviders(out IntPtr enumProviders);
        [PreserveSig] int GetGlobalCompartment(out IntPtr compMgr);
        [PreserveSig] int ActivateEx(out uint clientId, uint dwFlags);
        [PreserveSig] int GetActiveFlags(out uint flags);
    }

    [DllImport("msctf.dll")]
    private static extern int TF_CreateThreadMgr([MarshalAs(UnmanagedType.IUnknown)] out object? pptim);
}
