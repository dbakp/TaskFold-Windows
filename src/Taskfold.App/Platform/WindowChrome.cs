using System;
using Avalonia.Controls;

namespace Taskfold.App.Platform;

/// <summary>Window backdrop material (Windows 11 22H2+).</summary>
public enum WindowBackdrop
{
    /// <summary>System default (opaque).</summary>
    Auto,
    /// <summary>No backdrop material.</summary>
    None,
    /// <summary>Mica (DWMSBT_MAINWINDOW).</summary>
    Mica,
    /// <summary>Acrylic (DWMSBT_TRANSIENTWINDOW).</summary>
    Acrylic,
    /// <summary>Mica Alt (DWMSBT_TABBEDWINDOW).</summary>
    MicaAlt,
}

/// <summary>Win32 window helpers (title bar theme, backdrop, quick-add window styling, reliable foreground). No-ops off Windows.</summary>
public static class WindowChrome
{
    private static IntPtr Hwnd(TopLevel w) => w.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

    /// <summary>
    /// Switches the native title bar between light and dark (DWMWA_USE_IMMERSIVE_DARK_MODE = 20; falls back to the
    /// pre-20H1 value 19). Call after the window is created and again when the theme changes.
    /// </summary>
    public static bool SetDarkTitleBar(Window window, bool dark)
    {
        if (!OperatingSystem.IsWindows() || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return false;
        var hwnd = Hwnd(window);
        if (hwnd == IntPtr.Zero) return false;
        var value = dark ? 1 : 0;
        if (Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int)) == 0) return true;
        // UNVERIFIED-ON-WINDOWS: attribute 19 is the undocumented pre-20H1 id.
        return Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref value, sizeof(int)) == 0;
    }

    /// <summary>
    /// Applies a backdrop material with DWMWA_SYSTEMBACKDROP_TYPE = 38 (Windows 11 build 22621+, otherwise returns false).
    /// For the material to show through the client area the window also needs a transparent background; Avalonia's
    /// <c>TransparencyLevelHint</c> (Mica) is the usual way, this helper covers windows that cannot use it.
    /// </summary>
    public static bool SetBackdrop(Window window, WindowBackdrop backdrop)
    {
        if (!OperatingSystem.IsWindows() || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) return false;
        var hwnd = Hwnd(window);
        if (hwnd == IntPtr.Zero) return false;
        var value = backdrop switch { WindowBackdrop.None => 1, WindowBackdrop.Mica => 2, WindowBackdrop.Acrylic => 3, WindowBackdrop.MicaAlt => 4, _ => 0 };
        return Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref value, sizeof(int)) == 0;
    }

    /// <summary>
    /// Makes a quick-add window topmost and a tool window (no taskbar button, not in Alt+Tab). It stays activatable so
    /// the user can type into it. Call after the window is created, before or after showing it.
    /// </summary>
    /// <summary>Asks Windows 11 to round the corners of a borderless window. No effect (false) before Windows 11 or off Windows.</summary>
    public static bool RoundCorners(Window window)
    {
        if (!OperatingSystem.IsWindows() || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return false;
        var hwnd = Hwnd(window);
        if (hwnd == IntPtr.Zero) return false;
        var value = Win32.DWMWCP_ROUND;
        return Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref value, sizeof(int)) == 0;
    }

    public static bool MakeQuickAddWindow(Window window)
    {
        window.Topmost = true;
        window.ShowInTaskbar = false;
        if (!OperatingSystem.IsWindows()) return false;
        var hwnd = Hwnd(window);
        if (hwnd == IntPtr.Zero) return false;
        var style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        style = (style | Win32.WS_EX_TOOLWINDOW) & ~Win32.WS_EX_APPWINDOW;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(style));
        // SWP_FRAMECHANGED makes Windows re-read the extended style.
        return Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
    }

    /// <summary>
    /// Called in the second process just before it exits: lets any process take the foreground, so the first instance's
    /// <see cref="BringToForeground"/> is not blocked by foreground-lock rules.
    /// </summary>
    public static void AllowAnyProcessToSetForeground()
    {
        if (OperatingSystem.IsWindows()) Win32.AllowSetForegroundWindow(Win32.ASFW_ANY);
    }

    /// <summary>
    /// Shows, restores and activates a window even when Windows' foreground lock would normally only flash the taskbar
    /// button: attaches to the foreground thread's input queue, then SetForegroundWindow. Off Windows it just Activate()s.
    /// </summary>
    public static void BringToForeground(Window window)
    {
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        if (!OperatingSystem.IsWindows()) return;

        var hwnd = Hwnd(window);
        if (hwnd == IntPtr.Zero) return;
        if (Win32.IsIconic(hwnd)) Win32.ShowWindow(hwnd, Win32.SW_RESTORE);

        var foreground = Win32.GetForegroundWindow();
        var foregroundThread = foreground == IntPtr.Zero ? 0 : Win32.GetWindowThreadProcessId(foreground, out _);
        var thisThread = Win32.GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != thisThread && Win32.AttachThreadInput(thisThread, foregroundThread, true);
        try
        {
            Win32.BringWindowToTop(hwnd);
            if (!Win32.SetForegroundWindow(hwnd))
            {
                // UNVERIFIED-ON-WINDOWS: the topmost toggle is a commonly used last resort when SetForegroundWindow is refused.
                Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_SHOWWINDOW);
                Win32.SetWindowPos(hwnd, Win32.HWND_NOTOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_SHOWWINDOW);
            }
        }
        finally
        {
            if (attached) Win32.AttachThreadInput(thisThread, foregroundThread, false);
        }
    }
}
