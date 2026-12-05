using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A calendar the person subscribed to: an iCalendar address (Outlook, Google and iCloud publish one) or a file on this computer.
/// The address is a secret (anyone holding it can read the calendar), so it lives only in the local settings file, is never logged and
/// never leaves the device except to fetch the calendar itself.
/// </summary>
public sealed record CalendarSubscription(string Id, string Name, string Location, string? Color = null, bool Visible = true)
{
    /// <summary>True for an http(s) address.</summary>
    public bool IsWeb => Location.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || Location.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a file path.</summary>
    public bool IsFile => !IsWeb;

    /// <summary>A short, safe description for the UI: the host of an address (never the path or query, which hold the secret) or the file name.</summary>
    public string Describe()
    {
        if (IsWeb && Uri.TryCreate(Location, UriKind.Absolute, out var uri)) return uri.Host;
        try { return Path.GetFileName(Location); } catch (ArgumentException) { return "File"; }
    }

    /// <summary>The same subscription without its address, for logs and messages.</summary>
    public override string ToString() => $"CalendarSubscription({Id})";
}

/// <summary>Reading, writing and checking the stored list of subscriptions.</summary>
public static class CalendarSubscriptions
{
    /// <summary>The settings key the list is stored under (device settings only; never synced or exported).</summary>
    public const string SettingsKey = "calendars.subscriptions";

    /// <summary>Calendar colours offered in Settings and used by default, in order.</summary>
    public static readonly IReadOnlyList<string> Palette = ["#3B82F6", "#10B981", "#F59E0B", "#8B5CF6", "#EC4899", "#14B8A6", "#EF4444", "#64748B"];

    /// <summary>The most subscriptions allowed.</summary>
    public const int Max = 20;

    /// <summary>A new unique id.</summary>
    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// The canonical location for what the person typed or pasted: webcal and webcals become https, file:// becomes a path.
    /// Null when it is neither an http(s) address nor an absolute file path.
    /// </summary>
    public static string? Normalize(string? input)
    {
        var text = input?.Trim().Trim('"');
        if (string.IsNullOrEmpty(text) || text.Length > 4096) return null;
        if (text.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) text = "https://" + text["webcal://".Length..];
        else if (text.StartsWith("webcals://", StringComparison.OrdinalIgnoreCase)) text = "https://" + text["webcals://".Length..];
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;
        if (text.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(text, UriKind.Absolute, out var file) && file.IsFile ? file.LocalPath : null;
        try { return Path.IsPathRooted(text) ? text : null; } catch (ArgumentException) { return null; }
    }

    /// <summary>The colour a subscription shows in when it has none of its own.</summary>
    public static string DefaultColor(string id)
    {
        var hash = 17;
        foreach (var ch in id) hash = unchecked(hash * 31 + ch);
        return Palette[(hash & 0x7fffffff) % Palette.Count];
    }

    /// <summary>The next palette colour not used by the list.</summary>
    public static string NextColor(IEnumerable<CalendarSubscription> existing)
    {
        var used = new HashSet<string>(existing.Select(s => s.Color ?? ""), StringComparer.OrdinalIgnoreCase);
        return Palette.FirstOrDefault(c => !used.Contains(c)) ?? Palette[used.Count % Palette.Count];
    }

    /// <summary>Reads the stored list. Unreadable entries are dropped.</summary>
    public static List<CalendarSubscription> FromJson(JsonNode? node)
    {
        var list = new List<CalendarSubscription>();
        if (node is not JsonArray array) return list;
        var ids = new HashSet<string>();
        foreach (var item in array)
        {
            if (item is not JsonObject o) continue;
            var id = o.Str("id"); var location = Normalize(o.Str("location"));
            if (string.IsNullOrEmpty(id) || location is null || !ids.Add(id)) continue;
            list.Add(new CalendarSubscription(id, o.Str("name") ?? "", location, o.Str("color") is { Length: > 0 } c ? c : null, o.Bool("visible", true)));
            if (list.Count >= Max) break;
        }
        return list;
    }

    /// <summary>The stored form of the list.</summary>
    public static JsonArray ToJson(IEnumerable<CalendarSubscription> subscriptions)
    {
        var array = new JsonArray();
        foreach (var s in subscriptions)
            array.Add(new JsonObject { ["id"] = s.Id, ["name"] = s.Name, ["location"] = s.Location, ["color"] = s.Color, ["visible"] = s.Visible });
        return array;
    }
}
