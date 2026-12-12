using System.Runtime.InteropServices;

namespace Taskfold.WidgetProvider;

/// <summary>
/// Entry point. Windows starts this program with <c>-RegisterProcessAsComServer</c> when a Taskfold widget needs its provider
/// (the command line is in the package manifest). It registers the provider's class factory, answers the widgets host, and exits
/// when the last Taskfold widget has been removed. Started any other way it explains itself and exits.
/// </summary>
static class Program
{
    [DllImport("ole32.dll")]
    static extern int CoRegisterClassObject(ref Guid clsid, [MarshalAs(UnmanagedType.IUnknown)] object factory, uint context, uint flags, out uint cookie);

    [DllImport("ole32.dll")]
    static extern int CoRevokeClassObject(uint cookie);

    const uint CLSCTX_LOCAL_SERVER = 0x4, REGCLS_MULTIPLEUSE = 1;

    [STAThread]
    static int Main(string[] args)
    {
        if (!args.Contains("-RegisterProcessAsComServer", StringComparer.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Taskfold.Widgets is the Windows widgets provider. Windows starts it when a Taskfold widget is on the widgets board.");
            return 2;
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var clsid = TaskfoldWidgetProvider.ClassId;
        var hr = CoRegisterClassObject(ref clsid, new ProviderFactory(), CLSCTX_LOCAL_SERVER, REGCLS_MULTIPLEUSE, out var cookie);
        if (hr < 0) return hr;
        try
        {
            // Exit when no widget is left (the host keeps one active while any is on the board), or when none shows up within a minute.
            TaskfoldWidgetProvider.NoWidgetsLeft.Wait(TimeSpan.FromMinutes(1));
            TaskfoldWidgetProvider.NoWidgetsLeft.Wait();
        }
        finally { CoRevokeClassObject(cookie); }
        return 0;
    }
}
