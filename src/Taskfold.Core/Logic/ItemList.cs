using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Edits one entry of a list stored inside a task (attachments, comments) without ever touching a neighbour: an entry with an id is matched by
/// that id; an entry without one (older or imported data) is matched by its position only, never by "the empty id", which every id-less entry shares.
/// </summary>
public static class ItemList
{
    /// <summary>True when <paramref name="node"/>, found at <paramref name="at"/>, is the entry named by <paramref name="id"/> (or, with no id, by <paramref name="index"/>).</summary>
    public static bool Matches(JsonNode? node, int at, string id, int index)
    {
        if (node is not JsonObject o) return false;
        var own = o.StrOr("id");
        return id.Length > 0 ? own == id : own.Length == 0 && at == index;
    }

    /// <summary>A copy of the list without the named entry.</summary>
    public static JsonArray Without(JsonNode? list, string id, int index)
    {
        var result = new JsonArray();
        var at = 0;
        foreach (var existing in Row.ListOf(list)) { if (!Matches(existing, at++, id, index)) result.Add(existing?.DeepClone()); }
        return result;
    }

    /// <summary>A copy of the list with <paramref name="change"/> applied to the named entry.</summary>
    public static JsonArray Edit(JsonNode? list, string id, int index, Action<JsonObject> change)
    {
        var result = new JsonArray();
        var at = 0;
        foreach (var existing in Row.ListOf(list))
        {
            var copy = existing?.DeepClone();
            if (Matches(existing, at++, id, index) && copy is JsonObject o) change(o);
            result.Add(copy);
        }
        return result;
    }

    /// <summary>Splits a <see cref="Key"/> back into the id (empty for a position key) and the position (-1 for an id key).</summary>
    public static (string Id, int Index) Split(string key)
        => key.StartsWith("\u0000#", StringComparison.Ordinal) && int.TryParse(key.AsSpan(2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var i) ? ("", i) : (key, -1);


    /// <summary>The key a screen keeps for "the entry being edited": its id, or its position for an entry without one.</summary>
    public static string Key(string id, int index) => id.Length > 0 ? id : "\u0000#" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Which attachments may be handed to the system's default app. Anything that can run code (programs, scripts, shortcuts, installers) never opens from here.</summary>
public static class AttachmentSafety
{
    static readonly HashSet<string> Safe = new(StringComparer.OrdinalIgnoreCase)
    {
        // documents
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp", ".rtf", ".txt", ".md", ".csv", ".tsv", ".epub", ".pages", ".numbers", ".key",
        // images
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".heif", ".ico",
        // audio and video
        ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wma", ".mp4", ".m4v", ".mov", ".avi", ".mkv", ".webm", ".wmv", ".mpg", ".aif", ".3gp",
        // plain data, logs, messages, subtitles and archives: nothing in these runs by being opened
        ".zip", ".json", ".xml", ".log", ".eml", ".msg", ".srt",
    };

    /// <summary>True when the file's extension is a plain document, image, audio or video type.</summary>
    public static bool IsSafeToOpen(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var name = path.TrimEnd();
        if (name.EndsWith('.') || (name.Contains(':', StringComparison.Ordinal) && !(name.Length > 2 && name[1] == ':' && name.IndexOf(':', 2) < 0))) return false; // trailing dot, or an alternate data stream
        var ext = Path.GetExtension(name);
        return ext.Length > 1 && Safe.Contains(ext);
    }
}
