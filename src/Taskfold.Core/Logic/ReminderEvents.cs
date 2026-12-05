using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Versioned semantic signature of one reminder occurrence. Semantic fields use UTF-8 byte-length framing, independent of JSON spelling,
/// key order, number formatting and platform calendar serialization. Unknown extension fields are preserved but cannot change
/// version-1 scheduling semantics.
/// </summary>
public static class ReminderSignature
{
    /// <summary>Milliseconds since 1970 of an instant (the identity of an occurrence).</summary>
    public static string Milliseconds(DateTimeOffset date) => ReminderClock.Milliseconds(date).ToString(CultureInfo.InvariantCulture);

    static string Frame(IEnumerable<string> fields) => string.Concat(fields.Select(f => Encoding.UTF8.GetByteCount(f).ToString(CultureInfo.InvariantCulture) + ":" + f));

    /// <summary>
    /// The signature of notifications delivered before generations existed: SHA-256 of the sorted-key JSON of the row, the epoch seconds and
    /// the completion cycle. Best-effort port: the JSON spelling follows Foundation's encoder for ordinary rows.
    /// </summary>
    public static string Legacy(JsonObject task, ReminderSpec spec, DateTimeOffset date)
    {
        var encoded = SortedJson(spec.Raw);
        return DueReminder.Digest(encoded + "|" + ReminderClock.SwiftDouble(ReminderClock.Seconds(date)) + "|completion:" + Row.IntegerOf(task["completion_version"]).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>The current signature of the occurrence of <paramref name="spec"/> at <paramref name="date"/> (r3..r8 families).</summary>
    public static string Make(JsonObject task, ReminderSpec spec, DateTimeOffset date)
    {
        var id = task.StrOr("id").ToLowerInvariant();
        var completion = Row.IntegerOf(task["completion_version"]).ToString(CultureInfo.InvariantCulture);
        if (spec.TimeSensitive && spec.SettingTimeSensitive(false) is { } baseSpec)
            return "r7:" + DueReminder.Digest(Frame(["taskfold.reminder.v7", Make(task, baseSpec, date), "time-sensitive"]));
        var generation = task.StrOr("task_generation").ToLowerInvariant();
        if (spec.HolidaySchedule is { } holiday)
            return "r8:" + DueReminder.Digest(Frame([.. new[] { "taskfold.reminder.v8", id, spec.Id }, .. holiday.SemanticFields, "local", "1", Milliseconds(date), completion, generation]));
        if (spec.IntervalSchedule is { } interval)
            return "r6:" + DueReminder.Digest(Frame([.. new[] { "taskfold.reminder.v6", id, spec.Id }, .. interval.SemanticFields, "local", "1", Milliseconds(date), completion, generation]));
        if (spec.Schedule is { } schedule)
            return "r5:" + DueReminder.Digest(Frame([.. new[] { "taskfold.reminder.v5", id, spec.Id }, .. schedule.SemanticFields, "local", "1", Milliseconds(date), completion, generation]));
        var channels = Row.ListOf(spec.Raw["channels"]).Select(Row.TextOf).OrderBy(c => c, StringComparer.Ordinal);
        var fields = new List<string>
        {
            generation.Length == 0 ? "taskfold.reminder.v3" : "taskfold.reminder.v4", id, spec.Id, spec.Kind,
            spec.Kind == "relative" ? "planned" : "", spec.Kind == "relative" ? (spec.Offset is { } o ? o.ToString(CultureInfo.InvariantCulture) : "") : "",
            spec.Kind == "absolute" ? (spec.AbsoluteAt is { } a ? Milliseconds(a) : "") : "", spec.Kind == "absolute" ? Row.TextOf(spec.Raw["time_zone"]) : "",
            string.Join(",", channels), "1", Milliseconds(date), completion,
        };
        if (generation.Length > 0) fields.Add(generation);
        return (generation.Length == 0 ? "r3:" : "r4:") + DueReminder.Digest(Frame(fields));
    }

    // Sorted-key compact JSON with "/" escaped, like Foundation's JSONEncoder(.sortedKeys).
    static string SortedJson(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(sb, node);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, JsonNode? node)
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
                    WriteString(sb, key); sb.Append(':'); Write(sb, o[key]);
                }
                sb.Append('}');
                break;
            case JsonArray a:
                sb.Append('[');
                for (var i = 0; i < a.Count; i++) { if (i > 0) sb.Append(','); Write(sb, a[i]); }
                sb.Append(']');
                break;
            case JsonValue v:
                switch (v.GetValueKind())
                {
                    case JsonValueKind.String: WriteString(sb, v.GetValue<string>()); break;
                    case JsonValueKind.True: sb.Append("true"); break;
                    case JsonValueKind.False: sb.Append("false"); break;
                    case JsonValueKind.Number:
                    {
                        var d = Row.NumberOf(v) ?? 0;
                        sb.Append(d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture));
                        break;
                    }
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
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}

/// <summary>What a due reminder is for.</summary>
public enum ReminderEventKind { Task, FocusFinish }

/// <summary>One concrete notification occurrence of a task reminder.</summary>
public sealed class DueReminder : IEquatable<DueReminder>
{
    /// <summary>Task or focus-finish event.</summary>
    public ReminderEventKind Kind { get; set; } = ReminderEventKind.Task;
    /// <summary>Stable event id (task id, plus spec id and, for schedules, the occurrence millisecond).</summary>
    public string Id { get; set; } = "";
    /// <summary>Task title.</summary>
    public string Title { get; set; } = "";
    /// <summary>Task description.</summary>
    public string Body { get; set; } = "";
    /// <summary>Fire instant.</summary>
    public DateTimeOffset Date { get; set; }
    /// <summary>Task id.</summary>
    public string TaskId { get; set; } = "";
    /// <summary>Reminder spec id.</summary>
    public string SpecId { get; set; } = "";
    /// <summary>Current signature.</summary>
    public string Signature { get; set; } = "";
    /// <summary>Signature of the legacy (generation-less) scheme, when it applies.</summary>
    public string? LegacySignature { get; set; }
    /// <summary>True for schedule occurrences (their identity includes the instant).</summary>
    public bool CalendarOccurrence { get; set; }
    /// <summary>True for a Time Sensitive presentation.</summary>
    public bool TimeSensitive { get; set; }

    /// <summary>True when <paramref name="value"/> is the current or the legacy signature.</summary>
    public bool HasSignature(string value) => Signature == value || LegacySignature == value;

    /// <summary>A shallow copy (the Swift value semantics).</summary>
    public DueReminder Copy() => (DueReminder)MemberwiseClone();

    /// <summary>Equality ignoring the legacy signature, as in Swift.</summary>
    public bool Equals(DueReminder? o)
        => o is not null && Kind == o.Kind && Id == o.Id && Title == o.Title && Body == o.Body && Date.UtcTicks == o.Date.UtcTicks && TaskId == o.TaskId
           && SpecId == o.SpecId && Signature == o.Signature && CalendarOccurrence == o.CalendarOccurrence && TimeSensitive == o.TimeSensitive;
    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as DueReminder);
    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Id, Date.UtcTicks, Signature);

    /// <summary>Lowercase hex SHA-256 of the UTF-8 text.</summary>
    public static string Digest(string value) => Taskfold.Core.Digest.Sha256Hex(value);

    /// <summary>The OS notification identifier family of an ordinary (non-location, non-snoozed) request: prefix plus digest of account, task, spec and occurrence.</summary>
    public string RequestIdentifier(string account)
        => (Kind == ReminderEventKind.FocusFinish ? "taskfold.f1." : "taskfold.r2.")
           + Digest(account + "|" + TaskId.ToLowerInvariant() + "|" + SpecId + (CalendarOccurrence ? "|" + ReminderSignature.Milliseconds(Date) : ""));

    static List<ReminderSpec> Specifications(JsonObject task, ISet<string> channels)
    {
        if (!Row.MayComplete(task) || Row.Completed(task)) return [];
        if (task.TryGetPropertyValue("task_generation", out var generation) && generation is not null)
            if (generation is not JsonValue gv || gv.GetValueKind() != JsonValueKind.String || !Guid.TryParseExact(gv.GetValue<string>(), "D", out _)) return [];
        var raw = ReminderSpec.Rows(task);
        var specs = raw.Count == 0 ? [ReminderSpec.Relative(0, ReminderSpec.PlannedId)] : raw.Take(ReminderSpec.Maximum).Select(ReminderSpec.FromRow).Where(s => s is not null).Select(s => s!).ToList();
        var seen = new HashSet<string>();
        return specs.Where(s => seen.Add(s.Id) && s.Enabled && Row.ListOf(s.Raw["channels"]).Select(Row.TextOf).Any(channels.Contains)).ToList();
    }

    static DueReminder Event(JsonObject task, ReminderSpec spec, DateTimeOffset date)
    {
        var recurring = spec.Schedule is not null || spec.IntervalSchedule is not null;
        var taskId = task.StrOr("id");
        var id = ReminderSpec.Rows(task).Count == 0 ? taskId : taskId + "." + spec.Id + (recurring ? "." + ReminderSignature.Milliseconds(date) : "");
        return new DueReminder
        {
            Id = id, Title = Row.Title(task), Body = task.StrOr("description"), Date = date, TaskId = taskId, SpecId = spec.Id,
            Signature = ReminderSignature.Make(task, spec, date),
            LegacySignature = !spec.TimeSensitive && !recurring && task.StrOr("task_generation").Length == 0 ? ReminderSignature.Legacy(task, spec, date) : null,
            CalendarOccurrence = recurring, TimeSensitive = spec.TimeSensitive,
        };
    }

    /// <summary>
    /// Every occurrence of every enabled reminder of the tasks that is deliverable on one of <paramref name="channels"/> (default local),
    /// sorted by date then id. Completed tasks, headings and tasks with a malformed generation yield nothing; at most 20 rows are read.
    /// </summary>
    public static List<DueReminder> Events(IEnumerable<JsonObject> tasks, TimeZoneInfo zone, DateTimeOffset now, ISet<string>? channels = null)
    {
        channels ??= new HashSet<string> { "local" };
        var result = new List<DueReminder>();
        foreach (var task in tasks)
        {
            foreach (var spec in Specifications(task, channels))
            {
                if (spec.HolidaySchedule is { } holiday) foreach (var d in holiday.Dates(now)) result.Add(Event(task, spec, d));
                else if (spec.IntervalSchedule is { } interval) foreach (var d in interval.Dates(now)) result.Add(Event(task, spec, d));
                else if (spec.Schedule is { } schedule) foreach (var d in schedule.Dates(now)) result.Add(Event(task, spec, d));
                else if (spec.Date(task, zone, now) is { } date) result.Add(Event(task, spec, date));
            }
        }
        return result.OrderBy(e => e.Date.UtcTicks).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Reconstructs a receipt against current accessible rows, not only the future queue. An independent schedule must prove the exact
    /// original occurrence (including a DST fold). Null when anything changed.
    /// </summary>
    public static DueReminder? Validated(IEnumerable<JsonObject> tasks, string taskId, string specId, string signature, DateTimeOffset? originalAt, TimeZoneInfo zone)
    {
        var task = tasks.FirstOrDefault(t => t.StrOr("id") == taskId);
        if (task is null || Specifications(task, new HashSet<string> { "local" }).FirstOrDefault(s => s.Id == specId) is not { } spec) return null;
        DateTimeOffset? date;
        if (spec.HolidaySchedule is { } holiday) date = originalAt is { } a && holiday.Contains(a) ? a : null;
        else if (spec.IntervalSchedule is { } interval) date = originalAt is { } b && interval.Contains(b) ? b : null;
        else if (spec.Schedule is { } schedule) date = originalAt is { } c && schedule.Contains(c) ? c : null;
        else date = spec.Date(task, zone, DateTimeOffset.UnixEpoch);
        if (date is not { } found) return null;
        var result = Event(task, spec, found);
        return result.HasSignature(signature) ? result : null;
    }

    /// <summary>The next fire dates (strictly after <paramref name="now"/>) for local scheduling, earliest first, at most <paramref name="limit"/>.</summary>
    public static List<DueReminder> Plan(IEnumerable<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone, int limit = 60)
        => Events(tasks, zone, now).Where(e => e.Date > now).Take(Math.Max(0, limit)).ToList();
}
