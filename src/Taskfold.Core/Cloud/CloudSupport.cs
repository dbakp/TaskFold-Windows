using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Shared helpers for the cloud feature clients: request building that matches the Mac byte for byte.</summary>
public static class CloudWire
{
    /// <summary>Headers the Mac adds to automation, webhook and email-route calls (no caching of secrets).</summary>
    public static readonly IReadOnlyDictionary<string, string> NoStore = new Dictionary<string, string> { ["Cache-Control"] = "no-store" };

    /// <summary>
    /// A value placed in a URL path or query the way the Mac writes it for identifiers: letters, digits and
    /// hyphen stay as they are (so a UUID is untouched); everything else is percent-encoded.
    /// </summary>
    public static string Id(string value)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (b < 128 && (char.IsAsciiLetterOrDigit(c) || c == '-')) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>Parses a response body that must be a JSON object.</summary>
    public static JsonObject Object(string text, string what = "The server sent an unreadable answer.")
    {
        try { return Rec.Parse(text) as JsonObject ?? throw new FormatException(); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        { throw new BackendException(BackendErrorKind.Rejected, what, inner: e); }
    }

    /// <summary>Parses a response body that must be a JSON array of objects (non-objects are dropped).</summary>
    public static List<JsonObject> Rows(string text)
    {
        try { return Backend.Detach(Rec.ParseArray(text)); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        { throw new BackendException(BackendErrorKind.Rejected, "The server sent an unreadable answer.", inner: e); }
    }

    /// <summary>The 'Prefer: return=representation' header.</summary>
    public static readonly IReadOnlyDictionary<string, string> ReturnRepresentation = new Dictionary<string, string> { ["Prefer"] = "return=representation" };

    /// <summary>True when the text parses as a (case-insensitive) UUID.</summary>
    public static bool IsUuid(string? s) => s is not null && Guid.TryParse(s, out _);
}
