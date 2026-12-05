using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// An opt-in reference to canonical task notes (rows in <c>view_orders</c> keyed <c>widget-note:&lt;taskId&gt;</c>).
/// Independent rows prevent pins to different tasks from overwriting each other when two devices work offline.
/// Port of the pure parts of Swift <c>PinnedNotes</c>; the edit/catalogue/link parts are not ported.
/// </summary>
public static class PinnedNotes
{
    /// <summary>A task id may be pinned when it is non-empty, at most 200 UTF-8 bytes and has no <c>:</c> or <c>|</c>.</summary>
    public static bool ValidId(string id) => id.Length > 0 && NoteText.Utf8(id) <= 200 && !id.Contains(':') && !id.Contains('|');

    /// <summary>Row id of the pin of a task.</summary>
    public static string Key(string taskId) => "widget-note:" + taskId;

    static bool Matches(JsonObject pin, string taskId, string account)
        => pin.StrOr("user_id") == account && Rec.Same(pin["ids"], new JsonArray(JsonValue.Create(taskId)));

    /// <summary>True when the account has pinned the task (first registry row for the key decides).</summary>
    public static bool Contains(string taskId, IEnumerable<JsonObject> pins, string account)
    {
        if (account.Length == 0 || !ValidId(taskId)) return false;
        var pin = pins.FirstOrDefault(p => p.Id() == Key(taskId));
        return pin is not null && Matches(pin, taskId, account);
    }

    /// <summary>The pinned tasks in task order, first occurrence of each id only.</summary>
    public static List<JsonObject> Tasks(IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> pins, string account)
    {
        var result = new List<JsonObject>();
        if (account.Length == 0) return result;
        // Preserve the first registry row even if foreign or malformed.
        var registry = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var pin in pins) registry.TryAdd(pin.Id(), pin);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            var id = task.Id();
            if (!seen.Add(id) || !ValidId(id) || !registry.TryGetValue(Key(id), out var p)) continue;
            if (Matches(p, id, account)) result.Add(task);
        }
        return result;
    }

    /// <summary>The write that pins or unpins a task, or null when nothing needs to change or the pin belongs to someone else.</summary>
    public static Mutation? Change(string taskId, bool enabled, IEnumerable<JsonObject> pins, string account)
    {
        if (account.Length == 0 || !ValidId(taskId)) return null;
        var list = pins as IList<JsonObject> ?? pins.ToList();
        var existing = list.FirstOrDefault(p => p.Id() == Key(taskId));
        if (existing is not null && existing.StrOr("user_id") != account) return null;
        if (enabled)
        {
            if (Contains(taskId, list, account)) return null;
            return new Mutation
            {
                Table = "view_orders", RecordId = Key(taskId), Method = Mutation.Post,
                Fields = new JsonObject { ["id"] = Key(taskId), ["user_id"] = account, ["ids"] = new JsonArray(JsonValue.Create(taskId)) },
            };
        }
        return existing is null ? null : new Mutation { Table = "view_orders", RecordId = Key(taskId), Method = Mutation.Delete, Fields = new JsonObject() };
    }

    /// <summary>Both grapheme and byte bounds matter: one combining sequence can be enormous.</summary>
    public static (string Text, bool Truncated) Excerpt(string raw, int characters, int bytes) => NoteMarkup.Excerpt(raw, characters, bytes);

    /// <summary>
    /// The widget payload of the pinned notes: <c>id</c> (base64 of the JSON array <c>[account,"note",taskId]</c>),
    /// <c>taskID</c>, <c>title</c> (160 chars/1000 bytes), <c>text</c> (readable preview, 1200 chars/6000 bytes),
    /// <c>truncated</c> and <c>completed</c>. The canonical note text is never modified.
    /// </summary>
    public static List<JsonObject> Payload(IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> pins, string account)
    {
        return Tasks(tasks, pins, account).Select(task =>
        {
            var title = Excerpt(task.StrOr("title"), 160, 1000);
            var text = NoteMarkup.Preview(task.StrOr("description"), 1200, 6000);
            var idJson = new JsonArray(JsonValue.Create(account), JsonValue.Create("note"), JsonValue.Create(task.Id())).ToJsonString(Rec.Compact);
            return new JsonObject
            {
                ["id"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(idJson)),
                ["taskID"] = task.Id(), ["title"] = title.Text, ["text"] = text.Text,
                ["truncated"] = text.Truncated, ["completed"] = task.Bool("completed"),
            };
        }).ToList();
    }
}

/// <summary>
/// Untouched editors follow sync. The first tap captures the visible selection, so a deliberate
/// choice still applies when another device changed it after the sheet opened.
/// </summary>
public sealed class PinnedNoteSelection
{
    bool? baseline;
    /// <summary>The user's choice, or null while untouched.</summary>
    public bool? Desired { get; private set; }
    /// <summary>The value to write, or null when the choice equals the visible original.</summary>
    public bool? Change => baseline is { } b && Desired is { } d && b != d ? d : null;
    /// <summary>Records a choice; <paramref name="current"/> is the visible state, captured on the first call.</summary>
    public void Choose(bool value, bool current)
    {
        if (Desired is null) baseline = current;
        Desired = value;
    }
}
