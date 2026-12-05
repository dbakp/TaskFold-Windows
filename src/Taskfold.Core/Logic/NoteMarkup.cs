using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Block kinds of the note reading model.</summary>
public enum NoteBlockType
{
    /// <summary>Plain paragraph (lines joined by <c>\n</c>).</summary>
    Paragraph,
    /// <summary>ATX heading; <see cref="NoteBlockKind.Level"/> 1...6.</summary>
    Heading,
    /// <summary>Bullet list item.</summary>
    Bullet,
    /// <summary>Numbered list item; <see cref="NoteBlockKind.Marker"/> like <c>"2."</c>.</summary>
    Numbered,
    /// <summary>Block quote line.</summary>
    Quote,
    /// <summary>Fenced code; <see cref="NoteBlockKind.Info"/> is the info string (max 40 characters).</summary>
    Code,
    /// <summary>Horizontal rule.</summary>
    Divider,
    /// <summary>Blank line.</summary>
    Space,
}

/// <summary>Kind of a <see cref="NoteBlock"/> with its payload (Swift enum with associated values).</summary>
public readonly record struct NoteBlockKind(NoteBlockType Type, int Level = 0, string Marker = "", string Info = "")
{
    /// <summary>Paragraph.</summary>
    public static NoteBlockKind Paragraph => new(NoteBlockType.Paragraph);
    /// <summary>Heading of the level.</summary>
    public static NoteBlockKind Heading(int level) => new(NoteBlockType.Heading, Level: level);
    /// <summary>Bullet.</summary>
    public static NoteBlockKind Bullet => new(NoteBlockType.Bullet);
    /// <summary>Numbered item with its marker text.</summary>
    public static NoteBlockKind Numbered(string marker) => new(NoteBlockType.Numbered, Marker: marker);
    /// <summary>Quote.</summary>
    public static NoteBlockKind Quote => new(NoteBlockType.Quote);
    /// <summary>Code with an info string.</summary>
    public static NoteBlockKind Code(string info) => new(NoteBlockType.Code, Info: info);
    /// <summary>Divider.</summary>
    public static NoteBlockKind Divider => new(NoteBlockType.Divider);
    /// <summary>Blank line.</summary>
    public static NoteBlockKind Space => new(NoteBlockType.Space);
}

/// <summary>
/// One block of a note. <see cref="Text"/> is the raw inline source of the block (markers removed,
/// line endings normalised to <c>\n</c>); render it with <see cref="NoteMarkup.Inline"/>, except for
/// <see cref="NoteBlockType.Code"/> which is literal. <see cref="SourceStart"/>/<see cref="SourceLength"/>
/// are UTF-16 offsets into the original note text that cover the text of the block; use
/// <see cref="SourceOffset"/> to map an offset inside <see cref="Text"/> back to the original.
/// </summary>
public sealed record NoteBlock(int Id, NoteBlockKind Kind, string Text, int Depth, int SourceStart, int SourceLength)
{
    /// <summary>Stable id used for scroll targets.</summary>
    public string ScrollId => NoteMarkup.ScrollId(Id);

    /// <summary>Maps an offset in <see cref="Text"/> to an offset in the original source (CR and CRLF each count as one <c>\n</c>).</summary>
    public int SourceOffset(string source, int textOffset)
    {
        int i = SourceStart, t = 0;
        while (t < textOffset && i < source.Length)
        {
            if (source[i] == '\r') i += i + 1 < source.Length && source[i + 1] == '\n' ? 2 : 1;
            else i++;
            t++;
        }
        return i;
    }
}

/// <summary>A parsed note: blocks, whether any formatting was recognised, and whether it fell back to the original text.</summary>
public sealed class NoteDocument : IEquatable<NoteDocument>
{
    /// <summary>Creates a document.</summary>
    public NoteDocument(IReadOnlyList<NoteBlock> blocks, bool formatted, bool originalOnly)
    {
        Blocks = blocks; Formatted = formatted; OriginalOnly = originalOnly;
    }
    /// <summary>Blocks in order.</summary>
    public IReadOnlyList<NoteBlock> Blocks { get; }
    /// <summary>True when something other than plain paragraphs was found.</summary>
    public bool Formatted { get; }
    /// <summary>True when the note is too large or fragmented and is shown as one paragraph of original text.</summary>
    public bool OriginalOnly { get; }
    /// <inheritdoc/>
    public bool Equals(NoteDocument? other) => other is not null && Formatted == other.Formatted && OriginalOnly == other.OriginalOnly && Blocks.SequenceEqual(other.Blocks);
    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as NoteDocument);
    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Blocks.Count, Formatted, OriginalOnly);
}

/// <summary>One entry of a note's contents list.</summary>
public sealed record NoteHeading(int Id, int Level, string Title);

/// <summary>Source identity: exact UTF-16/UTF-8 equality (ordinal), never canonical equivalence.</summary>
public readonly record struct NoteSource(string Text);

/// <summary>Raised by cooperative cancellation hooks and refusals in note preparation.</summary>
public sealed class NoteFormattingException : Exception
{
    /// <summary>Creates the exception with the user-facing message.</summary>
    public NoteFormattingException(string message) : base(message) { }
}

/// <summary>One source-bound render model: parsed document, headings and per-block inline spans.</summary>
public sealed class NotePrepared
{
    /// <summary>The exact source this was prepared from.</summary>
    public string Source { get; }
    /// <summary>Block model.</summary>
    public NoteDocument Document { get; }
    /// <summary>Contents list (never filled for original-only notes).</summary>
    public IReadOnlyList<NoteHeading> Headings { get; }
    /// <summary>Inline spans by block id; absent for code, divider and space blocks.</summary>
    public IReadOnlyDictionary<int, NoteInline> InlineText { get; }

    /// <summary>Prepares <paramref name="source"/>; <paramref name="checkCancellation"/> may throw to abandon the work.</summary>
    public NotePrepared(string source, Action? checkCancellation = null)
    {
        var check = checkCancellation ?? (() => { });
        check();
        var document = NoteMarkup.Document(source);
        check();
        var inline = new Dictionary<int, NoteInline>();
        if (!document.OriginalOnly)
        {
            foreach (var block in document.Blocks)
            {
                check();
                switch (block.Kind.Type)
                {
                    case NoteBlockType.Code or NoteBlockType.Divider or NoteBlockType.Space: break;
                    default: inline[block.Id] = NoteMarkup.Inline(block.Text); break;
                }
            }
        }
        var headings = new List<NoteHeading>();
        foreach (var block in document.Blocks)
        {
            check();
            if (block.Kind.Type == NoteBlockType.Heading && !document.OriginalOnly)
            {
                var title = inline.TryGetValue(block.Id, out var v) ? v.Text : block.Text;
                if (NoteText.TrimWhitespaceAndNewlines(title).Length > 0) headings.Add(new NoteHeading(block.Id, block.Kind.Level, title));
            }
        }
        Headings = headings; Source = source; Document = document; InlineText = inline;
    }

    /// <summary>Prepares on a worker thread; a cancelled token never yields a result.</summary>
    public static async Task<NotePrepared> LoadAsync(string source, CancellationToken cancellationToken = default)
    {
        var result = await Task.Run(() => new NotePrepared(source, cancellationToken.ThrowIfCancellationRequested), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
}

/// <summary>
/// Portable note formatting stays in the existing text field. No HTML, embedded resources or
/// executable links are loaded while reading a note. Port of Swift <c>NoteMarkup</c>.
/// </summary>
public static class NoteMarkup
{
    /// <summary>Largest note (UTF-8 bytes) that is parsed; larger notes are shown as original text.</summary>
    public const int MaximumBytes = 512_000;
    /// <summary>Most blocks a note may have before it is shown as original text.</summary>
    public const int MaximumBlocks = 512;

    /// <summary>Scroll target id of a block.</summary>
    public static string ScrollId(int id) => "note-content-block-" + id.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Validates a link destination: http/https, a host, no credentials, no control characters or whitespace,
    /// at most 8192 UTF-8 bytes. Returns the destination with non-ASCII and unsafe ASCII characters
    /// percent-encoded (as <c>URLComponents.url</c> would), or null. The host is not IDNA-normalised.
    /// </summary>
    public static string? SafeUrl(string value)
    {
        if (NoteText.Utf8(value) > 8192) return null;
        foreach (var c in value) if (char.IsControl(c) || char.IsWhiteSpace(c)) return null;
        int colon = value.IndexOf(':');
        if (colon <= 0) return null;
        var scheme = value[..colon];
        if (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = value[(colon + 1)..];
        if (!rest.StartsWith("//", StringComparison.Ordinal)) return null;
        rest = rest[2..];
        int end = rest.IndexOfAny(new[] { '/', '?', '#' });
        var authority = end < 0 ? rest : rest[..end];
        if (authority.Contains('@')) return null;
        string host, port = "";
        if (authority.StartsWith('['))
        {
            int rb = authority.IndexOf(']');
            if (rb < 0) return null;
            host = authority[..(rb + 1)];
            var tail = authority[(rb + 1)..];
            if (tail.Length > 0) { if (tail[0] != ':') return null; port = tail[1..]; }
        }
        else
        {
            int pc = authority.LastIndexOf(':');
            if (pc >= 0) { host = authority[..pc]; port = authority[(pc + 1)..]; } else host = authority;
        }
        if (host.Length == 0) return null;
        if (port.Any(ch => ch < '0' || ch > '9')) return null;
        var sb = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value > 127 || "\"<>\\^`{|}".Contains((char)rune.Value))
                foreach (var b in Encoding.UTF8.GetBytes(rune.ToString())) sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            else sb.Append((char)rune.Value);
        }
        return sb.ToString();
    }

    static readonly Regex Destinations = new(@"\]\(([^)]*)\)", RegexOptions.CultureInvariant);

    static NoteInline Plain(string raw) => new(raw.Length == 0 ? Array.Empty<NoteSpan>() : new[] { new NoteSpan(raw, NoteSpanStyle.None, null, 0, raw.Length) });

    /// <summary>
    /// Renders inline Markdown (bold, italic, strikethrough, code, safe links). Images, HTML,
    /// footnote attributes and any unsafe link leave the whole text literal.
    /// </summary>
    public static NoteInline Inline(string raw)
    {
        if (NoteText.Utf8(raw) > MaximumBytes || raw.Contains("![", StringComparison.Ordinal)
            || (raw.Contains('<') && raw.Contains('>')) || raw.Contains("^[", StringComparison.Ordinal)) return Plain(raw);
        foreach (Match m in Destinations.Matches(raw)) if (SafeUrl(m.Groups[1].Value) is null) return Plain(raw);
        var spans = NoteInlineParser.Parse(raw);
        if (spans is null) return Plain(raw);
        var value = new NoteInline(spans);
        if (value.Text.Length == 0 && NoteText.TrimWhitespaceAndNewlines(raw).Length != 0) return Plain(raw);
        return value;
    }

    /// <summary>Parses a note into blocks (see <see cref="NoteBlock"/> for source offsets).</summary>
    public static NoteDocument Document(string raw)
    {
        NoteDocument Original() => new(new[] { new NoteBlock(0, NoteBlockKind.Paragraph, raw, 0, 0, raw.Length) }, false, true);
        if (NoteText.Utf8(raw) > MaximumBytes) return Original();
        var lines = new List<(string Text, int Start)>();
        {
            int start = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] == '\r' || raw[i] == '\n')
                {
                    lines.Add((raw[start..i], start));
                    if (raw[i] == '\r' && i + 1 < raw.Length && raw[i + 1] == '\n') i++;
                    start = i + 1;
                }
            }
            lines.Add((raw[start..], start));
        }
        var blocks = new List<NoteBlock>();
        var paragraph = new List<string>();
        int paraStart = 0, paraEnd = 0, index = 0;
        void Append(NoteBlockKind kind, string text, int depth, int srcStart, int srcLen)
            => blocks.Add(new NoteBlock(blocks.Count, kind, text, Math.Min(8, depth), srcStart, srcLen));
        void Flush()
        {
            if (paragraph.Count > 0) { Append(NoteBlockKind.Paragraph, string.Join("\n", paragraph), 0, paraStart, paraEnd - paraStart); paragraph.Clear(); }
        }
        while (index < lines.Count)
        {
            if (blocks.Count >= MaximumBlocks) return Original();
            var (line, lineStart) = lines[index];
            var e = NoteText.Elements(line);
            int leading = 0, depthSum = 0;
            while (leading < e.Count && (e[leading] == " " || e[leading] == "\t")) { depthSum += e[leading] == "\t" ? 4 : 1; leading++; }
            int depth = depthSum / 2;
            var body = NoteText.Join(e, leading);
            int bodyStart = lineStart + leading;
            int lineEnd = lineStart + line.Length;
            index++;
            int Ofs(int elements) { int n = 0; for (int k = leading; k < leading + elements && k < e.Count; k++) n += e[k].Length; return n; }
            var b = e.GetRange(leading, e.Count - leading);
            if (b.Count == 0) { Flush(); Append(NoteBlockKind.Space, "", 0, lineStart, line.Length); continue; }
            int ticks = 0; while (ticks < b.Count && b[ticks] == "`") ticks++;
            int waves = 0; while (waves < b.Count && b[waves] == "~") waves++;
            string fence = ticks >= 3 ? new string('`', ticks) : waves >= 3 ? new string('~', waves) : "";
            if (fence.Length > 0)
            {
                Flush();
                var code = new List<string>();
                int codeStart = lineEnd, codeEnd = lineEnd;
                bool first = true;
                while (index < lines.Count)
                {
                    var (text, start) = lines[index];
                    var candidate = NoteText.Trim(text, NoteText.IsInlineWhitespace);
                    index++;
                    var ce = NoteText.Elements(candidate);
                    if (ce.Count >= fence.Length && ce.All(x => x == fence[0].ToString())) break;
                    if (first) { codeStart = start; first = false; }
                    codeEnd = start + text.Length;
                    code.Add(text);
                }
                var info = NoteText.Join(b, fence.Length, 40);
                Append(NoteBlockKind.Code(info), string.Join("\n", code), 0, codeStart, Math.Max(0, codeEnd - codeStart));
                continue;
            }
            int hashes = 0; while (hashes < b.Count && b[hashes] == "#") hashes++;
            if (hashes >= 1 && hashes <= 6 && b.Count > hashes && b[hashes] == " ")
            {
                Flush();
                var text = NoteText.Join(b, hashes + 1);
                Append(NoteBlockKind.Heading(hashes), text, 0, bodyStart + Ofs(hashes + 1), text.Length);
                continue;
            }
            var rule = b.Where(x => !NoteText.ElementIsWhitespace(x)).ToList();
            if (rule.Count >= 3 && "-*_".Contains(rule[0]) && rule.All(x => x == rule[0]))
            {
                Flush(); Append(NoteBlockKind.Divider, "", 0, lineStart, line.Length); continue;
            }
            if (b.Count >= 2 && b[0] == ">" && b[1] == " ")
            {
                Flush(); var text = NoteText.Join(b, 2); Append(NoteBlockKind.Quote, text, depth, bodyStart + 2, text.Length); continue;
            }
            if (b.Count >= 2 && (b[0] == "-" || b[0] == "*" || b[0] == "+") && b[1] == " ")
            {
                Flush(); var text = NoteText.Join(b, 2); Append(NoteBlockKind.Bullet, text, depth, bodyStart + 2, text.Length); continue;
            }
            int digits = 0; while (digits < b.Count && b[digits].Length == 1 && b[digits][0] >= '0' && b[digits][0] <= '9') digits++;
            if (digits >= 1 && digits <= 9 && b.Count >= digits + 2 && (b[digits] == "." || b[digits] == ")") && b[digits + 1] == " ")
            {
                Flush();
                var text = NoteText.Join(b, digits + 2);
                Append(NoteBlockKind.Numbered(NoteText.Join(b, 0, digits) + "."), text, depth, bodyStart + digits + 2, text.Length);
                continue;
            }
            if (paragraph.Count == 0) paraStart = lineStart;
            paraEnd = lineEnd;
            paragraph.Add(line);
        }
        Flush();
        if (blocks.Count > MaximumBlocks) return Original();
        bool formatted = blocks.Any(block => block.Kind.Type switch
        {
            NoteBlockType.Paragraph => !string.Equals(Inline(block.Text).Text, block.Text, StringComparison.Ordinal),
            NoteBlockType.Space => false,
            _ => true,
        });
        return new NoteDocument(blocks, formatted, false);
    }

    /// <summary>Readable text of a note: markers removed, lists as bullets, optionally with link destinations in parentheses.</summary>
    public static string PlainText(string raw, bool includeLinkDestinations = false)
    {
        var doc = Document(raw);
        if (!doc.Formatted) return raw;
        return string.Join("\n", doc.Blocks.Select(block =>
        {
            var text = block.Kind.Type == NoteBlockType.Code ? block.Text : ReadableInline(block.Text, includeLinkDestinations);
            return block.Kind.Type switch
            {
                NoteBlockType.Bullet => string.Concat(Enumerable.Repeat("  ", block.Depth)) + "• " + text,
                NoteBlockType.Numbered => string.Concat(Enumerable.Repeat("  ", block.Depth)) + block.Kind.Marker + " " + text,
                NoteBlockType.Quote => "> " + text,
                NoteBlockType.Divider => "---",
                _ => text,
            };
        }));
    }

    static string ReadableInline(string raw, bool includeLinkDestinations)
    {
        var value = Inline(raw);
        if (!includeLinkDestinations) return value.Text;
        var sb = new StringBuilder();
        string? previous = null;
        foreach (var span in value.Spans)
        {
            if (span.Link != previous)
            {
                if (previous is not null) sb.Append(" (").Append(previous).Append(')');
                previous = span.Link;
            }
            sb.Append(span.Text);
        }
        if (previous is not null) sb.Append(" (").Append(previous).Append(')');
        return sb.ToString();
    }

    /// <summary>
    /// First <paramref name="characters"/> grapheme clusters (and at most <paramref name="bytes"/> UTF-8 bytes) of the text
    /// with CRLF and CR normalised to LF; a cluster is kept whole or excluded. Truncated is true when text was left out.
    /// </summary>
    public static (string Text, bool Truncated) Excerpt(string raw, int characters, int bytes)
    {
        if (characters <= 0 || bytes <= 0) return ("", raw.Length > 0);
        int limit = Math.Min(characters, bytes);
        int window = limit > (int.MaxValue - 2) / 2 ? int.MaxValue : limit * 2 + 2;
        int end = 0, taken = 0;
        while (taken < window && end < raw.Length) { end += StringInfo.GetNextTextElementLength(raw.AsSpan(end)); taken++; }
        var value = raw[..end].Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        var sb = new StringBuilder();
        int count = 0, used = 0;
        var en = StringInfo.GetTextElementEnumerator(value);
        while (en.MoveNext())
        {
            var chunk = (string)en.Current;
            int size = NoteText.Utf8(chunk);
            if (count >= characters || used + size > bytes) return (sb.ToString(), true);
            sb.Append(chunk); count++; used += size;
        }
        return (sb.ToString(), end != raw.Length);
    }

    /// <summary>Bounds markup work before parsing compact lists/widgets. The canonical note is never changed.</summary>
    public static (string Text, bool Truncated) Preview(string raw, int characters, int bytes, bool includeLinkDestinations = false)
    {
        if (characters <= 0 || bytes <= 0) return ("", raw.Length > 0);
        var source = Excerpt(raw, Math.Min(characters, 10_000) * 2, Math.Min(bytes, 50_000) * 2);
        var result = Excerpt(PlainText(source.Text, includeLinkDestinations), characters, bytes);
        return (result.Text, source.Truncated || result.Truncated);
    }

    /// <summary>One compact list/row summary (320 characters, 1600 bytes) with an ellipsis when cut.</summary>
    public static string Summary(string raw, bool includeLinkDestinations = false)
    {
        var value = Preview(NoteText.TrimWhitespaceAndNewlines(raw), 320, 1600, includeLinkDestinations);
        return value.Text + (value.Truncated ? "…" : "");
    }
}
