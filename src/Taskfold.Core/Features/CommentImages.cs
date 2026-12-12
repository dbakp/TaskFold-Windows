using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Image attachments on a task comment, stored exactly as the Mac writes them: the comment object carries an <c>attachment</c> with
/// <c>id, name, size, type, url, uploadedAt</c>, where <c>url</c> is a <c>data:</c> URI. The same shape syncs with the comment, so no upload path is involved.
/// </summary>
public static class CommentImages
{
    /// <summary>Largest image (5 MB), as on the Mac.</summary>
    public const int MaximumBytes = 5 * 1024 * 1024;

    /// <summary>Image types a comment accepts, by file extension (a pasted clipboard image is always PNG).</summary>
    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".bmp"] = "image/bmp", [".webp"] = "image/webp",
    };

    /// <summary>The name the Mac gives a pasted image: "Pasted image" and eight characters of a fresh id.</summary>
    public static string PastedName(string? id = null) => "Pasted image " + (id ?? Guid.NewGuid().ToString()).Replace("-", "")[..8] + ".png";

    /// <summary>The image MIME type for a file name, or null when it is not an image a comment accepts.</summary>
    public static string? TypeForFileName(string name) => Types.TryGetValue(Path.GetExtension(name), out var type) ? type : null;

    /// <summary>Builds the comment's attachment object. Throws <see cref="FeatureFailure"/> for an empty or over-large image.</summary>
    public static JsonObject Attachment(byte[] data, string name, string type, string? id = null, DateTimeOffset? now = null)
    {
        if (data.Length == 0) throw new FeatureFailure("This clipboard image could not be read.");
        if (data.Length > MaximumBytes) throw new FeatureFailure("Choose an image smaller than 5 MB.");
        return new JsonObject
        {
            ["id"] = id ?? Rec.NewId(), ["name"] = name, ["size"] = data.Length, ["type"] = type,
            ["url"] = "data:" + type + ";base64," + Convert.ToBase64String(data), ["uploadedAt"] = Wire.Instant(now ?? DateTimeOffset.UtcNow),
        };
    }

    /// <summary>A comment row as the Mac writes it, with an optional image.</summary>
    public static JsonObject Comment(string text, string authorId, string authorName, JsonObject? attachment = null, string? id = null, DateTimeOffset? now = null)
    {
        var comment = new JsonObject
        {
            ["id"] = id ?? Rec.NewId(), ["text"] = text, ["createdAt"] = Wire.Instant(now ?? DateTimeOffset.UtcNow), ["authorId"] = authorId, ["authorName"] = authorName,
        };
        if (attachment is not null) comment["attachment"] = attachment;
        return comment;
    }

    /// <summary>The comment's attachment object, when it has one.</summary>
    public static JsonObject? AttachmentOf(JsonObject comment) => comment["attachment"] as JsonObject;

    /// <summary>Decodes an attachment's <c>data:</c> URI. False for anything else (a link or a malformed value).</summary>
    public static bool TryRead(JsonObject attachment, out byte[] data, out string type)
    {
        data = []; type = "";
        var url = attachment.StrOr("url");
        if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return false;
        var comma = url.IndexOf(',');
        if (comma < 0) return false;
        var header = url[5..comma];
        if (!header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return false;
        type = header[..^7];
        try { data = Convert.FromBase64String(url[(comma + 1)..]); return true; }
        catch (FormatException) { data = []; return false; }
    }

    /// <summary>True when the attachment is an image that can be shown as a thumbnail.</summary>
    public static bool IsImage(JsonObject attachment) => attachment.StrOr("url").StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);

    /// <summary>A file name that is safe to write into a temporary folder (no path, never empty).</summary>
    public static string SafeFileName(string name)
    {
        var file = Path.GetFileName(name.Replace('\\', '/'));
        file = string.Concat(file.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)).Trim();
        return file.Length == 0 || file is "." or ".." ? "Attachment" : file;
    }
}
