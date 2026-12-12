using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>
/// Puts today's task count on the taskbar button as an overlay icon (<c>ITaskbarList3::SetOverlayIcon</c>, which works for an unpackaged app).
/// The Mac sets no Dock badge, so this is off by default (Settings ▸ Desktop). What the number is and how it reads are
/// <see cref="TaskbarBadge"/> (Core, unit tested); the disc is <see cref="BadgeImage"/>. Windows only: written against the documented
/// interface and compiled here, never run here (no visible app is run on this machine).
/// </summary>
public sealed class TaskbarBadgeController : IDisposable
{
    readonly AppHost _host;
    readonly Func<IntPtr> _window;
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(600) };
    string _shown = "";
    IntPtr _icon;

    public TaskbarBadgeController(AppHost host, Func<IntPtr> window)
    {
        _host = host; _window = window;
        _debounce.Tick += (_, _) => { _debounce.Stop(); Apply(); };
        host.DataChanged += Queue;
        host.AccountChanged += Queue;
        host.Settings.Changed += OnSetting;
    }

    void Queue() { if (!_debounce.IsEnabled) _debounce.Start(); }
    void OnSetting(string key) { if (key == TaskbarBadge.SettingKey) Dispatcher.UIThread.Post(() => Apply()); }

    /// <summary>Whether the setting is on.</summary>
    public static bool Enabled(AppSettings settings) => settings.Bool(TaskbarBadge.SettingKey, TaskbarBadge.OnByDefault);

    /// <summary>The count to show now: today's open tasks, 0 when the setting is off or nobody is signed in.</summary>
    public int CurrentCount()
        => Enabled(_host.Settings) && _host.Mode != AccountMode.SignedOut ? TaskbarBadge.Count(TrayData.Load(_host).Digest) : 0;

    /// <summary>Writes the overlay when it differs from what is shown. Call again after the window is shown (the button is recreated).</summary>
    public void Apply(bool force = false)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var count = CurrentCount();
            var text = TaskbarBadge.Text(count);
            if (!force && text == _shown) return;
            var hwnd = _window();
            if (hwnd == IntPtr.Zero) return;
            Set(hwnd, text, count);
            _shown = text;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException or NotSupportedException or EntryPointNotFoundException)
        {
            Debug.WriteLine("Taskbar badge unavailable: " + ex.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    void Set(IntPtr hwnd, string text, int count)
    {
        var list = (ITaskbarList3)new TaskbarList();
        list.HrInit();
        var previous = _icon;
        _icon = IntPtr.Zero;
        if (text.Length > 0)
        {
            var png = BadgeImage.Png(text);
            _icon = CreateIconFromResourceEx(png, (uint)png.Length, true, 0x00030000, BadgeImage.Size, BadgeImage.Size, 0);
        }
        list.SetOverlayIcon(hwnd, _icon, text.Length == 0 ? null : TaskbarBadge.Description(count));
        if (previous != IntPtr.Zero) DestroyIcon(previous);
    }

    public void Dispose()
    {
        _debounce.Stop();
        _host.DataChanged -= Queue;
        _host.AccountChanged -= Queue;
        _host.Settings.Changed -= OnSetting;
        if (OperatingSystem.IsWindows() && _icon != IntPtr.Zero) { try { DestroyIcon(_icon); } catch (Exception) { } _icon = IntPtr.Zero; }
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr CreateIconFromResourceEx(byte[] bits, uint size, [MarshalAs(UnmanagedType.Bool)] bool icon, uint version, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DestroyIcon(IntPtr icon);

    // ---- COM (shobjidl.h) ----

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")] class TaskbarList { }

    /// <summary>ITaskbarList3, with the ITaskbarList and ITaskbarList2 methods before it so the vtable lines up.</summary>
    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList3
    {
        // ITaskbarList
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        // ITaskbarList2
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        // ITaskbarList3
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, int flags);
        void RegisterTab(IntPtr hwndTab, IntPtr hwndMdi);
        void UnregisterTab(IntPtr hwndTab);
        void SetTabOrder(IntPtr hwndTab, IntPtr hwndInsertBefore);
        void SetTabActive(IntPtr hwndTab, IntPtr hwndMdi, uint reserved);
        void ThumbBarAddButtons(IntPtr hwnd, uint count, IntPtr buttons);
        void ThumbBarUpdateButtons(IntPtr hwnd, uint count, IntPtr buttons);
        void ThumbBarSetImageList(IntPtr hwnd, IntPtr imageList);
        void SetOverlayIcon(IntPtr hwnd, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
        void SetThumbnailTooltip(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string tip);
        void SetThumbnailClip(IntPtr hwnd, IntPtr clip);
    }
}
