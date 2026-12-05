using System.Globalization;
using System.Text;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Taskfold.Core.Tests")]

namespace Taskfold.Core;

/// <summary>
/// Text helpers shared by the note markup port. Swift compares and counts <c>Character</c>
/// values (extended grapheme clusters), so a space followed by a combining mark is not a space.
/// These helpers reproduce that with <see cref="StringInfo"/> text elements.
/// </summary>
internal static class NoteText
{
    /// <summary>Splits into grapheme clusters (Swift <c>Character</c>s).</summary>
    public static List<string> Elements(string s)
    {
        var list = new List<string>(s.Length);
        bool simple = true;
        foreach (var c in s) if (c >= 0x300) { simple = false; break; }
        if (simple)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\r' && i + 1 < s.Length && s[i + 1] == '\n') { list.Add("\r\n"); i++; }
                else list.Add(s[i].ToString());
            }
            return list;
        }
        var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext()) list.Add((string)e.Current);
        return list;
    }

    public static int CountElements(string s) => Elements(s).Count;

    public static string Join(List<string> e, int from, int count = -1)
    {
        var sb = new StringBuilder();
        int end = count < 0 ? e.Count : Math.Min(e.Count, from + count);
        for (int i = from; i < end; i++) sb.Append(e[i]);
        return sb.ToString();
    }

    /// <summary>True when <paramref name="k"/> (a UTF-16 offset) lies on a grapheme boundary of <paramref name="s"/>.</summary>
    public static bool IsBoundary(string s, int k)
    {
        if (k == 0 || k == s.Length) return true;
        if (k < 0 || k > s.Length) return false;
        return Array.BinarySearch(StringInfo.ParseCombiningCharacters(s), k) >= 0;
    }

    /// <summary>Swift <c>hasPrefix</c>: ordinal match that also ends on a grapheme boundary.</summary>
    public static bool HasPrefixG(string s, string p) => s.StartsWith(p, StringComparison.Ordinal) && IsBoundary(s, p.Length);

    /// <summary>Swift <c>hasSuffix</c>: ordinal match that also starts on a grapheme boundary.</summary>
    public static bool HasSuffixG(string s, string p) => s.EndsWith(p, StringComparison.Ordinal) && IsBoundary(s, s.Length - p.Length);

    public static int Utf8(string s) => Encoding.UTF8.GetByteCount(s);

    /// <summary>Foundation <c>CharacterSet.whitespacesAndNewlines</c>.</summary>
    public static bool IsWhitespaceOrNewline(char c)
    {
        if (c == '\t' || (c >= '\n' && c <= '\r') || c == '\u0085') return true;
        var cat = char.GetUnicodeCategory(c);
        return cat is UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
    }

    /// <summary>Foundation <c>CharacterSet.whitespaces</c> (Zs and tab).</summary>
    public static bool IsInlineWhitespace(char c) => c == '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;

    public static string Trim(string s, Func<char, bool> isWhitespace)
    {
        int lo = 0, hi = s.Length;
        while (lo < hi && isWhitespace(s[lo])) lo++;
        while (hi > lo && isWhitespace(s[hi - 1])) hi--;
        return s.Substring(lo, hi - lo);
    }

    /// <summary>Foundation <c>trimmingCharacters(in: .whitespacesAndNewlines)</c>.</summary>
    public static string TrimWhitespaceAndNewlines(string s) => Trim(s, IsWhitespaceOrNewline);

    /// <summary>Swift <c>Character.isWhitespace</c>: the first scalar has the White_Space property.</summary>
    public static bool ElementIsWhitespace(string element) => element.Length > 0 && (char.IsWhiteSpace(element[0]) || element[0] == '\u0085');
}
