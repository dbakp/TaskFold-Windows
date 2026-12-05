using System.Text;

namespace Taskfold.Core;

/// <summary>Inline formatting carried by a <see cref="NoteSpan"/>.</summary>
[Flags]
public enum NoteSpanStyle
{
    /// <summary>Plain text.</summary>
    None = 0,
    /// <summary>Strong emphasis (<c>**x**</c>).</summary>
    Bold = 1,
    /// <summary>Emphasis (<c>_x_</c> or <c>*x*</c>).</summary>
    Italic = 2,
    /// <summary>Strikethrough (<c>~~x~~</c>).</summary>
    Strikethrough = 4,
    /// <summary>Code span.</summary>
    Code = 8,
}

/// <summary>
/// A run of visible text with uniform formatting. <see cref="SourceStart"/> and
/// <see cref="SourceLength"/> are UTF-16 offsets into the exact string given to
/// <see cref="NoteMarkup.Inline"/> and cover the source characters that produced the run
/// (escapes and, for code spans, the backticks included; the surrounding markers excluded).
/// </summary>
/// <param name="Text">Visible text.</param>
/// <param name="Style">Bold/italic/strikethrough/code flags.</param>
/// <param name="Link">Safe http(s) destination, or null.</param>
/// <param name="SourceStart">UTF-16 start offset in the inline source.</param>
/// <param name="SourceLength">UTF-16 length in the inline source.</param>
public sealed record NoteSpan(string Text, NoteSpanStyle Style, string? Link, int SourceStart, int SourceLength);

/// <summary>The rendered form of one inline string: ordered spans whose texts concatenate to <see cref="Text"/>.</summary>
public sealed class NoteInline : IEquatable<NoteInline>
{
    /// <summary>Creates an inline result from spans.</summary>
    public NoteInline(IReadOnlyList<NoteSpan> spans)
    {
        Spans = spans;
        Text = string.Concat(spans.Select(s => s.Text));
    }

    /// <summary>Spans in reading order.</summary>
    public IReadOnlyList<NoteSpan> Spans { get; }

    /// <summary>Visible text without markers (Swift <c>String(value.characters)</c>).</summary>
    public string Text { get; }

    /// <inheritdoc/>
    public bool Equals(NoteInline? other) => other is not null && Spans.SequenceEqual(other.Spans);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as NoteInline);

    /// <inheritdoc/>
    public override int GetHashCode() => Text.GetHashCode();
}

/// <summary>
/// A small CommonMark-style inline parser covering what the Mac app relies on from Foundation's
/// inline Markdown: backslash escapes, code spans, links, emphasis (<c>*</c>, <c>_</c>), strong and
/// <c>~~</c> strikethrough, using the CommonMark delimiter-run rules (so <c>snake_case_name</c> stays literal).
/// </summary>
internal static class NoteInlineParser
{
    sealed class Bail : Exception { }

    sealed class Node
    {
        public bool IsDelim;
        public string Text = "";
        public int Start, End;
        public NoteSpanStyle Style;
        public string? Link;
        public char Ch;
        public int Count, Orig;
        public bool CanOpen, CanClose, Dead;
    }

    /// <summary>Returns spans, or null when the text must stay literal.</summary>
    public static List<NoteSpan>? Parse(string s)
    {
        try
        {
            var nodes = ParseRange(s, 0, s.Length, null);
            return Flatten(nodes);
        }
        catch (Bail) { return null; }
    }

    static bool IsAsciiPunct(char c) => c < 128 && (char.IsPunctuation(c) || char.IsSymbol(c));
    static bool IsWs(char c) => char.IsWhiteSpace(c);
    static bool IsPunct(char c) => char.IsPunctuation(c) || char.IsSymbol(c);

    static List<Node> ParseRange(string s, int from, int to, string? link)
    {
        var nodes = new List<Node>();
        void AddText(string text, int start, int end, NoteSpanStyle style = NoteSpanStyle.None)
            => nodes.Add(new Node { Text = text, Start = start, End = end, Style = style, Link = link });
        int i = from;
        while (i < to)
        {
            char c = s[i];
            if (c == '\\')
            {
                if (i + 1 < to && IsAsciiPunct(s[i + 1])) { AddText(s[i + 1].ToString(), i, i + 2); i += 2; }
                else { AddText("\\", i, i + 1); i++; }
            }
            else if (c == '`')
            {
                int n = 1; while (i + n < to && s[i + n] == '`') n++;
                int j = i + n, found = -1;
                while (j < to)
                {
                    if (s[j] == '`')
                    {
                        int m = 1; while (j + m < to && s[j + m] == '`') m++;
                        if (m == n) { found = j; break; }
                        j += m;
                    }
                    else j++;
                }
                if (found < 0) { AddText(new string('`', n), i, i + n); i += n; }
                else
                {
                    var content = s.Substring(i + n, found - i - n);
                    if (content.Length >= 2 && content[0] == ' ' && content[^1] == ' ' && content.Any(ch => ch != ' '))
                        content = content.Substring(1, content.Length - 2);
                    AddText(content, i, found + n, NoteSpanStyle.Code);
                    i = found + n;
                }
            }
            else if (c == '[')
            {
                int close = FindClose(s, i, to);
                if (close > 0 && close + 1 < to && s[close + 1] == '(')
                {
                    int d = s.IndexOf(')', close + 2);
                    if (d >= 0 && d < to)
                    {
                        var dest = s.Substring(close + 2, d - close - 2);
                        var url = NoteMarkup.SafeUrl(dest) ?? throw new Bail();
                        nodes.AddRange(Resolve(ParseRange(s, i + 1, close, url)));
                        i = d + 1;
                        continue;
                    }
                }
                AddText("[", i, i + 1); i++;
            }
            else if (c == '*' || c == '_' || c == '~')
            {
                int n = 1; while (i + n < to && s[i + n] == c) n++;
                char before = i == 0 ? ' ' : s[i - 1];
                char after = i + n >= s.Length ? ' ' : s[i + n];
                bool left = !IsWs(after) && (!IsPunct(after) || IsWs(before) || IsPunct(before));
                bool right = !IsWs(before) && (!IsPunct(before) || IsWs(after) || IsPunct(after));
                bool open, closeOk;
                if (c == '_') { open = left && (!right || IsPunct(before)); closeOk = right && (!left || IsPunct(after)); }
                else { open = left; closeOk = right; }
                if (c == '~' && n != 2) { open = false; closeOk = false; }
                nodes.Add(new Node { IsDelim = true, Ch = c, Count = n, Orig = n, CanOpen = open, CanClose = closeOk, Start = i, End = i + n, Link = link });
                i += n;
            }
            else
            {
                int j = i + 1;
                while (j < to && s[j] != '\\' && s[j] != '`' && s[j] != '[' && s[j] != '*' && s[j] != '_' && s[j] != '~') j++;
                AddText(s.Substring(i, j - i), i, j);
                i = j;
            }
        }
        return nodes;
    }

    static int FindClose(string s, int open, int to)
    {
        int depth = 0;
        for (int i = open; i < to; i++)
        {
            char c = s[i];
            if (c == '\\') { i++; continue; }
            if (c == '`')
            {
                int n = 1; while (i + n < to && s[i + n] == '`') n++;
                int j = i + n; bool found = false;
                while (j < to)
                {
                    if (s[j] == '`')
                    {
                        int m = 1; while (j + m < to && s[j + m] == '`') m++;
                        if (m == n) { found = true; j += m; break; }
                        j += m;
                    }
                    else j++;
                }
                i = found ? j - 1 : i + n - 1;
                continue;
            }
            if (c == '[') depth++;
            else if (c == ']') { depth--; if (depth == 0) return i; }
        }
        return -1;
    }

    /// <summary>Applies the CommonMark emphasis algorithm to a node list and turns leftover delimiters into text.</summary>
    static List<Node> Resolve(List<Node> nodes)
    {
        for (int closer = 0; closer < nodes.Count; closer++)
        {
            var cn = nodes[closer];
            if (!cn.IsDelim || !cn.CanClose || cn.Count == 0 || cn.Dead) continue;
            while (cn.Count > 0)
            {
                int opener = -1;
                for (int j = closer - 1; j >= 0; j--)
                {
                    var on = nodes[j];
                    if (!on.IsDelim || on.Dead || on.Count == 0 || on.Ch != cn.Ch || !on.CanOpen) continue;
                    if (cn.Ch != '~' && (on.CanClose || cn.CanOpen) && (on.Orig + cn.Orig) % 3 == 0 && !(on.Orig % 3 == 0 && cn.Orig % 3 == 0)) continue;
                    if (cn.Ch == '~' && (on.Count < 2 || cn.Count < 2)) continue;
                    opener = j; break;
                }
                if (opener < 0) break;
                var o = nodes[opener];
                int use = cn.Ch == '~' ? 2 : (o.Count >= 2 && cn.Count >= 2 ? 2 : 1);
                var style = cn.Ch == '~' ? NoteSpanStyle.Strikethrough : use == 2 ? NoteSpanStyle.Bold : NoteSpanStyle.Italic;
                for (int k = opener + 1; k < closer; k++)
                {
                    nodes[k].Style |= style;
                    if (nodes[k].IsDelim) nodes[k].Dead = true;
                }
                o.Count -= use; cn.Count -= use; cn.Start += use;
            }
        }
        foreach (var n in nodes)
            if (n.IsDelim) { n.Text = new string(n.Ch, n.Count); n.End = n.Start + n.Count; n.IsDelim = false; }
        return nodes;
    }

    static List<NoteSpan> Flatten(List<Node> nodes)
    {
        var all = Resolve(nodes);
        var spans = new List<(StringBuilder Text, NoteSpanStyle Style, string? Link, int Start, int End)>();
        foreach (var n in all)
        {
            if (n.Text.Length == 0) continue;
            if (spans.Count > 0)
            {
                var last = spans[^1];
                if (last.Style == n.Style && last.Link == n.Link && last.End == n.Start)
                {
                    last.Text.Append(n.Text);
                    spans[^1] = (last.Text, last.Style, last.Link, last.Start, n.End);
                    continue;
                }
            }
            spans.Add((new StringBuilder(n.Text), n.Style, n.Link, n.Start, n.End));
        }
        return spans.Select(x => new NoteSpan(x.Text.ToString(), x.Style, x.Link, x.Start, x.End - x.Start)).ToList();
    }
}
