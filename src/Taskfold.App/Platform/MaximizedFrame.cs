using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;

namespace Taskfold.App.Platform;

/// <summary>A rectangle in physical screen pixels (left, top, right, bottom, like a Win32 RECT).</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom);

/// <summary>
/// Keeps the custom title bar and caption buttons flush with the top of the screen when the window is maximized.
/// Windows places a maximized, resizable window about one resize frame (8 px, 10 px at 125 percent) beyond the monitor
/// on every side and expects the non-client calculation to take that frame back off. Avalonia does that by subtracting a
/// frame thickness it computes itself (WindowImpl.AppWndProc.cs, WM_NCCALCSIZE); where that disagrees with what Windows
/// placed, a strip of the frame stays above the client area and the drawn caption buttons sit below the screen edge.
/// The hook below answers WM_NCCALCSIZE for a maximized window with the monitor's work area itself, which is exactly the
/// area a maximized window should fill whatever the frame metrics are. Normal windows are left to Avalonia.
/// </summary>
public static class MaximizedFrame
{
    /// <summary>
    /// The client rectangle for a window being (re)calculated: the monitor's work area when maximized, otherwise
    /// <c>null</c> (let the default calculation run).
    /// </summary>
    public static PixelRect? ClientRect(bool maximized, bool minimized, PixelRect workArea) =>
        maximized && !minimized && workArea.Right > workArea.Left && workArea.Bottom > workArea.Top ? workArea : null;

    /// <summary>The screen edges that carry an auto-hide taskbar.</summary>
    [Flags]
    public enum Edges { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8 }

    /// <summary>
    /// Like <see cref="ClientRect(bool, bool, PixelRect)"/>, but an auto-hide taskbar on an edge leaves one pixel there. An auto-hide
    /// taskbar does not shrink the work area, so a maximized window covers the whole monitor and the taskbar can never slide in;
    /// the pixel left uncovered is where the pointer has to go to reveal it (the same thing Windows does for its own windows).
    /// </summary>
    public static PixelRect? ClientRect(bool maximized, bool minimized, PixelRect workArea, Edges autoHide)
    {
        if (ClientRect(maximized, minimized, workArea) is not { } r) return null;
        var left = r.Left + ((autoHide & Edges.Left) != 0 ? 1 : 0);
        var top = r.Top + ((autoHide & Edges.Top) != 0 ? 1 : 0);
        var right = r.Right - ((autoHide & Edges.Right) != 0 ? 1 : 0);
        var bottom = r.Bottom - ((autoHide & Edges.Bottom) != 0 ? 1 : 0);
        return right > left && bottom > top ? new PixelRect(left, top, right, bottom) : r;
    }

    /// <summary>Installs the hook on a window (before or after it is shown). No-op off Windows.</summary>
    public static void Install(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        Win32Properties.AddWndProcHookCallback(window, Hook);
    }

    const uint WM_NCCALCSIZE = 0x0083;

    [SupportedOSPlatform("windows")]
    static IntPtr Hook(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_NCCALCSIZE || wParam == IntPtr.Zero || lParam == IntPtr.Zero) return IntPtr.Zero;
        // The first RECT of NCCALCSIZE_PARAMS is the proposed window rectangle (input) and the client rectangle (output).
        var proposed = new Native.Rect
        {
            Left = Marshal.ReadInt32(lParam, 0), Top = Marshal.ReadInt32(lParam, 4),
            Right = Marshal.ReadInt32(lParam, 8), Bottom = Marshal.ReadInt32(lParam, 12),
        };
        var monitor = Native.MonitorFromRect(ref proposed, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
        if (monitor == IntPtr.Zero || !Native.GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;
        var work = new PixelRect(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
        if (ClientRect(Native.IsZoomed(hwnd), Native.IsIconic(hwnd), work, AutoHideEdges(info.Monitor)) is not { } client) return IntPtr.Zero;
        Marshal.WriteInt32(lParam, 0, client.Left);
        Marshal.WriteInt32(lParam, 4, client.Top);
        Marshal.WriteInt32(lParam, 8, client.Right);
        Marshal.WriteInt32(lParam, 12, client.Bottom);
        handled = true;
        return IntPtr.Zero;
    }

    /// <summary>Which edges of this monitor have an auto-hide taskbar (only those where the work area reaches the edge matter, and an auto-hide bar never shrinks it).</summary>
    [SupportedOSPlatform("windows")]
    static Edges AutoHideEdges(Native.Rect monitor)
    {
        var edges = Edges.None;
        try
        {
            // ABE_LEFT 0, ABE_TOP 1, ABE_RIGHT 2, ABE_BOTTOM 3.
            for (uint edge = 0; edge < 4; edge++)
            {
                var data = new Native.AppBarData { Size = Marshal.SizeOf<Native.AppBarData>(), Edge = edge, Rect = monitor };
                if (Native.SHAppBarMessage(Native.ABM_GETAUTOHIDEBAREX, ref data) != IntPtr.Zero) edges |= (Edges)(1 << (int)edge);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { /* no shell: nothing to reveal */ }
        return edges;
    }

    [SupportedOSPlatform("windows")]
    static class Native
    {
        internal const uint ABM_GETAUTOHIDEBAREX = 0x0000000b;

        [StructLayout(LayoutKind.Sequential)]
        internal struct AppBarData { public int Size; public IntPtr Hwnd; public uint CallbackMessage; public uint Edge; public Rect Rect; public IntPtr LParam; }

        [DllImport("shell32.dll")] internal static extern IntPtr SHAppBarMessage(uint message, ref AppBarData data);

        internal const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }

        [DllImport("user32.dll")] internal static extern IntPtr MonitorFromRect(ref Rect rect, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsZoomed(IntPtr hwnd);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsIconic(IntPtr hwnd);
    }
}
