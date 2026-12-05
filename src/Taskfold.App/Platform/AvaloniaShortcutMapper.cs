using Avalonia.Input;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>Maps Avalonia key events to the Avalonia-independent <see cref="QuickAddShortcut"/> (for the shortcut recorder in Settings).</summary>
public static class AvaloniaShortcutMapper
{
    /// <summary>
    /// Builds a shortcut from a recorded key press. Returns false while only a modifier key is down (keep waiting) or
    /// when the key has no Windows virtual-key equivalent. Validity is separate: check <see cref="QuickAddShortcut.Problem"/>.
    /// </summary>
    public static bool TryFromKeyEvent(Key key, KeyModifiers modifiers, out QuickAddShortcut shortcut)
    {
        shortcut = default;
        var vk = ToVirtualKey(key);
        if (vk == 0 || VirtualKey.IsModifier(vk)) return false;
        shortcut = new QuickAddShortcut(vk, ToModifiers(modifiers));
        return true;
    }

    /// <summary>Avalonia modifiers to shortcut modifiers (Meta is the Windows key).</summary>
    public static ShortcutModifiers ToModifiers(KeyModifiers modifiers)
    {
        var result = ShortcutModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Control)) result |= ShortcutModifiers.Ctrl;
        if (modifiers.HasFlag(KeyModifiers.Alt)) result |= ShortcutModifiers.Alt;
        if (modifiers.HasFlag(KeyModifiers.Shift)) result |= ShortcutModifiers.Shift;
        if (modifiers.HasFlag(KeyModifiers.Meta)) result |= ShortcutModifiers.Win;
        return result;
    }

    /// <summary>Avalonia key to Win32 virtual-key code; 0 when unsupported.</summary>
    public static uint ToVirtualKey(Key key)
    {
        if (key is >= Key.A and <= Key.Z) return 0x41 + (uint)(key - Key.A);
        if (key is >= Key.D0 and <= Key.D9) return 0x30 + (uint)(key - Key.D0);
        if (key is >= Key.NumPad0 and <= Key.NumPad9) return VirtualKey.NumPad0 + (uint)(key - Key.NumPad0);
        if (key is >= Key.F1 and <= Key.F24) return VirtualKey.F1 + (uint)(key - Key.F1);
        return key switch
        {
            Key.Space => VirtualKey.Space,
            Key.Enter => VirtualKey.Return,
            Key.Tab => VirtualKey.Tab,
            Key.Back => VirtualKey.Back,
            Key.Escape => VirtualKey.Escape,
            Key.Delete => VirtualKey.Delete,
            Key.Insert => VirtualKey.Insert,
            Key.Home => VirtualKey.Home,
            Key.End => VirtualKey.End,
            Key.PageUp => VirtualKey.PageUp,
            Key.PageDown => VirtualKey.PageDown,
            Key.Left => VirtualKey.Left,
            Key.Right => VirtualKey.Right,
            Key.Up => VirtualKey.Up,
            Key.Down => VirtualKey.Down,
            Key.Pause => VirtualKey.Pause,
            Key.PrintScreen => VirtualKey.PrintScreen,
            Key.Oem1 => VirtualKey.Oem1,
            Key.OemPlus => VirtualKey.OemPlus,
            Key.OemComma => VirtualKey.OemComma,
            Key.OemMinus => VirtualKey.OemMinus,
            Key.OemPeriod => VirtualKey.OemPeriod,
            Key.Oem2 => VirtualKey.Oem2,
            Key.Oem3 => VirtualKey.Oem3,
            Key.Oem4 => VirtualKey.Oem4,
            Key.Oem5 => VirtualKey.Oem5,
            Key.Oem6 => VirtualKey.Oem6,
            Key.Oem7 => VirtualKey.Oem7,
            Key.LWin => VirtualKey.LWin,
            Key.RWin => VirtualKey.RWin,
            Key.LeftShift or Key.RightShift => VirtualKey.Shift,
            Key.LeftCtrl or Key.RightCtrl => VirtualKey.Control,
            Key.LeftAlt or Key.RightAlt => VirtualKey.Menu,
            _ => 0,
        };
    }
}
