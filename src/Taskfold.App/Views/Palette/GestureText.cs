using Avalonia.Input;

namespace Taskfold.App.Views.Palette;

/// <summary>Readable shortcut text ("Ctrl+,", "Ctrl+Shift+N") for menus, the command bar and the shortcut reference.</summary>
public static class GestureText
{
    public static string Of(KeyGesture? gesture)
    {
        if (gesture is null) return "";
        var key = gesture.Key switch
        {
            Key.OemComma => ",", Key.OemPeriod => ".", Key.OemQuestion => "/", Key.OemPlus => "+", Key.OemMinus => "-", Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]",
            Key.OemSemicolon => ";", Key.OemQuotes => "'", Key.OemTilde => "`", Key.OemPipe => "\\", Key.Back => "Backspace", Key.Return => "Enter",
            >= Key.D0 and <= Key.D9 => ((int)(gesture.Key - Key.D0)).ToString(), _ => gesture.Key.ToString(),
        };
        var parts = new System.Collections.Generic.List<string>();
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        parts.Add(key);
        return string.Join("+", parts);
    }
}
