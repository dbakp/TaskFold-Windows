using System;
using Avalonia.Controls;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>Outcome of registering the global shortcut.</summary>
public enum HotKeyStatus
{
    /// <summary>Registered with Windows.</summary>
    Registered,
    /// <summary>No shortcut requested (cleared); nothing is registered.</summary>
    Cleared,
    /// <summary>Not on Windows; global shortcuts are unavailable.</summary>
    Unsupported,
    /// <summary>No window is attached yet, so there is no HWND to bind to.</summary>
    NoWindow,
    /// <summary>The shortcut fails validation (see <see cref="QuickAddShortcut.Problem"/>).</summary>
    Invalid,
    /// <summary>Another application already owns this chord (ERROR_HOTKEY_ALREADY_REGISTERED).</summary>
    InUse,
    /// <summary>Windows refused for another reason.</summary>
    Failed,
}

/// <summary>Result of <see cref="GlobalHotKey.Register"/>.</summary>
/// <param name="Status">What happened.</param>
/// <param name="Win32Error">GetLastError for <see cref="HotKeyStatus.InUse"/> / <see cref="HotKeyStatus.Failed"/>, else 0.</param>
/// <param name="Message">User-facing explanation (empty on success).</param>
public readonly record struct HotKeyResult(HotKeyStatus Status, int Win32Error, string Message)
{
    /// <summary>True when the state is what the caller asked for (registered, or cleared on request).</summary>
    public bool Success => Status is HotKeyStatus.Registered or HotKeyStatus.Cleared;
}

/// <summary>
/// System-wide hotkey via RegisterHotKey on the main window's HWND, with a WndProc hook for WM_HOTKEY.
/// All members must be used on the UI thread (RegisterHotKey binds the hotkey to the window's thread).
/// A harmless no-op on non-Windows hosts.
/// </summary>
public sealed class GlobalHotKey : IDisposable
{
    private const int HotKeyId = 0x7A51; // application-defined, must be in 0x0000..0xBFFF
    private TopLevel? window;
    private IntPtr hwnd;
    private Win32Properties.CustomWndProcHookCallback? hook; // field keeps the delegate alive
    private bool registered;

    /// <summary>Raised on the UI thread when the shortcut is pressed (auto-repeat is suppressed).</summary>
    public event Action? Pressed;

    /// <summary>The shortcut asked for last (null when cleared).</summary>
    public QuickAddShortcut? Current { get; private set; }

    /// <summary>The result of the last <see cref="Register"/> call.</summary>
    public HotKeyResult LastResult { get; private set; } = new(HotKeyStatus.Cleared, 0, "");

    /// <summary>
    /// Binds to a window: installs the WM_HOTKEY hook and remembers its HWND. Call once the window exists (its
    /// constructor is enough; it need not be shown). If a shortcut was requested earlier it is registered now.
    /// Returns false off Windows or when the window has no native handle.
    /// </summary>
    public bool Attach(TopLevel topLevel)
    {
        if (!OperatingSystem.IsWindows()) return false;
        Detach();
        var handle = topLevel.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero) return false;
        window = topLevel;
        hwnd = handle;
        hook = WndProc;
        Win32Properties.AddWndProcHookCallback(topLevel, hook);
        if (Current is { } wanted) LastResult = RegisterCore(wanted);
        return true;
    }

    /// <summary>Unregisters the hotkey and removes the hook. Safe to call repeatedly.</summary>
    public void Detach()
    {
        if (!OperatingSystem.IsWindows()) return;
        Unregister();
        if (window is not null && hook is not null) Win32Properties.RemoveWndProcHookCallback(window, hook);
        window = null; hook = null; hwnd = IntPtr.Zero;
    }

    /// <summary>
    /// Registers <paramref name="shortcut"/> (replacing any earlier one); null clears it. Call again whenever the
    /// setting changes. The request is remembered, so a later <see cref="Attach"/> applies it.
    /// </summary>
    public HotKeyResult Register(QuickAddShortcut? shortcut)
    {
        Current = shortcut;
        if (!OperatingSystem.IsWindows())
            return LastResult = new HotKeyResult(HotKeyStatus.Unsupported, 0, "Global shortcuts are only available on Windows.");
        return LastResult = RegisterCore(shortcut);
    }

    private HotKeyResult RegisterCore(QuickAddShortcut? shortcut)
    {
        if (!OperatingSystem.IsWindows()) return new HotKeyResult(HotKeyStatus.Unsupported, 0, "Global shortcuts are only available on Windows.");
        Unregister();
        if (shortcut is not { } s) return new HotKeyResult(HotKeyStatus.Cleared, 0, "");
        if (hwnd == IntPtr.Zero) return new HotKeyResult(HotKeyStatus.NoWindow, 0, "The shortcut will be registered as soon as the main window exists.");
        if (s.Problem is { } problem) return new HotKeyResult(HotKeyStatus.Invalid, 0, problem.Message);

        if (Win32.RegisterHotKey(hwnd, HotKeyId, (uint)s.Modifiers | Win32.MOD_NOREPEAT, s.Key))
        {
            registered = true;
            return new HotKeyResult(HotKeyStatus.Registered, 0, "");
        }
        var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        return error == Win32.ERROR_HOTKEY_ALREADY_REGISTERED
            ? new HotKeyResult(HotKeyStatus.InUse, error, $"{s.DisplayString} is already used by another app. Choose a different shortcut.")
            : new HotKeyResult(HotKeyStatus.Failed, error, $"Windows could not register {s.DisplayString} (error {error}).");
    }

    private void Unregister()
    {
        if (!OperatingSystem.IsWindows() || !registered) return;
        Win32.UnregisterHotKey(hwnd, HotKeyId);
        registered = false;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (OperatingSystem.IsWindows() && msg == Win32.WM_HOTKEY && wParam.ToInt64() == HotKeyId)
        {
            handled = true;
            Pressed?.Invoke();
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    /// <inheritdoc />
    public void Dispose() => Detach();
}
