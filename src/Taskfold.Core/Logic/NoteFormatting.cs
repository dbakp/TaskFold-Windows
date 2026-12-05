using System.Globalization;
using System.Text;

namespace Taskfold.Core;

/// <summary>A UTF-16 selection (Swift <c>NSRange</c>). <see cref="NotFound"/> is the invalid location sentinel.</summary>
public readonly record struct NoteRange(int Location, int Length)
{
    /// <summary>Equivalent of <c>NSNotFound</c>.</summary>
    public const int NotFound = int.MaxValue;
}

/// <summary>Result of a formatting command: the new text and the selection to restore.</summary>
public readonly record struct NoteEdit(string Text, NoteRange Selection);

/// <summary>Formatting commands of the note editor.</summary>
public enum NoteStyle { Bold, Italic, Strikethrough, Code, Heading, Bullet, Numbered, Quote, Link }

/// <summary>Paragraph styles of the note editor.</summary>
public enum NoteParagraphStyle
{
    /// <summary>Plain body text.</summary>
    Body,
    /// <summary>Heading level 1.</summary>
    Heading1,
    /// <summary>Heading level 2.</summary>
    Heading2,
    /// <summary>Heading level 3.</summary>
    Heading3,
}

/// <summary>Titles and levels of <see cref="NoteParagraphStyle"/>.</summary>
public static class NoteParagraphStyles
{
    /// <summary>Menu title.</summary>
    public static string Title(this NoteParagraphStyle s) => s switch { NoteParagraphStyle.Body => "Body", NoteParagraphStyle.Heading1 => "Heading 1", NoteParagraphStyle.Heading2 => "Heading 2", _ => "Heading 3" };
    /// <summary>Heading level, or null for body.</summary>
    public static int? Level(this NoteParagraphStyle s) => s switch { NoteParagraphStyle.Heading1 => 1, NoteParagraphStyle.Heading2 => 2, NoteParagraphStyle.Heading3 => 3, _ => null };
}

/// <summary>
/// Selection-based edits are pure text transformations; callers decide when to save. Selections are UTF-16
/// ranges that must start and end on grapheme boundaries. Port of Swift <c>NoteFormatting</c>.
/// </summary>
public static class NoteFormatting
{
    /// <summary>Applies an inline or line style to the selection. Throws <see cref="NoteFormattingException"/> and changes nothing when refused.</summary>
    public static NoteEdit Apply(NoteStyle style, string text, NoteRange selection, string url = "")
    {
        var edit = Applying(style, text, selection, url);
        return CheckedEdit(edit.Text, edit.Selection);
    }

    static NoteEdit Applying(NoteStyle style, string text, NoteRange selection, string url)
    {
        var (lo, hi) = CheckedRange(text, selection);
        string chosen = text[lo..hi], before = text[..lo], after = text[hi..];

        NoteEdit Wrapping(string marker, string placeholder)
        {
            if (NoteText.HasSuffixG(before, marker) && NoteText.HasPrefixG(after, marker))
            {
                var prefix = before[..^marker.Length];
                return new NoteEdit(prefix + chosen + after[marker.Length..], new NoteRange(prefix.Length, chosen.Length));
            }
            if (NoteText.HasPrefixG(chosen, marker) && NoteText.HasSuffixG(chosen, marker) && NoteText.CountElements(chosen) > NoteText.CountElements(marker) * 2)
            {
                var inner = chosen[marker.Length..^marker.Length];
                return new NoteEdit(before + inner + after, new NoteRange(before.Length, inner.Length));
            }
            var middle = chosen.Length == 0 ? placeholder : chosen;
            return new NoteEdit(before + marker + middle + marker + after, new NoteRange(before.Length + marker.Length, middle.Length));
        }

        switch (style)
        {
            case NoteStyle.Bold: return Wrapping("**", "bold text");
            case NoteStyle.Italic: return Wrapping("_", "italic text");
            case NoteStyle.Strikethrough: return Wrapping("~~", "struck text");
            case NoteStyle.Code:
            {
                int longest = 0, run = 0;
                foreach (var el in NoteText.Elements(chosen)) { if (el == "`") { run++; longest = Math.Max(longest, run); } else run = 0; }
                if (!chosen.Contains('\n'))
                {
                    var marker = new string('`', Math.Max(1, longest + 1));
                    if (NoteText.HasSuffixG(before, marker + " ") && NoteText.HasPrefixG(after, " " + marker))
                    {
                        var prefix = before[..^(marker.Length + 1)];
                        return new NoteEdit(prefix + chosen + after[(marker.Length + 1)..], new NoteRange(prefix.Length, chosen.Length));
                    }
                    if (NoteText.HasPrefixG(chosen, "`") || NoteText.HasSuffixG(chosen, "`"))
                        return new NoteEdit(before + marker + " " + chosen + " " + marker + after, new NoteRange(before.Length + marker.Length + 1, chosen.Length));
                    return Wrapping(marker, "code");
                }
                var fence = new string('`', Math.Max(3, longest + 1));
                var pre = before + (before.Length == 0 || NoteText.HasSuffixG(before, "\n") ? "" : "\n") + fence + "\n";
                var result = pre + chosen + (NoteText.HasSuffixG(chosen, "\n") ? "" : "\n") + fence + (after.Length == 0 || NoteText.HasPrefixG(after, "\n") ? "" : "\n") + after;
                return new NoteEdit(result, new NoteRange(pre.Length, chosen.Length));
            }
            case NoteStyle.Link:
            {
                var destination = NoteMarkup.SafeUrl(NoteText.TrimWhitespaceAndNewlines(url))
                    ?? throw new NoteFormattingException("Use a web address starting with https:// or http://, without sign-in details.");
                var label = (chosen.Length == 0 ? "link text" : chosen).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);
                var target = destination.Replace("(", "%28", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal).Replace("\\", "%5C", StringComparison.Ordinal);
                return new NoteEdit(before + "[" + label + "](" + target + ")" + after, new NoteRange(before.Length + 1, label.Length));
            }
            case NoteStyle.Heading: return Paragraph(NoteParagraphStyle.Heading2, text, selection, true);
            default: return LineStyle(style, text, selection);
        }
    }

    sealed class Row { public string Body = ""; public string Ending = ""; }

    static (string Indent, string Body, NoteStyle? Marker) ListParts(NoteStyle style, string row)
    {
        var e = NoteText.Elements(row);
        int n = 0; while (n < e.Count && (e[n] == " " || e[n] == "\t")) n++;
        var indent = NoteText.Join(e, 0, n);
        var b = e.GetRange(n, e.Count - n);
        string bodyText() => NoteText.Join(b, 0);
        if (style == NoteStyle.Quote)
            return b.Count >= 2 && b[0] == ">" && b[1] == " " ? (indent, NoteText.Join(b, 2), NoteStyle.Quote) : (indent, bodyText(), null);
        if (b.Count >= 2 && (b[0] == "-" || b[0] == "*" || b[0] == "+") && b[1] == " ") return (indent, NoteText.Join(b, 2), NoteStyle.Bullet);
        int d = 0; while (d < b.Count && b[d].Length == 1 && b[d][0] >= '0' && b[d][0] <= '9') d++;
        if (d >= 1 && d <= 9 && b.Count >= d + 2 && (b[d] == "." || b[d] == ")") && b[d + 1] == " ") return (indent, NoteText.Join(b, d + 2), NoteStyle.Numbered);
        return (indent, bodyText(), null);
    }

    /// <summary>List styles replace a supported existing list marker; quote keeps its contents literal.</summary>
    static NoteEdit LineStyle(NoteStyle style, string text, NoteRange selection)
    {
        var span = LineRange(text, selection);
        var rows = Lines(text.Substring(span.Location, span.Length));
        var active = Enumerable.Range(0, rows.Count).Where(i => NoteText.Trim(rows[i].Body, NoteText.IsInlineWhitespace).Length > 0).ToList();
        string head = text[..span.Location], tail = text[(span.Location + span.Length)..];
        if (active.Count == 0)
        {
            var placeholder = style == NoteStyle.Quote ? "Quote" : "List item";
            var prefix = style == NoteStyle.Quote ? "> " : style == NoteStyle.Bullet ? "- " : "1. ";
            var indent = ListParts(style, rows[0].Body).Indent;
            rows[0].Body = indent + prefix + placeholder;
            return CheckedEdit(head + Joined(rows) + tail, new NoteRange(span.Location + indent.Length + prefix.Length, placeholder.Length));
        }
        bool remove = active.All(i => ListParts(style, rows[i].Body).Marker == style);
        for (int offset = 0; offset < active.Count; offset++)
        {
            var row = ListParts(style, rows[active[offset]].Body);
            var prefix = remove ? "" : style == NoteStyle.Bullet ? "- " : style == NoteStyle.Quote ? "> " : (offset + 1).ToString(CultureInfo.InvariantCulture) + ". ";
            rows[active[offset]].Body = row.Indent + prefix + row.Body;
        }
        var replacement = Joined(rows);
        return CheckedEdit(head + replacement + tail, new NoteRange(span.Location, replacement.Length - rows[^1].Ending.Length));
    }

    static string Joined(List<Row> rows) => string.Concat(rows.Select(r => r.Body + r.Ending));

    /// <summary>Splits into bodies and their original terminators (LF, CR, CRLF, U+2028, U+2029).</summary>
    static List<Row> Lines(string text)
    {
        var result = new List<Row>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\n' || c == '\r' || c == '\u2028' || c == '\u2029')
            {
                int len = c == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1;
                result.Add(new Row { Body = text[start..i], Ending = text.Substring(i, len) });
                i += len - 1; start = i + 1;
            }
        }
        if (start != text.Length || result.Count == 0) result.Add(new Row { Body = text[start..], Ending = "" });
        return result;
    }

    static bool IsTerminator(char c) => c == '\n' || c == '\r' || c == '\u0085' || c == '\u2028' || c == '\u2029';

    /// <summary>Cocoa <c>NSString.lineRange(for:)</c>: whole lines including their terminators.</summary>
    static NoteRange LineRange(string text, NoteRange sel)
    {
        int start = sel.Location;
        while (start > 0 && !IsTerminator(text[start - 1])) start--;
        int p = sel.Length > 0 ? sel.Location + sel.Length - 1 : sel.Location;
        int j = p;
        while (j < text.Length && !IsTerminator(text[j])) j++;
        if (j < text.Length) { j++; if (text[j - 1] == '\r' && j < text.Length && text[j] == '\n') j++; }
        return new NoteRange(start, j - start);
    }

    /// <summary>Sets a paragraph style instead of stacking Markdown heading prefixes; only the selected lines change.</summary>
    public static NoteEdit Paragraph(NoteParagraphStyle style, string text, NoteRange selection) => Paragraph(style, text, selection, false);

    static NoteEdit Paragraph(NoteParagraphStyle style, string text, NoteRange selection, bool toggle)
    {
        CheckedRange(text, selection);
        var span = LineRange(text, selection);
        var rows = Lines(text.Substring(span.Location, span.Length));
        (string Indent, string Body, int? Level) Parts(string row)
        {
            var e = NoteText.Elements(row);
            int n = 0; while (n < e.Count && (e[n] == " " || e[n] == "\t")) n++;
            var indent = NoteText.Join(e, 0, n);
            var b = e.GetRange(n, e.Count - n);
            int hashes = 0; while (hashes < b.Count && b[hashes] == "#") hashes++;
            if (hashes < 1 || hashes > 6 || b.Count <= hashes || b[hashes] != " ") return (indent, NoteText.Join(b, 0), null);
            return (indent, NoteText.Join(b, hashes + 1), hashes);
        }
        var nonempty = rows.Where(r => NoteText.Trim(r.Body, NoteText.IsInlineWhitespace).Length > 0).ToList();
        int? level = style.Level();
        int? target = toggle && nonempty.Count > 0 && nonempty.All(r => Parts(r.Body).Level == level) ? null : level;
        var prefix = target is { } t ? new string('#', t) + " " : "";
        string head = text[..span.Location], tail = text[(span.Location + span.Length)..];
        if (nonempty.Count == 0 && target is not null)
        {
            var indent = Parts(rows[0].Body).Indent;
            rows[0].Body = indent + prefix + "Heading";
            return CheckedEdit(head + Joined(rows) + tail, new NoteRange(span.Location + indent.Length + prefix.Length, 7));
        }
        foreach (var row in rows)
        {
            if (NoteText.Trim(row.Body, NoteText.IsInlineWhitespace).Length == 0) continue;
            var value = Parts(row.Body);
            row.Body = value.Indent + prefix + value.Body;
        }
        var replacement = Joined(rows);
        return CheckedEdit(head + replacement + tail, new NoteRange(span.Location, replacement.Length - rows[^1].Ending.Length));
    }

    static (int Lo, int Hi) CheckedRange(string text, NoteRange sel)
    {
        if (NoteText.Utf8(text) > NoteMarkup.MaximumBytes) throw new NoteFormattingException("This note is too long for the formatting tools. Its text is unchanged.");
        if (sel.Location == NoteRange.NotFound || sel.Location < 0 || sel.Length < 0 || sel.Location > text.Length || sel.Length > text.Length - sel.Location
            || !NoteText.IsBoundary(text, sel.Location) || !NoteText.IsBoundary(text, sel.Location + sel.Length))
            throw new NoteFormattingException("Select the text again before formatting it.");
        return (sel.Location, sel.Location + sel.Length);
    }

    static NoteEdit CheckedEdit(string text, NoteRange selection)
    {
        if (NoteText.Utf8(text) > NoteMarkup.MaximumBytes) throw new NoteFormattingException("The formatted note would be too long. Its text is unchanged.");
        return new NoteEdit(text, selection);
    }
}
