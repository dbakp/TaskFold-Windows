using System.Globalization;

namespace Taskfold.Core;

/// <summary>
/// The accent colours the user picked beyond the eight presets (Settings ▸ Appearance ▸ Recent): a comma-separated list of
/// <c>#RRGGBB</c> in one setting, newest first, at most 24. A custom accent is stored as <c>custom:RRGGBB</c>.
/// </summary>
public static class SavedAccents
{
    /// <summary>Most colours kept.</summary>
    public const int Limit = 24;

    /// <summary>The colours in a stored value.</summary>
    public static List<string> Parse(string? stored)
        => (stored ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Normalize).OfType<string>().Distinct().Take(Limit).ToList();

    /// <summary>"#RRGGBB" (upper case) for "#abc", "aabbcc", "#AABBCC" and so on, or null when it is not a colour.</summary>
    public static string? Normalize(string? input)
    {
        var hex = (input ?? "").Trim().TrimStart('#');
        if (hex.Length == 3) hex = string.Concat(hex.Select(c => new string(c, 2)));
        if (hex.Length != 6 || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)) return null;
        return "#" + hex.ToUpperInvariant();
    }

    /// <summary>The stored value after adding a colour at the front (moved there if already present).</summary>
    public static string Adding(string? stored, string colour)
    {
        var value = Normalize(colour) ?? throw new ArgumentException("Not a colour.", nameof(colour));
        return string.Join(",", new[] { value }.Concat(Parse(stored).Where(c => c != value)).Take(Limit));
    }

    /// <summary>The stored value without a colour.</summary>
    public static string Removing(string? stored, string colour) => string.Join(",", Parse(stored).Where(c => c != Normalize(colour)));

    /// <summary>The accent setting for a custom colour: <c>custom:RRGGBB</c>.</summary>
    public static string AccentFor(string colour) => "custom:" + (Normalize(colour) ?? "#000000")[1..];
}
