using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A row is a <see cref="JsonObject"/> keyed by the database column name, exactly as the
/// Mac and iOS clients treat it (<c>[String: JSON]</c>). Unknown columns and nested values
/// round-trip untouched: nodes parsed from text keep their original number text.
/// </summary>
public static class Rec
{
    static readonly JsonDocumentOptions DocOptions = new() { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 256 };
    public static readonly JsonSerializerOptions Compact = new() { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static JsonNode? Parse(string json) => JsonNode.Parse(json, null, DocOptions);
    public static JsonObject ParseObject(string json) => Parse(json) as JsonObject ?? throw new FormatException("Expected a JSON object");
    public static JsonArray ParseArray(string json) => Parse(json) as JsonArray ?? throw new FormatException("Expected a JSON array");
    public static string Text(JsonNode? node) => node is null ? "null" : node.ToJsonString(Compact);

    public static JsonObject Clone(this JsonObject o) => (JsonObject)o.DeepClone();
    public static JsonNode? CloneNode(JsonNode? n) => n?.DeepClone();
    public static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    public static bool IsNull(this JsonObject o, string key) => !o.TryGetPropertyValue(key, out var v) || v is null;
    public static bool Has(this JsonObject o, string key) => o.ContainsKey(key);

    public static string? Str(this JsonObject o, string key)
        => o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String ? jv.GetValue<string>() : null;

    public static string StrOr(this JsonObject o, string key, string fallback = "") => o.Str(key) ?? fallback;

    public static bool Bool(this JsonObject o, string key, bool fallback = false)
    {
        if (!o.TryGetPropertyValue(key, out var v) || v is not JsonValue jv) return fallback;
        return jv.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => fallback };
    }

    public static long? Long(this JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var v) || v is not JsonValue jv || jv.GetValueKind() != JsonValueKind.Number) return null;
        if (jv.TryGetValue<long>(out var l)) return l;
        if (jv.TryGetValue<int>(out var i)) return i;
        if (jv.TryGetValue<double>(out var d) && Math.Floor(d) == d && Math.Abs(d) < 9.0e15) return (long)d;
        return long.TryParse(jv.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static int Int(this JsonObject o, string key, int fallback = 0) => o.Long(key) is { } l ? (int)l : fallback;

    public static double? Double(this JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var v) || v is not JsonValue jv || jv.GetValueKind() != JsonValueKind.Number) return null;
        if (jv.TryGetValue<double>(out var d)) return d;
        return double.TryParse(jv.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static JsonObject? Obj(this JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) ? v as JsonObject : null;
    public static JsonArray? Arr(this JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) ? v as JsonArray : null;

    /// <summary>String items of an array column (labels, reminders, view_orders.ids).</summary>
    public static List<string> Strings(this JsonObject o, string key)
    {
        var result = new List<string>();
        if (o.Arr(key) is { } a)
            foreach (var item in a)
                if (item is JsonValue jv && jv.GetValueKind() == JsonValueKind.String) result.Add(jv.GetValue<string>());
        return result;
    }

    public static string Id(this JsonObject o) => o.StrOr("id");

    /// <summary>Sets a key, detaching the node from any previous parent by cloning when needed.</summary>
    public static JsonObject With(this JsonObject o, string key, JsonNode? value)
    {
        o[key] = value is { Parent: not null } ? value.DeepClone() : value;
        return o;
    }

    public static JsonArray ArrayOf(IEnumerable<string> items)
    {
        var a = new JsonArray();
        foreach (var s in items) a.Add(JsonValue.Create(s));
        return a;
    }

    /// <summary>Lowercase UUID string, the id form every Taskfold client writes.</summary>
    public static string NewId() => Guid.NewGuid().ToString("D").ToLowerInvariant();
}

/// <summary>Date and time encodings shared with the Mac and iOS clients.</summary>
public static class Wire
{
    /// <summary>ISO 8601 instant without fractional seconds: <c>yyyy-MM-ddTHH:mm:ssZ</c>.</summary>
    public static string Instant(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Parses a server or client instant, with or without fractional seconds or offset.</summary>
    public static DateTimeOffset? ParseInstant(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var text = s.Trim();
        if (text.Length > 10 && text[10] == ' ') text = text[..10] + "T" + text[11..];
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
    }

    public static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Civil day from the first ten characters, strict 4-2-2 digits.</summary>
    public static DateOnly? ParseDay(string? s)
    {
        if (s is null || s.Length < 10) return null;
        return DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    /// <summary>Clock time <c>HH:mm[:ss]</c>.</summary>
    public static TimeOnly? ParseTime(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        string[] formats = ["HH:mm:ss", "HH:mm", "HH:mm:ss.FFFFFFF"];
        return TimeOnly.TryParseExact(s.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }

    public static string Time(TimeOnly t) => t.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}
