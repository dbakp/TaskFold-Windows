using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>
/// The taskbar jump list: New Task, Today, Inbox, Upcoming, Search and Focus as tasks, plus the first few projects as a "Projects" group.
/// What it contains and the arguments each entry starts the app with are <see cref="JumpListPlan"/> (Core, unit tested); this class only
/// turns that plan into shell links through <c>ICustomDestinationList</c>. Each entry starts <c>Taskfold.exe</c> with its arguments, and the
/// single-instance guard forwards them to the running app, which routes them through <see cref="LaunchRouter"/>.
/// Windows only: written against the documented COM interfaces and compiled here, but never run here (see docs of the final report).
/// </summary>
public static class JumpList
{
    static string _written = "";

    /// <summary>The plan for the current data: the fixed tasks plus the person's projects in sidebar order.</summary>
    public static JumpListPlan PlanFor(AppHost host)
        => JumpListPlan.Build(ProjectTree.Outline(host.Rows("projects")).Select(p => (p.Id, p.Project.StrOr("name"))));

    /// <summary>Writes the jump list when it differs from what was last written. Safe to call often; false when nothing was written.</summary>
    public static bool Refresh(AppHost host, string? exePath = null)
    {
        if (!OperatingSystem.IsWindows()) return false;
        exePath ??= PlatformServices.ExecutablePath;
        if (exePath is null) return false;
        var plan = PlanFor(host);
        if (plan.Signature == _written) return false;
        if (!TryWrite(plan, exePath)) return false;
        _written = plan.Signature;
        return true;
    }

    /// <summary>Registers <paramref name="plan"/> for this app (its AppUserModelID). False when Windows refused or the interop failed.</summary>
    public static bool TryWrite(JumpListPlan plan, string exePath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return Write(plan, exePath); }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException or NotSupportedException)
        {
            Debug.WriteLine("Jump list unavailable: " + ex.Message);
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    static bool Write(JumpListPlan plan, string exePath)
    {
        var list = (ICustomDestinationList)new DestinationList();
        list.SetAppID(AppUserModelIdRegistration.Aumid);
        var arrayId = typeof(IObjectArray).GUID;
        if (list.BeginList(out _, ref arrayId, out _) < 0) return false;
        try
        {
            if (Collect(plan.Tasks, exePath) is { } tasks) list.AddUserTasks(tasks);
            foreach (var group in plan.Groups)
                if (Collect(group.Items, exePath) is { } items) list.AppendCategory(group.Title, items);
            list.CommitList();
            return true;
        }
        catch
        {
            try { list.AbortList(); } catch (COMException) { /* nothing to abort */ }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    static IObjectArray? Collect(System.Collections.Generic.IReadOnlyList<JumpListItem> items, string exePath)
    {
        if (items.Count == 0) return null;
        var collection = (IObjectCollection)new EnumerableObjectCollection();
        foreach (var item in items) collection.AddObject(Link(item, exePath));
        return (IObjectArray)collection;
    }

    [SupportedOSPlatform("windows")]
    static IShellLinkW Link(JumpListItem item, string exePath)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(exePath);
        link.SetArguments(item.Arguments);
        link.SetDescription(item.Description);
        link.SetIconLocation(exePath, 0);
        var store = (IPropertyStore)link;
        var title = new PropVariant { Type = 31 /* VT_LPWSTR */, Pointer = Marshal.StringToCoTaskMemUni(item.Title) };
        try
        {
            var key = new PropertyKey { Format = new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), Id = 2 }; // PKEY_Title
            store.SetValue(ref key, ref title);
            store.Commit();
        }
        finally { Marshal.FreeCoTaskMem(title.Pointer); }
        return link;
    }

    // ---- COM declarations (shobjidl.h / propsys.h) ----

    [ComImport, Guid("77F10CF0-3DB5-4966-B520-B7C54FD35ED6")] class DestinationList { }
    [ComImport, Guid("2D3468C1-36A7-43B6-AC24-D3F02FD9607A")] class EnumerableObjectCollection { }
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }

    [ComImport, Guid("6332DEBF-87B5-4670-90C0-5E57B408A49E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICustomDestinationList
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        [PreserveSig] int BeginList(out uint minSlots, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object removed);
        [PreserveSig] int AppendCategory([MarshalAs(UnmanagedType.LPWStr)] string category, IObjectArray items);
        void AppendKnownCategory(int category);
        [PreserveSig] int AddUserTasks(IObjectArray tasks);
        void CommitList();
        void GetRemovedDestinations(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object removed);
        void DeleteList([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void AbortList();
    }

    [ComImport, Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IObjectArray
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object item);
    }

    [ComImport, Guid("5632B1A4-E38A-400A-928A-D4CD63230295"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IObjectCollection
    {
        // IObjectArray, repeated so the vtable layout is right.
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object item);
        void AddObject([MarshalAs(UnmanagedType.Interface)] object item);
        void AddFromArray(IObjectArray source);
        void RemoveObjectAt(uint index);
        void Clear();
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        void GetPath([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int max, IntPtr data, uint flags);
        void GetIDList(out IntPtr idl);
        void SetIDList(IntPtr idl);
        void GetDescription([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct PropertyKey { public Guid Format; public uint Id; }

    /// <summary>A PROPVARIANT holding a string: the type and the pointer, padded to the 24 bytes of the 64-bit layout.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }
}
