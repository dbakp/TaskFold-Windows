#if WINDOWS
using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.ApplicationModel.DataTransfer;

namespace Taskfold.App.Platform;

/// <summary>
/// The Windows share sheet for an UNPACKAGED app: <c>IDataTransferManagerInterop</c> ties a DataTransferManager to a window handle, then
/// <c>ShowShareUIForWindow</c> opens the system share UI (Mail, Teams, Nearby sharing, other apps). The link is offered as a web link with
/// its title. Returns false when the sheet could not be opened, so the caller can fall back to copying.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
internal static class WindowsShare
{
    [ComImport, Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDataTransferManagerInterop
    {
        IntPtr GetForWindow(IntPtr appWindow, [In] ref Guid riid);
        void ShowShareUIForWindow(IntPtr appWindow);
    }

    static readonly Guid DataTransferManagerId = new("a5caee9b-8708-49d1-8d36-67d25a8da00c");
    static DataTransferManager? _manager;
    static Uri? _url;
    static string _title = "";

    public static bool Show(IntPtr window, string title, string url)
    {
        if (window == IntPtr.Zero || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        try
        {
            var interop = DataTransferManager.As<IDataTransferManagerInterop>();
            _url = uri; _title = title;
            if (_manager is null)
            {
                var id = DataTransferManagerId;
                _manager = WinRT.MarshalInterface<DataTransferManager>.FromAbi(interop.GetForWindow(window, ref id));
                _manager.DataRequested += (_, e) =>
                {
                    if (_url is null) return;
                    e.Request.Data.Properties.Title = _title.Length > 0 ? _title : _url.Host;
                    e.Request.Data.SetWebLink(_url);
                };
            }
            interop.ShowShareUIForWindow(window);
            return true;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or PlatformNotSupportedException or InvalidOperationException or ArgumentException) { return false; }
    }
}
#endif
