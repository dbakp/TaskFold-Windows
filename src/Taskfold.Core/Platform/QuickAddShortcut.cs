using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Modifier keys of a global shortcut. The bit values equal the Win32 <c>MOD_*</c> flags for RegisterHotKey.</summary>
[Flags]
public enum ShortcutModifiers : uint
{
    /// <summary>No modifier.</summary>
    None = 0,
    /// <summary>Alt (MOD_ALT).</summary>
    Alt = 0x1,
    /// <summary>Ctrl (MOD_CONTROL).</summary>
    Ctrl = 0x2,
    /// <summary>Shift (MOD_SHIFT).</summary>
    Shift = 0x4,
    /// <summary>Windows key (MOD_WIN).</summary>
    Win = 0x8,
}

/// <summary>Win32 virtual-key codes the shortcut model needs (Avalonia independent).</summary>
public static class VirtualKey
{
    /// <summary>VK_BACK.</summary>
    public const uint Back = 0x08;
    /// <summary>VK_TAB.</summary>
    public const uint Tab = 0x09;
    /// <summary>VK_RETURN.</summary>
    public const uint Return = 0x0D;
    /// <summary>VK_SHIFT.</summary>
    public const uint Shift = 0x10;
    /// <summary>VK_CONTROL.</summary>
    public const uint Control = 0x11;
    /// <summary>VK_MENU (Alt).</summary>
    public const uint Menu = 0x12;
    /// <summary>VK_PAUSE.</summary>
    public const uint Pause = 0x13;
    /// <summary>VK_CAPITAL.</summary>
    public const uint CapsLock = 0x14;
    /// <summary>VK_ESCAPE.</summary>
    public const uint Escape = 0x1B;
    /// <summary>VK_SPACE.</summary>
    public const uint Space = 0x20;
    /// <summary>VK_PRIOR (Page Up).</summary>
    public const uint PageUp = 0x21;
    /// <summary>VK_NEXT (Page Down).</summary>
    public const uint PageDown = 0x22;
    /// <summary>VK_END.</summary>
    public const uint End = 0x23;
    /// <summary>VK_HOME.</summary>
    public const uint Home = 0x24;
    /// <summary>VK_LEFT.</summary>
    public const uint Left = 0x25;
    /// <summary>VK_UP.</summary>
    public const uint Up = 0x26;
    /// <summary>VK_RIGHT.</summary>
    public const uint Right = 0x27;
    /// <summary>VK_DOWN.</summary>
    public const uint Down = 0x28;
    /// <summary>VK_SNAPSHOT (Print Screen).</summary>
    public const uint PrintScreen = 0x2C;
    /// <summary>VK_INSERT.</summary>
    public const uint Insert = 0x2D;
    /// <summary>VK_DELETE.</summary>
    public const uint Delete = 0x2E;
    /// <summary>VK_LWIN.</summary>
    public const uint LWin = 0x5B;
    /// <summary>VK_RWIN.</summary>
    public const uint RWin = 0x5C;
    /// <summary>VK_NUMPAD0 (NumPad1..9 follow).</summary>
    public const uint NumPad0 = 0x60;
    /// <summary>VK_F1 (F2..F24 follow).</summary>
    public const uint F1 = 0x70;
    /// <summary>VK_F24.</summary>
    public const uint F24 = 0x87;
    /// <summary>VK_OEM_1 (;:).</summary>
    public const uint Oem1 = 0xBA;
    /// <summary>VK_OEM_PLUS (=+).</summary>
    public const uint OemPlus = 0xBB;
    /// <summary>VK_OEM_COMMA.</summary>
    public const uint OemComma = 0xBC;
    /// <summary>VK_OEM_MINUS.</summary>
    public const uint OemMinus = 0xBD;
    /// <summary>VK_OEM_PERIOD.</summary>
    public const uint OemPeriod = 0xBE;
    /// <summary>VK_OEM_2 (/?).</summary>
    public const uint Oem2 = 0xBF;
    /// <summary>VK_OEM_3 (`~).</summary>
    public const uint Oem3 = 0xC0;
    /// <summary>VK_OEM_4 ([{).</summary>
    public const uint Oem4 = 0xDB;
    /// <summary>VK_OEM_5 (\|).</summary>
    public const uint Oem5 = 0xDC;
    /// <summary>VK_OEM_6 (]}).</summary>
    public const uint Oem6 = 0xDD;
    /// <summary>VK_OEM_7 ('").</summary>
    public const uint Oem7 = 0xDE;

    /// <summary>True for F1..F24.</summary>
    public static bool IsFunctionKey(uint vk) => vk is >= F1 and <= F24;
    /// <summary>True for the modifier keys themselves (which cannot be the main key of a chord).</summary>
    public static bool IsModifier(uint vk) => vk is Shift or Control or Menu or LWin or RWin or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

    /// <summary>Display name of a virtual key ("Space", "A", "F5", "Num 3"); "Key 0x.." when unknown.</summary>
    public static string Name(uint vk)
    {
        if (vk is >= 0x41 and <= 0x5A) return ((char)vk).ToString();
        if (vk is >= 0x30 and <= 0x39) return ((char)vk).ToString();
        if (IsFunctionKey(vk)) return "F" + (vk - F1 + 1);
        if (vk is >= NumPad0 and <= NumPad0 + 9) return "Num " + (vk - NumPad0);
        return vk switch
        {
            Back => "Backspace", Tab => "Tab", Return => "Enter", Pause => "Pause", Escape => "Esc", Space => "Space",
            PageUp => "PageUp", PageDown => "PageDown", End => "End", Home => "Home",
            Left => "Left", Up => "Up", Right => "Right", Down => "Down",
            PrintScreen => "PrintScreen", Insert => "Insert", Delete => "Delete",
            Oem1 => ";", OemPlus => "=", OemComma => ",", OemMinus => "-", OemPeriod => ".", Oem2 => "/",
            Oem3 => "`", Oem4 => "[", Oem5 => "\\", Oem6 => "]", Oem7 => "'",
            _ => $"Key 0x{vk:X2}",
        };
    }

    /// <summary>True when <see cref="Name"/> knows the key (used to reject garbage from a corrupt settings file).</summary>
    public static bool IsKnown(uint vk) => !Name(vk).StartsWith("Key ", StringComparison.Ordinal);
}

/// <summary>Why a shortcut cannot be used.</summary>
public enum ShortcutProblemKind
{
    /// <summary>No modifier (or only Shift) and not an F-key: it would capture ordinary typing system-wide.</summary>
    NeedsModifier,
    /// <summary>Windows or another built-in feature owns the chord.</summary>
    Reserved,
    /// <summary>The main key is missing, a modifier key itself, or unknown.</summary>
    InvalidKey,
}

/// <summary>A reason a shortcut is rejected, with user-facing text.</summary>
/// <param name="Kind">Category.</param>
/// <param name="Owner">For <see cref="ShortcutProblemKind.Reserved"/>, who owns the chord ("Windows (Task Manager)").</param>
public sealed record ShortcutProblem(ShortcutProblemKind Kind, string? Owner = null)
{
    /// <summary>Text shown next to the shortcut recorder.</summary>
    public string Message => Kind switch
    {
        ShortcutProblemKind.NeedsModifier => "Include Ctrl, Alt or the Windows key (or use an F-key) so the shortcut does not interfere with typing.",
        ShortcutProblemKind.Reserved => $"{Owner} already uses this shortcut. Choose a different one.",
        _ => "Choose a key other than a modifier key.",
    };
}

/// <summary>
/// The global "Quick Add from anywhere" chord: a Win32 virtual-key code plus <see cref="ShortcutModifiers"/>.
/// Pure value type without UI so display, validation and persistence are unit tested.
/// </summary>
/// <param name="Key">Win32 virtual-key code of the main key.</param>
/// <param name="Modifiers">Modifier flags (masked to the four known bits).</param>
public readonly record struct QuickAddShortcut(uint Key, ShortcutModifiers Modifiers)
{
    private const ShortcutModifiers Mask = ShortcutModifiers.Alt | ShortcutModifiers.Ctrl | ShortcutModifiers.Shift | ShortcutModifiers.Win;

    /// <summary>Ctrl+Alt+Space.</summary>
    public static QuickAddShortcut Default { get; } = new(VirtualKey.Space, ShortcutModifiers.Ctrl | ShortcutModifiers.Alt);

    /// <summary>Modifiers restricted to the known bits.</summary>
    public ShortcutModifiers Modifiers { get; init; } = Modifiers & Mask;

    /// <summary>Windows order: Ctrl, Alt, Shift, Win, then the key. For example "Ctrl+Alt+Space".</summary>
    public string DisplayString
    {
        get
        {
            var parts = new List<string>(5);
            if (Modifiers.HasFlag(ShortcutModifiers.Ctrl)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(ShortcutModifiers.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(ShortcutModifiers.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(ShortcutModifiers.Win)) parts.Add("Win");
            parts.Add(VirtualKey.Name(Key));
            return string.Join('+', parts);
        }
    }

    /// <summary>Same value is the display string.</summary>
    public override string ToString() => DisplayString;

    private static QuickAddShortcut S(uint key, ShortcutModifiers m) => new(key, m);
    private const ShortcutModifiers A = ShortcutModifiers.Alt, C = ShortcutModifiers.Ctrl, Sh = ShortcutModifiers.Shift, W = ShortcutModifiers.Win;

    private static readonly (QuickAddShortcut Chord, string Owner)[] reserved = BuildReserved();

    private static (QuickAddShortcut, string)[] BuildReserved()
    {
        var list = new List<(QuickAddShortcut, string)>
        {
            (S(VirtualKey.Space, W), "Windows (input language switch)"),
            (S(VirtualKey.Space, W | Sh), "Windows (input language switch)"),
            (S(VirtualKey.Space, A), "Windows (window menu)"),
            (S(VirtualKey.Tab, A), "Windows (app switcher)"),
            (S(VirtualKey.Tab, A | Sh), "Windows (app switcher)"),
            (S(VirtualKey.Tab, C | A), "Windows (app switcher)"),
            (S(VirtualKey.Tab, W), "Windows (Task View)"),
            (S(VirtualKey.F1 + 3, A), "Windows (close window)"), // Alt+F4
            (S(VirtualKey.Delete, C | A), "Windows (security screen)"),
            (S(VirtualKey.Escape, C | Sh), "Windows (Task Manager)"),
            (S(VirtualKey.Escape, C), "Windows (Start menu)"),
            (S(VirtualKey.Escape, A), "Windows (window cycling)"),
            (S((uint)'L', W), "Windows (lock screen)"),
            (S((uint)'D', W), "Windows (show desktop)"),
            (S((uint)'E', W), "Windows (File Explorer)"),
            (S((uint)'R', W), "Windows (Run)"),
            (S((uint)'M', W), "Windows (minimize all)"),
            (S((uint)'I', W), "Windows (Settings)"),
            (S((uint)'A', W), "Windows (Quick Settings)"),
            (S((uint)'N', W), "Windows (notifications)"),
            (S((uint)'S', W), "Windows (Search)"),
            (S((uint)'Q', W), "Windows (Search)"),
            (S((uint)'V', W), "Windows (clipboard history)"),
            (S((uint)'X', W), "Windows (power user menu)"),
            (S((uint)'P', W), "Windows (project to a second screen)"),
            (S((uint)'K', W), "Windows (cast)"),
            (S((uint)'G', W), "Windows (Game Bar)"),
            (S((uint)'H', W), "Windows (voice typing)"),
            (S((uint)'W', W), "Windows (widgets)"),
            (S((uint)'S', W | Sh), "Windows (Snipping Tool)"),
            (S(VirtualKey.OemPeriod, W), "Windows (emoji panel)"),
            (S(VirtualKey.Oem1, W), "Windows (emoji panel)"),
            (S(VirtualKey.PrintScreen, ShortcutModifiers.None), "Windows (screenshot)"),
            (S(VirtualKey.PrintScreen, W), "Windows (screenshot)"),
            (S(VirtualKey.PrintScreen, A), "Windows (screenshot)"),
        };
        foreach (var arrow in new[] { VirtualKey.Left, VirtualKey.Right, VirtualKey.Up, VirtualKey.Down })
            list.Add((S(arrow, W), "Windows (window snapping)"));
        for (uint d = 0x31; d <= 0x39; d++) list.Add((S(d, W), "Windows (taskbar apps)"));
        foreach (var letter in "CVXZYA")
            list.Add((S(letter, C), "Windows (editing shortcuts)"));
        return list.ToArray();
    }

    private static QuickAddShortcut S(char c, ShortcutModifiers m) => new(c, m);

    /// <summary>Null when the chord can be registered. Shift alone (or no modifier) would capture plain typing system-wide.</summary>
    public ShortcutProblem? Problem
    {
        get
        {
            if (Key == 0 || Key > 0xFE || VirtualKey.IsModifier(Key) || !VirtualKey.IsKnown(Key))
                return new ShortcutProblem(ShortcutProblemKind.InvalidKey);
            var hasMain = (Modifiers & (ShortcutModifiers.Ctrl | ShortcutModifiers.Alt | ShortcutModifiers.Win)) != 0;
            // PrintScreen alone is reserved (below) rather than "needs modifier", so the owner is named.
            if (!hasMain && !VirtualKey.IsFunctionKey(Key) && Key != VirtualKey.PrintScreen)
                return new ShortcutProblem(ShortcutProblemKind.NeedsModifier);
            foreach (var (chord, owner) in reserved)
                if (chord.Key == Key && chord.Modifiers == Modifiers) return new ShortcutProblem(ShortcutProblemKind.Reserved, owner);
            return null;
        }
    }

    /// <summary>True when <see cref="Problem"/> is null.</summary>
    public bool IsValid => Problem is null;
}

/// <summary>Persistence shape for the shortcut: <c>{ "key": 32, "modifiers": 3 }</c> or <c>{ "cleared": true }</c>.</summary>
public static class QuickAddShortcutStore
{
    /// <summary>Settings key under which the app stores the shortcut inside settings.json.</summary>
    public const string SettingsKey = "quickAddShortcut";

    /// <summary>Serializes; null (the user cleared the shortcut) becomes <c>{ "cleared": true }</c> so it survives a relaunch.</summary>
    public static JsonObject ToJson(QuickAddShortcut? shortcut) => shortcut is { } s
        ? new JsonObject { ["key"] = (int)s.Key, ["modifiers"] = (int)s.Modifiers }
        : new JsonObject { ["cleared"] = true };

    /// <summary>Serializes to compact JSON text.</summary>
    public static string ToJsonString(QuickAddShortcut? shortcut) => ToJson(shortcut).ToJsonString();

    /// <summary>Reads a stored value: null when cleared, the default when missing or unreadable.</summary>
    public static QuickAddShortcut? FromJson(JsonNode? node)
    {
        if (node is not JsonObject obj) return QuickAddShortcut.Default;
        try
        {
            if (obj["cleared"] is JsonValue cleared && cleared.TryGetValue<bool>(out var isCleared) && isCleared) return null;
            if (obj["key"] is not JsonValue k || !k.TryGetValue<int>(out var key) || key is <= 0 or > 0xFE) return QuickAddShortcut.Default;
            if (obj["modifiers"] is not JsonValue m || !m.TryGetValue<int>(out var mods) || mods < 0) return QuickAddShortcut.Default;
            var shortcut = new QuickAddShortcut((uint)key, (ShortcutModifiers)(uint)mods);
            return VirtualKey.IsKnown(shortcut.Key) ? shortcut : QuickAddShortcut.Default;
        }
        catch (InvalidOperationException) { return QuickAddShortcut.Default; }
        catch (FormatException) { return QuickAddShortcut.Default; }
    }

    /// <summary>Reads JSON text; the default when the text is empty or not valid JSON.</summary>
    public static QuickAddShortcut? FromJsonString(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return QuickAddShortcut.Default;
        try { return FromJson(JsonNode.Parse(json)); }
        catch (JsonException) { return QuickAddShortcut.Default; }
    }
}
