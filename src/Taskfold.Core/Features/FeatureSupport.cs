using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A user-facing failure raised by the feature ports (workspace mismatch, limits, refused input).</summary>
public sealed class FeatureFailure(string message) : Exception(message);

/// <summary>Small pure helpers shared by the feature ports (strict JSON integers, UUID checks, bounded excerpts, durations).</summary>
public static class FeatureSupport
{
    /// <summary>A JSON number that is finite, whole and inside <paramref name="min"/>..<paramref name="max"/>; otherwise null (Swift <c>FocusSession.integer</c>).</summary>
    public static long? StrictInteger(JsonNode? node, long min, long max)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return null;
        double d;
        if (v.TryGetValue<long>(out var l)) d = l;
        else if (v.TryGetValue<int>(out var i)) d = i;
        else if (v.TryGetValue<double>(out var dd)) d = dd;
        else if (!double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return null;
        if (double.IsNaN(d) || double.IsInfinity(d) || Math.Round(d) != d || d < min || d > max) return null;
        return (long)d;
    }

    /// <summary>A heading or unsupported row cannot be completed (Swift <c>TaskKind.mayComplete</c>): <c>is_heading</c> must be null or false.</summary>
    public static bool MayComplete(JsonObject row) => row.IsNull("is_heading") || (row["is_heading"] is JsonValue v && v.GetValueKind() == JsonValueKind.False);

    /// <summary>Hyphenated 8-4-4-4-12 UUID text, as Swift <c>UUID(uuidString:)</c> accepts.</summary>
    public static bool IsUuid(string? text) => text is { Length: 36 } && Guid.TryParseExact(text, "D", out _);

    /// <summary>The lowercase form of a valid UUID string, or null.</summary>
    public static string? LowerUuid(string? text) => IsUuid(text) ? text!.ToLowerInvariant() : null;

    /// <summary>Whole-grapheme excerpt bounded by both character and UTF-8 byte counts, CR and CRLF normalised to LF (Swift <c>NoteMarkup.excerpt</c>).</summary>
    public static (string Text, bool Truncated) Excerpt(string raw, int characters, int bytes)
    {
        if (characters <= 0 || bytes <= 0) return ("", raw.Length > 0);
        var value = raw.Replace("\r\n", "\n").Replace("\r", "\n");
        var sb = new StringBuilder();
        int count = 0, used = 0;
        var e = StringInfo.GetTextElementEnumerator(value);
        while (e.MoveNext())
        {
            var chunk = (string)e.Current;
            var size = Encoding.UTF8.GetByteCount(chunk);
            if (count >= characters || used + size > bytes) return (sb.ToString(), true);
            sb.Append(chunk); count++; used += size;
        }
        return (sb.ToString(), false);
    }

    /// <summary>Lowercase hexadecimal SHA-256 of the UTF-8 text.</summary>
    public static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>"1h 30m", "45m", "2h" (Swift <c>DayPlan.duration</c>).</summary>
    public static string Duration(int minutes)
    {
        minutes = Math.Max(0, minutes);
        int h = minutes / 60, m = minutes % 60;
        if (h == 0) return $"{m}m";
        return m == 0 ? $"{h}h" : $"{h}h {m}m";
    }

    /// <summary>"1 hour 30 minutes", for screen readers (Swift <c>DayPlan.spoken</c>).</summary>
    public static string Spoken(int minutes)
    {
        minutes = Math.Max(0, minutes);
        int h = minutes / 60, m = minutes % 60;
        var parts = new List<string>();
        if (h > 0) parts.Add(h == 1 ? "1 hour" : $"{h} hours");
        if (m > 0 || h == 0) parts.Add(m == 1 ? "1 minute" : $"{m} minutes");
        return string.Join(' ', parts);
    }

    /// <summary>
    /// Canonical JSON with sorted object keys, compact, with Foundation's string escaping (forward slash escaped),
    /// used wherever a Swift <c>JSONEncoder</c> with <c>.sortedKeys</c> produced signature input.
    /// </summary>
    public static string SortedJson(JsonNode? node)
    {
        var sb = new StringBuilder();
        WriteSorted(sb, node);
        return sb.ToString();
    }

    /// <summary>
    /// Pretty JSON with sorted keys, two-space indent and Foundation's <c>"key" : value</c> spacing, as
    /// <c>JSONEncoder([.prettyPrinted, .sortedKeys])</c> writes backup files.
    /// </summary>
    public static string PrettySortedJson(JsonNode? node)
    {
        var sb = new StringBuilder();
        WritePretty(sb, node, 0);
        return sb.ToString();
    }

    static void WritePretty(StringBuilder sb, JsonNode? node, int depth)
    {
        var pad = new string(' ', depth * 2); var inner = new string(' ', (depth + 1) * 2);
        switch (node)
        {
            case JsonObject o when o.Count > 0:
                sb.Append("{\n");
                var keys = o.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
                for (var i = 0; i < keys.Count; i++)
                {
                    sb.Append(inner); WriteString(sb, keys[i]); sb.Append(" : "); WritePretty(sb, o[keys[i]], depth + 1);
                    sb.Append(i < keys.Count - 1 ? ",\n" : "\n");
                }
                sb.Append(pad).Append('}'); break;
            case JsonArray a when a.Count > 0:
                sb.Append("[\n");
                for (var i = 0; i < a.Count; i++)
                {
                    sb.Append(inner); WritePretty(sb, a[i], depth + 1);
                    sb.Append(i < a.Count - 1 ? ",\n" : "\n");
                }
                sb.Append(pad).Append(']'); break;
            case JsonObject: sb.Append("{}"); break;
            case JsonArray: sb.Append("[]"); break;
            default: WriteSorted(sb, node); break;
        }
    }

    static void WriteSorted(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null: sb.Append("null"); break;
            case JsonObject o:
                sb.Append('{');
                var first = true;
                foreach (var key in o.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, key); sb.Append(':'); WriteSorted(sb, o[key]);
                }
                sb.Append('}'); break;
            case JsonArray a:
                sb.Append('[');
                for (var i = 0; i < a.Count; i++) { if (i > 0) sb.Append(','); WriteSorted(sb, a[i]); }
                sb.Append(']'); break;
            case JsonValue v:
                switch (v.GetValueKind())
                {
                    case JsonValueKind.String: WriteString(sb, v.GetValue<string>()); break;
                    case JsonValueKind.True: sb.Append("true"); break;
                    case JsonValueKind.False: sb.Append("false"); break;
                    case JsonValueKind.Number:
                        if (v.TryGetValue<long>(out var l)) sb.Append(l.ToString(CultureInfo.InvariantCulture));
                        else if (v.TryGetValue<int>(out var n)) sb.Append(n.ToString(CultureInfo.InvariantCulture));
                        else if (v.TryGetValue<double>(out var d) && Math.Round(d) == d && Math.Abs(d) < 1e15) sb.Append(((long)d).ToString(CultureInfo.InvariantCulture));
                        else sb.Append(v.ToJsonString());
                        break;
                    default: sb.Append("null"); break;
                }
                break;
        }
    }

    static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '/': sb.Append("\\/"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>Unix milliseconds, floored; null when outside 0..<see cref="FocusSession.MaximumTimestamp"/>.</summary>
    public static long? Milliseconds(DateTimeOffset date)
    {
        var ticks = date.UtcTicks - DateTime.UnixEpoch.Ticks;
        var ms = ticks >= 0 ? ticks / TimeSpan.TicksPerMillisecond : -((-ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);
        return ms is < 0 or > FocusSession.MaximumTimestamp ? null : ms;
    }

    /// <summary>A date from Unix milliseconds.</summary>
    public static DateTimeOffset FromMilliseconds(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
}
