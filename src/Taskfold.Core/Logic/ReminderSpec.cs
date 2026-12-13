using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// One reminder rule of a task's <c>reminder_specs</c> column. Version 1 uses absolute instants or elapsed minutes relative to the
/// planned time. Version 2 adds independent local calendar schedules; old clients preserve them. Version 3 adds local-only elapsed
/// interval schedules. Version 4 wraps a local schedule with a Time Sensitive presentation; version 5 adds a holiday policy.
/// Unknown rows and additional fields survive edits, backup and sync unchanged: the row is kept verbatim in <see cref="Raw"/>.
/// </summary>
public sealed class ReminderSpec : IEquatable<ReminderSpec>
{
    /// <summary>Id of the default "at planned time" reminder.</summary>
    public const string PlannedId = "00000000-0000-4000-8000-000000000001";
    /// <summary>Most reminders a task keeps.</summary>
    public const int Maximum = 20;

    static readonly string[] Channels = ["local", "push", "email"];

    /// <summary>The row exactly as stored (unknown fields included). Mutate it and re-read the derived values.</summary>
    public JsonObject Raw { get; set; } = new();

    /// <summary>Lowercase id.</summary>
    public string Id => Raw.StrOr("id").ToLowerInvariant();
    /// <summary>True when <c>enabled</c> is missing or the JSON true.</summary>
    public bool Enabled => !Raw.ContainsKey("enabled") || Row.FlagOf(Raw["enabled"]);
    /// <summary>Elapsed minutes of a relative reminder (-10080..10080, whole), otherwise null.</summary>
    public int? Offset => Recurrence.Number(Raw["offset_minutes"], -10080, 10080);
    /// <summary>The instant of an absolute reminder (<c>at</c>).</summary>
    public DateTimeOffset? AbsoluteAt => TruncateMilliseconds(TaskPlanning.Instant(Raw.StrOr("at")));

    /// <summary>Drops sub-millisecond precision (the Swift instant parser works in whole milliseconds).</summary>
    public static DateTimeOffset? TruncateMilliseconds(DateTimeOffset? t)
        => t is { } v ? new DateTimeOffset(v.UtcTicks - v.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero) : null;
    /// <summary><c>relative</c>, <c>absolute</c>, <c>recurring</c> or <c>interval</c> (empty for unknown rows).</summary>
    public string Kind => Raw.StrOr("kind");
    /// <summary>The calendar schedule of a recurring row.</summary>
    public ReminderCalendarSchedule? Schedule => Kind == "recurring" ? ReminderCalendarSchedule.FromRaw(Raw) : null;
    /// <summary>The holiday schedule of a version 5 row (or a Time Sensitive wrapper around one).</summary>
    public ReminderHolidaySchedule? HolidaySchedule
        => Row.Eq(Raw["version"], Row.Num(5)) || (Row.Eq(Raw["version"], Row.Num(4)) && Row.Eq(Raw["schedule_version"], Row.Num(5))) ? ReminderHolidaySchedule.FromRaw(Raw) : null;
    /// <summary>The elapsed-interval schedule of an interval row.</summary>
    public ReminderIntervalSchedule? IntervalSchedule => Kind == "interval" ? ReminderIntervalSchedule.FromRaw(Raw["interval_schedule"] as JsonObject ?? new JsonObject()) : null;
    /// <summary>True for a version 4 Time Sensitive wrapper.</summary>
    public bool TimeSensitive => Row.Eq(Raw["version"], Row.Num(4)) && Raw["presentation"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String && v.GetValue<string>() == "time-sensitive";
    /// <summary>True when the local channel is among the channels.</summary>
    public bool Local => Raw["channels"] is JsonArray a && a.Any(c => Row.TextOf(c) == "local");
    /// <summary>True when the channels are exactly <c>["local"]</c> (the only rows this client may edit).</summary>
    public bool LocallyEditable => Raw["channels"] is JsonArray a && a.Count == 1 && Row.TextOf(a[0]) == "local" && a[0] is JsonValue;

    ReminderSpec() { }
    ReminderSpec(JsonObject raw) { Raw = raw; }

    /// <summary>Validates a stored row and returns the spec, or null for malformed and unsupported rows (callers keep such rows verbatim).</summary>
    public static ReminderSpec? FromRow(JsonNode? row)
    {
        if (row is not JsonObject obj) return null;
        var fields = obj.Clone();
        if (Row.Eq(fields["version"], Row.Num(4)))
        {
            if (!(fields["presentation"] is JsonValue p && p.GetValueKind() == System.Text.Json.JsonValueKind.String && p.GetValue<string>() == "time-sensitive")) return null;
            if (!(new[] { 1, 2, 3, 5 }.Any(v => Row.Eq(fields["schedule_version"], Row.Num(v))))) return null;
            if (!IsLocalOnly(fields["channels"]) || fields.StrOr("id").ToLowerInvariant() == PlannedId) return null;
            var baseRow = fields.Clone();
            baseRow["version"] = fields["schedule_version"]?.DeepClone();
            baseRow.Remove("presentation"); baseRow.Remove("schedule_version");
            if (FromRow(baseRow) is null) return null;
            return new ReminderSpec(fields);
        }
        if (!new[] { 1, 2, 3, 5 }.Any(v => Row.Eq(fields["version"], Row.Num(v))) || !Guid.TryParseExact(fields.StrOr("id"), "D", out _)) return null;
        if (fields.ContainsKey("enabled") && !(fields["enabled"] is JsonValue ev && ev.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) return null;
        if (fields["channels"] is not JsonArray channels || channels.Count == 0 || !channels.All(c => Channels.Contains(Row.TextOf(c)))) return null;
        var spec = new ReminderSpec(fields);
        switch (spec.Kind)
        {
            case "relative":
                if (!Row.Eq(fields["version"], Row.Num(1)) || fields.StrOr("anchor") != "planned" || spec.Offset is null) return null;
                break;
            case "absolute":
                if (!Row.Eq(fields["version"], Row.Num(1)) || spec.AbsoluteAt is null || Civil.Zone(fields.StrOr("time_zone")) is null) return null;
                break;
            case "recurring":
                if (!(Row.Eq(fields["version"], Row.Num(2)) || Row.Eq(fields["version"], Row.Num(5))) || !IsLocalOnly(fields["channels"]) || spec.Schedule is null) return null;
                if (Row.Eq(fields["version"], Row.Num(5)) && spec.HolidaySchedule is null) return null;
                break;
            case "interval":
                if (!Row.Eq(fields["version"], Row.Num(3)) || !IsLocalOnly(fields["channels"]) || spec.IntervalSchedule is null) return null;
                break;
            default: return null;
        }
        if (spec.Id == PlannedId && (spec.Kind != "relative" || spec.Offset != 0)) return null;
        return spec;
    }

    static bool IsLocalOnly(JsonNode? channels) => channels is JsonArray a && a.Count == 1 && a[0] is JsonValue && Row.TextOf(a[0]) == "local";

    static ReminderSpec Build(JsonObject row) => FromRow(row) ?? throw new ArgumentException("The reminder settings are not a supported reminder row.");

    /// <summary>A reminder <paramref name="minutes"/> after (negative: before) the planned time.</summary>
    public static ReminderSpec Relative(int minutes, string? id = null, bool enabled = true)
        => Build(new JsonObject
        {
            ["version"] = Row.Num(1), ["id"] = id ?? Rec.NewId(), ["kind"] = "relative", ["anchor"] = "planned", ["offset_minutes"] = Row.Num(minutes),
            ["channels"] = new JsonArray("local"), ["enabled"] = enabled,
        });

    /// <summary>A reminder at a fixed instant; <paramref name="zone"/> is the IANA zone it was authored in (UTC when null).</summary>
    public static ReminderSpec Absolute(DateTimeOffset at, string? id = null, string? zone = null)
        => Build(new JsonObject
        {
            ["version"] = Row.Num(1), ["id"] = id ?? Rec.NewId(), ["kind"] = "absolute", ["at"] = Wire.Instant(at), ["time_zone"] = zone ?? "UTC",
            ["channels"] = new JsonArray("local"), ["enabled"] = true,
        });

    /// <summary>An independent calendar reminder.</summary>
    public static ReminderSpec Recurring(ReminderCalendarSchedule schedule, string? id = null, bool enabled = true)
    {
        var raw = schedule.Raw;
        raw["version"] = Row.Num(2); raw["id"] = id ?? Rec.NewId(); raw["kind"] = "recurring"; raw["channels"] = new JsonArray("local"); raw["enabled"] = enabled;
        return Build(raw);
    }

    /// <summary>An elapsed-interval reminder.</summary>
    public static ReminderSpec Interval(ReminderIntervalSchedule schedule, string? id = null, bool enabled = true)
        => Build(new JsonObject
        {
            ["version"] = Row.Num(3), ["id"] = id ?? Rec.NewId(), ["kind"] = "interval", ["channels"] = new JsonArray("local"), ["enabled"] = enabled,
            ["interval_schedule"] = schedule.Raw,
        });

    /// <summary>Identity used to refuse duplicates: kind plus the schedule's semantic fields (UTF-8 length framed).</summary>
    public string SemanticKey
    {
        get
        {
            static string Frame(IEnumerable<string> fields) => string.Concat(fields.Select(f => System.Text.Encoding.UTF8.GetByteCount(f).ToString(CultureInfo.InvariantCulture) + ":" + f));
            if (HolidaySchedule is { } h) return "holidays|" + Frame(h.SemanticFields);
            if (IntervalSchedule is { } i) return "interval|" + Frame(i.SemanticFields);
            if (Schedule is { } s) return "recurring|" + Frame(s.SemanticFields);
            return Kind + "|" + (Kind == "relative" ? (Offset ?? 0).ToString(CultureInfo.InvariantCulture) : AbsoluteAt is { } a ? ReminderClock.Milliseconds(a).ToString(CultureInfo.InvariantCulture) : "");
        }
    }

    /// <summary>Chip text of the reminder. An absolute reminder is shown in its own authored zone (see <see cref="LabelIn"/>).</summary>
    public string Label => LabelIn(Civil.Zone(Raw.StrOr("time_zone")) ?? TimeZoneInfo.Utc);

    /// <summary>Chip text; <paramref name="zone"/> only affects the display of an absolute reminder's date.</summary>
    public string LabelIn(TimeZoneInfo zone)
    {
        if (HolidaySchedule is { } h) return h.Base.Summary + " · " + h.Base.Time + (h.Policy.Mode == ReminderHolidayMode.Skip ? " · skip holidays" : " · move around holidays");
        if (IntervalSchedule is { } i) return i.Summary;
        if (Schedule is { } s) return s.Summary + " · " + s.Time;
        if (Kind == "absolute" && AbsoluteAt is { } date)
            { var local = TimeZoneInfo.ConvertTime(date, zone); return local.ToString("MMM d, yyyy 'at'", CultureInfo.InvariantCulture) + " " + TimeFormat.Short(local.DateTime); }
        if (Offset is not { } offset) return "Unsupported reminder";
        if (offset == 0) return "At planned time";
        return $"{Math.Abs(offset)} min {(offset < 0 ? "before" : "after")}";
    }

    /// <summary>The next fire date (schedules) or the single fire date (absolute, relative to the plan), or null.</summary>
    public DateTimeOffset? Date(JsonObject task, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (HolidaySchedule is { } h) return h.Dates(now, 1).FirstOrDefault() is var a && a != default ? a : null;
        if (IntervalSchedule is { } i) return i.Dates(now, 1).FirstOrDefault() is var b && b != default ? b : null;
        if (Schedule is { } s) return s.Dates(now, 1).FirstOrDefault() is var c && c != default ? c : null;
        if (Kind == "absolute") return AbsoluteAt;
        if (PlannedDate(task, zone) is not { } anchor || Offset is not { } offset) return null;
        return anchor.AddMinutes(offset);
    }

    /// <summary>The planned time reminders are relative to: the task start, or 08:00 of a date-only task's day.</summary>
    public static DateTimeOffset? PlannedDate(JsonObject task, TimeZoneInfo zone)
    {
        if (task.StrOr("due_time").Length > 0) return TruncateMilliseconds(TaskPlanning.Start(task, zone));
        if (Civil.Parse(task.StrOr("due_date")) is not { } day) return null;
        return ReminderCalendarSchedule.WallInstant(ReminderCivilDay.From(day), 8, 0, zone);
    }

    /// <summary>The task's reminder rows (deep copies; empty when the column is missing or not an array).</summary>
    public static List<JsonNode?> Rows(JsonObject task) => Row.ListOf(task["reminder_specs"]).Select(r => r?.DeepClone()).ToList();

    static JsonArray ToArray(IEnumerable<JsonNode?> rows) { var a = new JsonArray(); foreach (var r in rows) a.Add(r?.DeepClone()); return a; }

    static bool IdIs(JsonNode? row, string id) => row is JsonObject o && o.StrOr("id").ToLowerInvariant() == id;

    /// <summary>True when the planned-time reminder is on (no rows at all means the default, which is on).</summary>
    public static bool PlannedEnabled(JsonObject task)
    {
        var rows = Rows(task);
        return rows.Count == 0 || rows.Any(r => FromRow(r) is { } spec && spec.Id == PlannedId && spec.Enabled && spec.Local);
    }

    /// <summary>Turns the planned-time reminder on or off in place (an explicit opt-out is a stored disabled row). False when refused.</summary>
    public static bool SetPlanned(bool enabled, JsonObject task)
    {
        var rows = Rows(task);
        if (enabled && Duplicates(Relative(0, PlannedId), rows, PlannedId)) return false;
        var index = rows.FindIndex(r => IdIs(r, PlannedId));
        if (index >= 0 && FromRow(rows[index]) is { LocallyEditable: true } spec)
        {
            spec.Raw["enabled"] = enabled; spec.Raw.Remove(ReminderAutomatic.Placeholder); rows[index] = spec.Raw;
        }
        else if (index < 0 && rows.Count < Maximum) rows.Add(Relative(0, PlannedId, enabled).Raw);
        else return false;
        task["reminder_specs"] = ToArray(rows);
        return true;
    }

    /// <summary>True when an equivalent enabled local reminder is already present.</summary>
    public static bool Duplicates(ReminderSpec spec, IEnumerable<JsonNode?> rows, string? excluding = null)
    {
        if (!(spec.Enabled && spec.Local)) return false;
        return rows.Select(FromRow).Where(o => o is not null).Any(other =>
            (excluding is null || other!.Id != excluding) && other!.Enabled && other.Local && other.Kind == spec.Kind && other.SemanticKey == spec.SemanticKey);
    }

    /// <summary>Adds a reminder to the task in place (materialising the legacy default first). False when refused.</summary>
    public static bool Append(ReminderSpec spec, JsonObject task)
    {
        var values = Rows(task);
        if (values.Count == 0) values = [ReminderAutomatic.LegacyPlaceholder];
        if (values.Count >= Maximum || values.Any(r => IdIs(r, spec.Id)) || Duplicates(spec, values)) return false;
        values.Add(spec.Raw.Clone());
        task["reminder_specs"] = ToArray(values);
        return true;
    }

    /// <summary>
    /// Replace current supported settings while retaining extensions of both the row and its calendar rule. Old known rule fields
    /// cannot leak into a new rule.
    /// </summary>
    public ReminderSpec MergingSettings(ReminderSpec replacement)
    {
        var result = new ReminderSpec(Raw.Clone());
        foreach (var (key, value) in replacement.Raw) result.Raw[key] = value?.DeepClone();
        if (Kind == "recurring" && replacement.Kind == "recurring")
        {
            string[] known = ["type", "interval", "daysOfWeek", "dayOfMonth", "daysOfMonth", "monthOfYear", "weekday", "weekdayOrdinal", "count", "endDate", "fromCompletion"];
            var pattern = (replacement.Raw["recurrence"] as JsonObject)?.Clone() ?? new JsonObject();
            if (Raw["recurrence"] is JsonObject old) foreach (var (key, value) in old) if (!known.Contains(key)) pattern[key] = value?.DeepClone();
            result.Raw["recurrence"] = pattern;
        }
        if (Kind == "interval" && replacement.Kind == "interval")
        {
            var payload = (replacement.Raw["interval_schedule"] as JsonObject)?.Clone() ?? new JsonObject();
            string[] known = ["start_ms", "every_minutes", "count", "until_ms"];
            if (Raw["interval_schedule"] is JsonObject old) foreach (var (key, value) in old) if (!known.Contains(key)) payload[key] = value?.DeepClone();
            result.Raw["interval_schedule"] = payload;
        }
        if (Raw.ContainsKey("holiday_policy") && replacement.Raw["holiday_policy"] is JsonObject { Count: > 0 } replacementPolicy)
        {
            string[] known = ["version", "year", "dates", "source", "region", "digest", "mode", "avoid_weekends"];
            var payload = replacementPolicy.Clone();
            if (Raw["holiday_policy"] is JsonObject old) foreach (var (key, value) in old) if (!known.Contains(key)) payload[key] = value?.DeepClone();
            result.Raw["holiday_policy"] = payload;
        }
        return result;
    }

    /// <summary>
    /// Rows a recurring task's next occurrence inherits: one-off absolute reminders are dropped; when nothing is left the planned-time
    /// reminder is kept as an explicit opt-out. Unparseable (unknown) rows are kept.
    /// </summary>
    public static JsonArray SuccessorRows(IEnumerable<JsonNode?> rows)
    {
        var all = rows.ToList();
        if (all.Count == 0) return [];
        var kept = all.Where(r => FromRow(r)?.Kind != "absolute").ToList();
        return kept.Count == 0 ? new JsonArray(Relative(0, PlannedId, false).Raw) : ToArray(kept);
    }

    /// <summary>Version 4 wraps an otherwise validated local schedule in a Time Sensitive presentation. Null when refused.</summary>
    public ReminderSpec? SettingTimeSensitive(bool value)
    {
        var fields = Raw.Clone();
        if (TimeSensitive) fields["version"] = fields["schedule_version"]?.DeepClone();
        fields.Remove("presentation"); fields.Remove("schedule_version");
        if (FromRow(fields) is not { } baseSpec) return null;
        if (!value) return baseSpec;
        if (!baseSpec.LocallyEditable || baseSpec.Id == PlannedId) return null;
        fields["schedule_version"] = fields["version"]?.DeepClone(); fields["version"] = Row.Num(4);
        fields["presentation"] = "time-sensitive";
        return FromRow(fields);
    }

    /// <summary>Sets or removes the holiday policy (null removes it). Null when refused.</summary>
    public ReminderSpec? SettingHolidayPolicy(ReminderHolidayPolicy? policy)
    {
        var sensitive = TimeSensitive;
        if (SettingTimeSensitive(false) is not { } baseSpec) return null;
        var fields = baseSpec.Raw.Clone();
        if (policy is not null)
        {
            if (baseSpec.Kind != "recurring" || !baseSpec.LocallyEditable) return null;
            var payload = (fields["holiday_policy"] as JsonObject)?.Clone() ?? new JsonObject();
            if (policy.Origin is null) payload.Remove("origin");
            // Loaded later years belong to the calendar being set, never to a replaced one.
            payload.Remove(ReminderHolidayPolicy.LaterYearsKey);
            foreach (var (key, value) in policy.Raw)
            {
                if (key == "origin" && policy.Origin is { } origin && payload[key] is JsonObject previous && CountryHolidayOrigin.FromRaw(previous) == origin)
                {
                    var preserved = previous.Clone();
                    if (value is JsonObject updates) foreach (var (field, updated) in updates) preserved[field] = updated?.DeepClone();
                    payload[key] = preserved;
                }
                else payload[key] = value?.DeepClone();
            }
            fields["version"] = Row.Num(5); fields["holiday_policy"] = payload;
        }
        else
        {
            if (Row.Eq(fields["version"], Row.Num(5))) fields["version"] = Row.Num(2);
            fields.Remove("holiday_policy");
        }
        return FromRow(fields)?.SettingTimeSensitive(sensitive);
    }

    /// <inheritdoc />
    public bool Equals(ReminderSpec? other) => other is not null && Row.Eq(Raw, other.Raw);
    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as ReminderSpec);
    /// <inheritdoc />
    public override int GetHashCode() => Id.GetHashCode();
}
