using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A file attached to a personal task (the Mac inspector's "Attachment..."): the file's bytes travel inside the task as a
/// <c>data:</c> URL, in the same attachment object a comment image uses (id, name, size, type, url, uploadedAt), at most 5 MB.
/// Shared (team) tasks keep their files in the shared files panel instead.
/// </summary>
public static class TaskFileAttachments
{
    /// <summary>Largest file (5 MB), as on the Mac.</summary>
    public const int MaximumBytes = CommentImages.MaximumBytes;

    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf", [".txt"] = "text/plain", [".md"] = "text/markdown", [".csv"] = "text/csv", [".json"] = "application/json", [".html"] = "text/html",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".bmp"] = "image/bmp", [".webp"] = "image/webp", [".heic"] = "image/heic",
        [".doc"] = "application/msword", [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel", [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint", [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".zip"] = "application/zip", [".mp3"] = "audio/mpeg", [".m4a"] = "audio/mp4", [".wav"] = "audio/wav", [".mp4"] = "video/mp4", [".mov"] = "video/quicktime",
    };

    /// <summary>The MIME type for a file name; <c>application/octet-stream</c> when the extension is not known (the Mac's fallback).</summary>
    public static string TypeForFileName(string name) => Types.TryGetValue(Path.GetExtension(name), out var type) ? type : "application/octet-stream";

    /// <summary>Builds the attachment object. Throws <see cref="FeatureFailure"/> for an empty or over-large file.</summary>
    public static JsonObject Attachment(byte[] data, string name, string? type = null, string? id = null, DateTimeOffset? now = null)
    {
        if (data.Length == 0) throw new FeatureFailure("This file is empty, so it was not attached.");
        if (data.Length > MaximumBytes) throw new FeatureFailure("Choose a file smaller than 5 MB.");
        var clean = Path.GetFileName(name.Replace('\\', '/'));
        var mime = string.IsNullOrWhiteSpace(type) ? TypeForFileName(clean) : type;
        return new JsonObject
        {
            ["id"] = id ?? Rec.NewId(), ["name"] = clean.Length == 0 ? "Attachment" : clean, ["size"] = data.Length, ["type"] = mime,
            ["url"] = "data:" + mime + ";base64," + Convert.ToBase64String(data), ["uploadedAt"] = Wire.Instant(now ?? DateTimeOffset.UtcNow),
        };
    }

    /// <summary>A copy of the task's attachment list with <paramref name="added"/> at the end.</summary>
    public static JsonArray Appended(JsonNode? list, IEnumerable<JsonObject> added)
    {
        var result = new JsonArray();
        foreach (var existing in Row.ListOf(list)) result.Add(existing?.DeepClone());
        foreach (var item in added) result.Add(item);
        return result;
    }
}
