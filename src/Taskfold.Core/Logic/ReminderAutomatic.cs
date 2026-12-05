using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The document half of the account's reminder preferences (<c>reminder_preferences.settings</c> jsonb, record id <c>current</c>):
/// the default snooze delay. The default document is <c>{"version":1,"snooze_minutes":60}</c>. Notification actions and delivery are not ported.
/// </summary>
public static class ReminderSnooze
{
    /// <summary>Table of the preference row.</summary>
    public const string Table = "reminder_preferences";
    /// <summary>Record id of the account's row.</summary>
    public const string RecordId = "current";
    /// <summary>Snooze delay presets in minutes.</summary>
    public static readonly int[] Presets = [5, 15, 30, 60, 120, 240, 1440];
    /// <summary>Prefix of per-delay notification actions.</summary>
    public const string ActionPrefix = "taskfold.snooze.minutes.";

    /// <summary>The settings document of an account that never chose: <c>{"version":1,"snooze_minutes":60}</c>.</summary>
    public static JsonObject DefaultDocument() => new() { ["version"] = Row.Num(1), ["snooze_minutes"] = Row.Num(60) };

    /// <summary>True for 1..1440.</summary>
    public static bool ValidMinutes(int minutes) => minutes is >= 1 and <= 1440;

    /// <summary>Document version (a whole number 1..1000), or null when the node is not a versioned object.</summary>
    public static int? Version(JsonNode? document)
        => document is JsonObject o ? Recurrence.Number(o["version"], 1, 1000) : null;

    /// <summary>The snooze delay of a version 1 document, or null.</summary>
    public static int? Minutes(JsonNode? document)
        => Version(document) == 1 && document is JsonObject o ? Recurrence.Number(o["snooze_minutes"], 1, 1440) : null;

    /// <summary>True when the document is storable: a versioned object of at most 8192 compact UTF-8 bytes; a version 1 one must also carry valid delays.</summary>
    public static bool ValidDocument(JsonNode? document)
    {
        if (Version(document) is not { } version || Encoding.UTF8.GetByteCount(Rec.Text(document)) > 8192) return false;
        return version != 1 || (Minutes(document) is not null && ReminderAutomatic.Minutes(document) is not null);
    }

    /// <summary>The document with another snooze delay (extensions kept); null for an invalid delay or a future/invalid document.</summary>
    public static JsonObject? Changing(JsonNode? document, int minutes)
    {
        if (!ValidMinutes(minutes) || !(document is null || (ValidDocument(document) && Version(document) == 1))) return null;
        var fields = (document as JsonObject)?.Clone() ?? new JsonObject();
        fields["version"] = Row.Num(1); fields["snooze_minutes"] = Row.Num(minutes);
        return ValidDocument(fields) ? fields : null;
    }

    /// <summary>The account's preference row among <paramref name="rows"/> (never another owner's).</summary>
    public static JsonObject? RowFor(IEnumerable<JsonObject> rows, string account)
        => account.Length == 0 ? null : rows.FirstOrDefault(r => r.StrOr("id") == RecordId && r.StrOr("user_id").ToLowerInvariant() == account.ToLowerInvariant());

    /// <summary>The notification action id for a delay, or null when invalid.</summary>
    public static string? Action(int minutes) => ValidMinutes(minutes) ? ActionPrefix + minutes.ToString(CultureInfo.InvariantCulture) : null;

    /// <summary>The delay of an action id (the legacy <c>taskfold.snooze.hour</c> is 60), or null when it is not canonical.</summary>
    public static int? MinutesOfAction(string action)
    {
        if (action == "taskfold.snooze.hour") return 60;
        if (!action.StartsWith(ActionPrefix, StringComparison.Ordinal)) return null;
        var tail = action[ActionPrefix.Length..];
        if (!int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || !ValidMinutes(value) || action != Action(value)) return null;
        return value;
    }

    /// <summary>"1 minute", "1 hour", "3 hours", "90 minutes".</summary>
    public static string Label(int minutes)
    {
        if (minutes == 1) return "1 minute";
        if (minutes == 60) return "1 hour";
        if (minutes % 60 == 0) return $"{minutes / 60} hours";
        return $"{minutes} minutes";
    }
}

/// <summary>
/// The account default captured as an ordinary relative reminder when a task first gains a valid date and time. Later edits and
/// preference changes keep that choice. The queued-mutation replay is not ported.
/// </summary>
public static class ReminderAutomatic
{
    /// <summary>Settings field holding the default offset.</summary>
    public const string Field = "automatic_before_minutes";
    /// <summary>Id of the captured "N minutes before" reminder.</summary>
    public const string SpecId = "00000000-0000-4000-8000-000000000002";
    /// <summary>Marker field of the legacy placeholder row.</summary>
    public const string Placeholder = "taskfold_default_placeholder";
    /// <summary>Preset offsets (-1 means none, 0 means at the planned time).</summary>
    public static readonly int[] Presets = [-1, 0, 5, 10, 15, 30, 60, 120, 1440];

    /// <summary>True for -1..10080.</summary>
    public static bool ValidMinutes(int value) => value is >= -1 and <= 10080;

    /// <summary>The default offset of a version 1 document (0 when the field was never written), or null when malformed or a future version.</summary>
    public static int? Minutes(JsonNode? document)
    {
        if (ReminderSnooze.Version(document) != 1 || document is not JsonObject o) return null;
        if (!o.ContainsKey(Field)) return 0;
        return Recurrence.Number(o[Field], -1, 10080);
    }

    /// <summary>The document with another default (snooze delay and extensions kept); null for invalid input.</summary>
    public static JsonObject? Changing(JsonNode? document, int minutes)
    {
        if (!ValidMinutes(minutes) || !(document is null || (ReminderSnooze.ValidDocument(document) && ReminderSnooze.Version(document) == 1))) return null;
        var fields = document is JsonObject o ? o.Clone() : ReminderSnooze.DefaultDocument();
        fields[Field] = Row.Num(minutes);
        return ReminderSnooze.ValidDocument(fields) ? fields : null;
    }

    /// <summary>"No automatic reminder", "At planned time", "15 minutes before".</summary>
    public static string Label(int minutes) => minutes == -1 ? "No automatic reminder" : minutes == 0 ? "At planned time" : ReminderSnooze.Label(minutes) + " before";

    /// <summary>True when the task has a date, a clock and a valid start.</summary>
    public static bool Timed(JsonObject task, TimeZoneInfo zone)
        => task.StrOr("due_date").Length > 0 && task.StrOr("due_time").Length > 0 && TaskPlanning.Start(task, zone) is not null;

    /// <summary>
    /// A temporary legacy default added alongside a manual reminder, distinguishable from an explicit at-planned-time choice.
    /// Never replace unmarked/manual rows.
    /// </summary>
    public static JsonObject LegacyPlaceholder
    {
        get
        {
            var spec = ReminderSpec.Relative(0, ReminderSpec.PlannedId);
            spec.Raw[Placeholder] = true;
            return spec.Raw;
        }
    }

    static bool IsMarkedPlaceholder(JsonNode? row, bool requireEnabled)
        => ReminderSpec.FromRow(row) is { } spec && spec.Id == ReminderSpec.PlannedId && (!requireEnabled || spec.Enabled) && spec.LocallyEditable && Row.FlagOf(spec.Raw[Placeholder]);

    static bool SameRows(List<JsonNode?> a, List<JsonNode?> b) => a.Count == b.Count && a.Zip(b).All(p => Row.Eq(p.First, p.Second));

    /// <summary>
    /// Captures the account default on a task the first time it has a valid date and time, returning the (possibly unchanged) task.
    /// Manual rows, explicit opt-outs, unknown rows and capacity are never disturbed. <paramref name="previous"/> is the task before the edit.
    /// </summary>
    public static JsonObject Applying(JsonObject task, JsonObject? previous, int minutes, TimeZoneInfo zone)
    {
        if (!ValidMinutes(minutes)) return task.Clone();
        if (previous is not null && Timed(previous, zone))
        {
            var result = task.Clone();
            var rows = ReminderSpec.Rows(task);
            // Removing a clock does not reset an existing task's legacy choice.
            if (rows.Count == 0 && !Timed(task, zone)) rows = [ReminderSpec.Relative(0, ReminderSpec.PlannedId).Raw];
            rows = rows.Select(value =>
            {
                if (!IsMarkedPlaceholder(value, false)) return value;
                var raw = ((JsonObject)value!).Clone();
                raw.Remove(Placeholder);
                return (JsonNode?)raw;
            }).ToList();
            if (!SameRows(rows, ReminderSpec.Rows(task))) result["reminder_specs"] = ToArray(rows);
            return result;
        }
        if (!Timed(task, zone)) return task.Clone();
        var list = ReminderSpec.Rows(task);
        var index = list.FindIndex(v => IsMarkedPlaceholder(v, true));
        if (!(list.Count == 0 || index >= 0)) return task.Clone();
        var id = minutes > 0 ? SpecId : ReminderSpec.PlannedId;
        for (var i = 0; i < list.Count; i++)
            if (i != index && list[i] is JsonObject row && row.StrOr("id").ToLowerInvariant() == id) return task.Clone();
        var spec = ReminderSpec.Relative(minutes > 0 ? -minutes : 0, id, minutes != -1);
        if (index >= 0)
        {
            // Preserve extension metadata of the recognized legacy placeholder.
            var old = (JsonObject)list[index]!;
            list.RemoveAt(index);
            foreach (var (key, value) in old) if (!spec.Raw.ContainsKey(key) && key != Placeholder) spec.Raw[key] = value?.DeepClone();
        }
        if (!ReminderSpec.Duplicates(spec, list)) list.Add(spec.Raw.Clone());
        if (list.Count > ReminderSpec.Maximum) return task.Clone();
        var changed = task.Clone();
        changed["reminder_specs"] = ToArray(list);
        return changed;
    }

    static JsonArray ToArray(IEnumerable<JsonNode?> rows) { var a = new JsonArray(); foreach (var r in rows) a.Add(r?.DeepClone()); return a; }
}
