using System.Runtime.InteropServices;
using Microsoft.Windows.Widgets.Providers;

namespace Taskfold.WidgetProvider;

[ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IClassFactory
{
    [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance);
    [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool Lock);
}

/// <summary>Hands the widgets host a <see cref="TaskfoldWidgetProvider"/> when it asks COM for the class.</summary>
[ComVisible(true)]
sealed class ProviderFactory : IClassFactory
{
    const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110), E_NOINTERFACE = unchecked((int)0x80004002);
    static readonly Guid IUnknown = new("00000000-0000-0000-C000-000000000046");

    public int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance)
    {
        instance = IntPtr.Zero;
        if (outer != IntPtr.Zero) return CLASS_E_NOAGGREGATION;
        if (iid != IUnknown && iid != typeof(IWidgetProvider).GUID) return E_NOINTERFACE;
        instance = WinRT.MarshalInterface<IWidgetProvider>.FromManaged(new TaskfoldWidgetProvider());
        return 0;
    }

    public int LockServer(bool Lock) => 0;
}
