using System.Text;

namespace Taskfold.Core;

/// <summary>Initials and avatar tint of a person (Mac <c>ProfileInitials</c>): letters or digits only, never emoji or punctuation.</summary>
public static class ProfileInitials
{
    /// <summary>Up to two initials for a display name, falling back to the email's local part; empty when nothing usable.</summary>
    public static string Make(string name, string email = "")
    {
        name ??= ""; email ??= "";
        var fromName = name.Contains('@') ? "" : FromText(name);
        if (fromName.Length > 0) return fromName;
        var source = email.Length > 0 ? email : name;
        var at = source.IndexOf('@');
        var local = at >= 0 ? source[..at] : source;
        var plus = local.IndexOf('+');
        if (plus >= 0) local = local[..plus];
        return FromText(local);
    }

    static string FromText(string text)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        void Flush() { if (current.Length > 0) { words.Add(current.ToString()); current.Clear(); } }
        var first = true;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune)) { Flush(); first = true; continue; }
            if (first) { current.Append(rune.ToString()); first = false; }
        }
        Flush();
        return words.Count switch
        {
            0 => "",
            1 => words[0].ToUpperInvariant(),
            _ => (words[0] + words[^1]).ToUpperInvariant(),
        };
    }

    /// <summary>FNV-1a 32-bit over the lowercased UTF-8 seed, modulo <paramref name="count"/> (at least 1). Stable across runs and platforms.</summary>
    public static int Bucket(string seed, int count)
    {
        uint hash = 2166136261;
        foreach (var b in Encoding.UTF8.GetBytes((seed ?? "").ToLowerInvariant())) { hash ^= b; hash *= 16777619; }
        return (int)(hash % (uint)Math.Max(count, 1));
    }
}
