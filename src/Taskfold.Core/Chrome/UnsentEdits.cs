using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// What a person had typed into one task but not yet saved: the title and notes of the editor, and a comment not yet sent. It is kept encrypted
/// on this device (the Mac's "Unsent task edits") until the save is confirmed, so a refused save, a quit or a crash cannot lose it.
/// </summary>
/// <param name="TaskId">The task being edited.</param>
/// <param name="TaskTitle">The task's title when the edit began (names the entry in the list).</param>
/// <param name="Title">The title as typed, or null when it was not touched.</param>
/// <param name="Notes">The notes as typed, or null when they were not touched.</param>
/// <param name="Comment">A comment typed but not sent, or null.</param>
/// <param name="SavedAt">When this copy was written.</param>
public sealed record UnsentEdit(string TaskId, string TaskTitle, string? Title, string? Notes, string? Comment, DateTimeOffset SavedAt)
{
    /// <summary>The file format marker of an exported original edit.</summary>
    public const string FormatId = "taskfold-unsent-edit-v1";

    /// <summary>True when nothing is left to keep.</summary>
    public bool IsEmpty => Title is null && Notes is null && string.IsNullOrWhiteSpace(Comment);

    /// <summary>The line that names the entry in Recovery copies.</summary>
    public string Summary
    {
        get
        {
            var name = TaskTitle.Trim().Length == 0 ? "a task" : "“" + TaskTitle.Trim() + "”";
            return Title is null && Notes is null ? "Unsent comment on " + name : "Unsent edit to " + name;
        }
    }

    /// <summary>The title of the Inbox copy: what was typed, or the Mac's "Recovered task edit".</summary>
    public string InboxTitle => string.IsNullOrWhiteSpace(Title) ? (string.IsNullOrWhiteSpace(TaskTitle) ? "Recovered task edit" : TaskTitle.Trim()) : Title.Trim();

    /// <summary>The notes of the Inbox copy: the notes as typed, then the unsent comment, so nothing typed is left out.</summary>
    public string InboxNotes
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Notes)) parts.Add(Notes!.TrimEnd());
            if (!string.IsNullOrWhiteSpace(Comment)) parts.Add("Unsent comment:\n" + Comment!.Trim());
            return string.Join("\n\n", parts);
        }
    }

    /// <summary>The JSON of an exported original edit (not a portable workspace backup).</summary>
    public byte[] ExportData()
    {
        var o = ToJson();
        o["format"] = FormatId;
        return Encoding.UTF8.GetBytes(o.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    internal JsonObject ToJson() => new()
    {
        ["task_id"] = TaskId, ["task_title"] = TaskTitle, ["title"] = Title, ["notes"] = Notes, ["comment"] = Comment,
        ["saved_at"] = SavedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
    };

    internal static UnsentEdit? From(JsonObject o)
        => o["task_id"]?.GetValue<string>() is { Length: > 0 } id
            ? new UnsentEdit(id, o["task_title"]?.GetValue<string>() ?? "", o["title"]?.GetValue<string>(), o["notes"]?.GetValue<string>(), o["comment"]?.GetValue<string>(),
                DateTimeOffset.TryParse(o["saved_at"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.UnixEpoch)
            : null;
}

public sealed partial class RecoveryVault
{
    const string UnsentExtension = ".tfedit";
    string UnsentDirectory => Path.Combine(_directory, "Unsent task edits");

    string UnsentFile(string taskId)
    {
        var key = string.Concat(taskId.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
        if (key.Length == 0) key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(taskId)))[..16];
        return Path.Combine(UnsentDirectory, key + UnsentExtension);
    }

    /// <summary>
    /// Keeps the latest unsent edit of a task (one file per task; a newer copy replaces the older). Written to a temporary file, read back and
    /// verified, then moved into place, so a failed write never damages the copy already kept. Throws when it could not be kept.
    /// </summary>
    public void SaveUnsent(UnsentEdit edit)
    {
        if (edit.IsEmpty) { DiscardUnsent(edit.TaskId); return; }
        var key = Key(create: true);
        var plain = Encoding.UTF8.GetBytes(edit.ToJson().ToJsonString());
        Directory.CreateDirectory(UnsentDirectory);
        var path = UnsentFile(edit.TaskId);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, RecoveryCrypto.Seal(plain, key));
            if (!RecoveryCrypto.Open(File.ReadAllBytes(temp), key).AsSpan().SequenceEqual(plain)) throw new BackupFailure("The saved edit could not be verified.");
            File.Move(temp, path, true);
        }
        catch { try { File.Delete(temp); } catch (IOException) { } throw; }
    }

    /// <summary>The unsent edit kept for a task, or null.</summary>
    public UnsentEdit? UnsentFor(string taskId)
    {
        var path = UnsentFile(taskId);
        return File.Exists(path) ? ReadUnsent(path) : null;
    }

    /// <summary>Every unsent edit on this device, newest first. A damaged file is skipped here (it stays on disk).</summary>
    public List<UnsentEdit> UnsentEdits()
        => !Directory.Exists(UnsentDirectory) ? [] : Directory.EnumerateFiles(UnsentDirectory, "*" + UnsentExtension).Select(ReadUnsent).OfType<UnsentEdit>().OrderByDescending(e => e.SavedAt).ToList();

    /// <summary>Forgets the unsent edit of a task (its save was confirmed, or the person chose to discard it).</summary>
    public void DiscardUnsent(string taskId)
    {
        try { var path = UnsentFile(taskId); if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* it is only a safety copy; the next checkpoint replaces it */ }
        catch (UnauthorizedAccessException) { }
    }

    UnsentEdit? ReadUnsent(string path)
    {
        try { return UnsentEdit.From(Rec.ParseObject(Encoding.UTF8.GetString(RecoveryCrypto.Open(File.ReadAllBytes(path), Key(create: false))))); }
        catch (Exception e) when (e is BackupFailure or IOException or FormatException or System.Text.Json.JsonException or InvalidCastException) { return null; }
    }

    /// <summary>The plain JSON of one recovery copy, ready to write to a file the person chooses (the Mac's "Export copy"). Throws <see cref="BackupFailure"/> when the copy cannot be read.</summary>
    public byte[] ExportCopy(RecoveryEntry entry) => Open(entry).Data();
}

/// <summary>A workspace file Taskfold could not read and set aside, kept whole so the person can export it for repair.</summary>
/// <param name="Path">The preserved file.</param>
/// <param name="PreservedAt">When it was set aside.</param>
/// <param name="Bytes">Its size.</param>
public sealed record PreservedWorkspaceFile(string Path, DateTimeOffset PreservedAt, long Bytes)
{
    /// <summary>The marker the loaders put in the name of a file they set aside: <c>name.corrupt-&lt;unix seconds&gt;</c>.</summary>
    public const string Marker = ".corrupt-";

    /// <summary>The name a loader gives a file it sets aside at this moment.</summary>
    public static string AsideName(string path, DateTimeOffset now) => path + Marker + now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>Files set aside in these folders (not their subfolders), newest first.</summary>
    public static List<PreservedWorkspaceFile> Find(params string[] folders)
    {
        var found = new List<PreservedWorkspaceFile>();
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*" + Marker + "*"))
            {
                var name = System.IO.Path.GetFileName(file);
                var at = name.LastIndexOf(Marker, StringComparison.Ordinal);
                if (at < 0 || !long.TryParse(name.AsSpan(at + Marker.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) continue;
                try { found.Add(new PreservedWorkspaceFile(file, DateTimeOffset.FromUnixTimeSeconds(seconds), new FileInfo(file).Length)); }
                catch (Exception e) when (e is IOException or ArgumentOutOfRangeException or UnauthorizedAccessException) { }
            }
        }
        return found.OrderByDescending(f => f.PreservedAt).ToList();
    }
}
