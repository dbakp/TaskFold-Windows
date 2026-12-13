using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>How a stored reminder row is presented in the task's reminder list.</summary>
public enum ReminderRowKind
{
    /// <summary>The built-in "at planned time" reminder (a toggle, not a list entry).</summary>
    Planned,
    /// <summary>A local reminder of version 1, 2, 3, 4 or 5 that can be edited here.</summary>
    Editable,
    /// <summary>A reminder with another delivery channel; kept verbatim, deliverable only elsewhere.</summary>
    OtherChannel,
    /// <summary>An arrive/leave reminder (version 6 or 7) or a place request: set on another device, shown read-only.</summary>
    Location,
    /// <summary>A row this version does not understand; kept verbatim.</summary>
    Unsupported,
}

/// <summary>One reminder row as the editor lists it. <see cref="Index"/> is the position in <c>reminder_specs</c>.</summary>
public sealed record ReminderRowView(int Index, ReminderRowKind Kind, string Id, string Label, string Status, bool Enabled, ReminderSpec? Spec);

/// <summary>Reads the rows of a task's <c>reminder_specs</c> for the editor (Swift <c>TaskReminderEditor</c> list and its <c>status</c>).</summary>
public static class ReminderRows
{
    /// <summary>True for a row of kind <c>location</c> (versions 6 and 7) or <c>place_request</c> (version 1).</summary>
    public static bool IsLocation(JsonNode? row)
        => row is JsonObject o && Row.TextOf(o["kind"]) is "location" or "place_request";

    /// <summary>"Arrive at Home · set on another device" and the second line ("Once" / "Every visit").</summary>
    public static (string Label, string Detail) LocationText(JsonObject raw)
    {
        var arrive = true; string? name = null; var repeats = false;
        if (raw.StrOr("kind") == "place_request" && raw["place_request"] is JsonObject request)
        {
            arrive = request.StrOr("transition") != "leave"; name = request.Str("name"); repeats = Row.FlagOf(request["repeats"]);
        }
        else if (raw["location_reference"] is JsonObject reference)
        {
            arrive = reference.StrOr("transition") != "leave"; name = raw.Str("requested_name"); repeats = Row.FlagOf(reference["repeats"]);
        }
        var place = string.IsNullOrEmpty(name) ? "a place" : name;
        return ((arrive ? "Arrive at " : "Leave ") + place + " · set on another device", repeats ? "Every visit" : "Once");
    }

    /// <summary>
    /// The list of the task's reminders (the planned-time row included, as <see cref="ReminderRowKind.Planned"/>).
    /// The status line is the Mac's: "Off", "This reminder time has passed", "Next · …".
    /// </summary>
    public static List<ReminderRowView> Describe(JsonObject task, TimeZoneInfo zone, DateTimeOffset now)
    {
        var result = new List<ReminderRowView>();
        var rows = ReminderSpec.Rows(task);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (IsLocation(row))
            {
                var (label, detail) = LocationText((JsonObject)row!);
                result.Add(new ReminderRowView(i, ReminderRowKind.Location, ((JsonObject)row!).StrOr("id"), label, detail, Row.FlagOf(((JsonObject)row!)["enabled"]), null));
                continue;
            }
            var spec = ReminderSpec.FromRow(row);
            if (spec is null)
            {
                result.Add(new ReminderRowView(i, ReminderRowKind.Unsupported, (row as JsonObject)?.StrOr("id") ?? "", "Unsupported reminder", "Its original settings are kept when you save this task.", false, null));
                continue;
            }
            var kind = spec.Id == ReminderSpec.PlannedId ? ReminderRowKind.Planned : spec.LocallyEditable ? ReminderRowKind.Editable : ReminderRowKind.OtherChannel;
            result.Add(new ReminderRowView(i, kind, spec.Id, spec.LabelIn(zone), Status(spec, task, zone, now), spec.Enabled, spec));
        }
        return result;
    }

    /// <summary>The status line under a reminder.</summary>
    public static string Status(ReminderSpec spec, JsonObject task, TimeZoneInfo zone, DateTimeOffset now)
    {
        var suffix = spec.TimeSensitive ? " · Time Sensitive" : "";
        if (!spec.Enabled) return "Off" + suffix;
        if (spec.HolidaySchedule is { } holiday && holiday.Policy.Origin is null && holiday.Base.Dates(now, 1).Count > 0
            && ReminderCivilDay.Current(now, holiday.Base.Zone) is { } today && today > holiday.Policy.LastDay)
            return "Review holiday dates to continue beyond " + holiday.Policy.LastDay.Year.ToString(CultureInfo.InvariantCulture) + suffix;
        if (spec.Date(task, zone, now) is not { } date)
            return (spec.Kind is "recurring" or "interval" ? "This schedule has ended" : "Waiting for a planned date") + suffix;
        if (date <= now) return "This reminder time has passed" + suffix;
        var time = Format(date, zone);
        if (spec.IntervalSchedule is not null) return "Next · " + time + " · elapsed time" + suffix;
        if (spec.Schedule is { } schedule) return "Next · " + Format(date, schedule.Zone) + " · " + schedule.TimeZoneId + suffix;
        return (spec.Kind == "absolute" ? "Fixed instant · " + time + " · shown in your current time zone" : "Next · " + time) + suffix;
    }

    static string Format(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return local.ToString("MMM d, yyyy", CultureInfo.InvariantCulture) + ", " + TimeFormat.Short(local.DateTime);
    }
}

/// <summary>
/// The state of the add/edit reminder sheet (Swift <c>ReminderSpecEditor</c>): what the controls hold, the schedules they describe
/// and the row <see cref="Build"/> saves. Pure; the view only binds to it.
/// </summary>
public sealed class ReminderDraft
{
    /// <summary>Kinds in the order the picker lists them: "From plan", "Fixed time", "Repeats", "Interval".</summary>
    public static readonly string[] Kinds = ["relative", "absolute", "recurring", "interval"];
    /// <summary>Picker names of <see cref="Kinds"/>.</summary>
    public static readonly string[] KindNames = ["From plan", "Fixed time", "Repeats", "Interval"];
    /// <summary>Repeat phrases the suggestion menu offers.</summary>
    public static readonly string[] RepeatSuggestions = ["every day", "every weekdays", "every saturday", "every month on last friday", "every year on january 1"];
    /// <summary>Interval choices the suggestion menu offers (minutes).</summary>
    public static readonly int[] IntervalSuggestions = [15, 30, 60, 120, 1440];

    /// <summary>The row being edited (a fresh "10 minutes before" row for a new reminder).</summary>
    public ReminderSpec Original { get; }
    /// <summary>True when the reminder is being added.</summary>
    public bool IsNew { get; }
    /// <summary>relative, absolute, recurring or interval.</summary>
    public string Kind { get; set; }
    /// <summary>Whole minutes of a relative reminder (0..10080).</summary>
    public int Minutes { get; set; }
    /// <summary>True when a relative reminder is before the planned time.</summary>
    public bool Before { get; set; }
    /// <summary>Fixed instant, first interval alert, or (in <see cref="SourceZone"/>) the first day of a repeat.</summary>
    public DateTimeOffset Date { get; set; }
    /// <summary>Delivery on or off.</summary>
    public bool Enabled { get; set; }
    /// <summary>Time Sensitive presentation.</summary>
    public bool TimeSensitive { get; set; }
    /// <summary>The repeat phrase ("every saturday").</summary>
    public string RepeatText { get; set; }
    /// <summary>Wall clock <c>HH:mm</c> of a repeat in <see cref="SourceZone"/>.</summary>
    public string RepeatTime { get; set; }
    /// <summary>IANA zone a repeat keeps its clock time in.</summary>
    public string SourceZone { get; set; }
    /// <summary>Interval minutes as typed.</summary>
    public string IntervalText { get; set; }
    /// <summary>True when the number of interval alerts is limited.</summary>
    public bool LimitedCount { get; set; }
    /// <summary>Alert limit as typed.</summary>
    public string CountText { get; set; }
    /// <summary>True when the interval has an end.</summary>
    public bool LimitedEnd { get; set; }
    /// <summary>Last allowed alert.</summary>
    public DateTimeOffset End { get; set; }
    /// <summary>Holiday policy a repeat carries (kept as stored; reviewed on the Mac).</summary>
    public ReminderHolidayPolicy? HolidayPolicy { get; set; }

    readonly string originalKind;

    ReminderDraft(ReminderSpec spec, bool isNew, TimeZoneInfo device, DateTimeOffset now)
    {
        Original = spec; IsNew = isNew; originalKind = spec.Kind;
        Kind = spec.Kind;
        Minutes = Math.Abs(spec.Offset ?? -10);
        Before = (spec.Offset ?? -10) <= 0;
        var initialZone = spec.Schedule?.TimeZoneId ?? ReminderTimeZones.SourceIdentifier(device);
        SourceZone = initialZone;
        var source = Civil.Zone(initialZone) ?? TimeZoneInfo.Utc;
        var initial = spec.AbsoluteAt ?? now.AddHours(1);
        Date = spec.Schedule is { } sched && ReminderCivilDay.Parse(sched.StartDay) is { } startDay
            ? ReminderCalendarSchedule.WallInstant(startDay, 12, 0, source) ?? initial
            : spec.IntervalSchedule?.Start ?? initial;
        var local = TimeZoneInfo.ConvertTime(initial, source);
        RepeatTime = spec.Schedule?.Time ?? $"{local.Hour:00}:{local.Minute:00}";
        RepeatText = spec.Schedule?.Expression ?? "every week";
        HolidayPolicy = spec.HolidaySchedule?.Policy;
        TimeSensitive = spec.TimeSensitive;
        Enabled = spec.Enabled;
        var interval = spec.IntervalSchedule;
        IntervalText = (interval?.IntervalMinutes ?? 30).ToString(CultureInfo.InvariantCulture);
        LimitedCount = interval?.Count is not null;
        CountText = (interval?.Count ?? 5).ToString(CultureInfo.InvariantCulture);
        LimitedEnd = interval?.Until is not null;
        End = interval?.Until ?? (interval?.Start ?? initial).AddDays(1);
        if (Array.IndexOf(Kinds, Kind) < 0) Kind = "relative";
    }

    /// <summary>A draft for a new reminder (defaults to 10 minutes before the plan, as the Mac does).</summary>
    public static ReminderDraft New(TimeZoneInfo device, DateTimeOffset now) => new(ReminderSpec.Relative(-10), true, device, now);

    /// <summary>A draft for an existing, locally editable reminder.</summary>
    public static ReminderDraft Editing(ReminderSpec spec, TimeZoneInfo device, DateTimeOffset now) => new(spec, false, device, now);

    TimeZoneInfo Zone => Civil.Zone(SourceZone) ?? TimeZoneInfo.Utc;

    /// <summary>The civil day of <see cref="Date"/> in the repeat's zone.</summary>
    public string StartDay => (ReminderCivilDay.Current(Date, Zone) ?? ReminderCivilDay.From(DateOnly.FromDateTime(Date.UtcDateTime))).Key;

    /// <summary>The calendar schedule the controls describe, or null while the rule is not understood.</summary>
    public ReminderCalendarSchedule? RecurringSchedule
        => ReminderCalendarSchedule.Make(RepeatText, RepeatTime, StartDay, SourceZone);

    /// <summary>The interval schedule the controls describe, or null while a number is out of range.</summary>
    public ReminderIntervalSchedule? IntervalSchedule
    {
        get
        {
            if (!int.TryParse(IntervalText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)) return null;
            int? count = null;
            if (LimitedCount)
            {
                if (!int.TryParse(CountText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var c)) return null;
                count = c;
            }
            return ReminderIntervalSchedule.Create(Date, minutes, count, LimitedEnd ? End : null);
        }
    }

    /// <summary>Upcoming repeat alerts (the holiday policy applied).</summary>
    public List<DateTimeOffset> CalendarDates(DateTimeOffset now, int limit)
    {
        if (RecurringSchedule is not { } schedule) return [];
        if (HolidayPolicy is { } policy)
        {
            var fields = schedule.Raw; fields["holiday_policy"] = policy.Raw;
            return ReminderHolidaySchedule.FromRaw(fields)?.Dates(now, limit) ?? [];
        }
        return schedule.Dates(now, limit);
    }

    /// <summary>True when Done may be pressed (the Mac disables it otherwise).</summary>
    public bool CanSave(DateTimeOffset now) => Kind switch
    {
        "absolute" => !Enabled || Date > now,
        "recurring" => RecurringSchedule is not null && (!Enabled || CalendarDates(now, 1).Count > 0),
        "interval" => IntervalSchedule is { } s && (!Enabled || s.Dates(now, 1).Count > 0),
        _ => true,
    };

    /// <summary>Moves the repeat's first day to the same civil day in another zone; throws <see cref="ReminderZoneException"/> when that day does not exist there.</summary>
    public void ChooseZone(string zone)
    {
        Date = ReminderTimeZones.MovingCivilDay(Date, SourceZone, zone);
        SourceZone = zone;
    }

    /// <summary>The row to save, or the message the Mac shows when it is refused.</summary>
    public (ReminderSpec? Spec, string? Error) Build(DateTimeOffset now, TimeZoneInfo device)
    {
        if (Kind == "absolute" && Enabled && Date <= now) return (null, "Choose a future time, or turn this reminder off.");
        ReminderSpec changed;
        if (Kind == "interval")
        {
            if (IntervalSchedule is not { } schedule || (Enabled && schedule.Dates(now, 1).Count == 0)) return (null, "Choose a valid interval with a future alert, or turn delivery off.");
            changed = ReminderSpec.Interval(schedule, Original.Id, Enabled);
        }
        else if (Kind == "recurring")
        {
            if (RecurringSchedule is not { } schedule || (Enabled && CalendarDates(now, 1).Count == 0)) return (null, "Choose a valid calendar rule with a future occurrence.");
            changed = ReminderSpec.Recurring(schedule, Original.Id, Enabled);
        }
        else if (Kind == "absolute") changed = ReminderSpec.Absolute(Date, Original.Id, ReminderTimeZones.SourceIdentifier(device));
        else changed = ReminderSpec.Relative(Before ? -Minutes : Minutes, Original.Id, Enabled);

        // A different kind starts from a clean row (nothing of the old kind's fields lingers); the same kind keeps unknown extensions.
        var spec = !IsNew && Kind == originalKind ? Original.MergingSettings(changed) : changed;
        spec.Raw["enabled"] = Enabled;
        const string refused = "This reminder cannot use the selected presentation. Cancel and reopen its settings.";
        if (spec.SettingHolidayPolicy(Kind == "recurring" ? HolidayPolicy : null) is not { } calendar || calendar.SettingTimeSensitive(TimeSensitive) is not { } presented)
            return (null, refused);
        return (presented, null);
    }

    /// <summary>Applies a finished spec to a task's <c>reminder_specs</c>: replaces the row in place, or appends a new one. Returns the refusal message, or null.</summary>
    public static string? Apply(ReminderSpec spec, JsonObject task, int? index)
    {
        var rows = ReminderSpec.Rows(task);
        var current = rows.Count == 0 ? [ReminderSpec.Relative(0, ReminderSpec.PlannedId).Raw.Clone()] : rows;
        if (ReminderSpec.Duplicates(spec, current, index is null ? null : spec.Id))
            return "A reminder is already enabled for this time. Choose another time or turn the existing reminder off.";
        if (index is { } i)
        {
            if (!rows.IndexInRange(i) || !(rows[i] is JsonObject old && old.StrOr("id").ToLowerInvariant() == spec.Id))
                return "This reminder changed. Cancel and reopen it to refresh the settings.";
            rows[i] = spec.Raw;
            var array = new JsonArray();
            foreach (var r in rows) array.Add(r?.DeepClone());
            task["reminder_specs"] = array;
            return null;
        }
        return ReminderSpec.Append(spec, task) ? null : "This task has reached its reminder limit. Delete a reminder before adding another.";
    }

    /// <summary>Removes the row at <paramref name="index"/>; when nothing is left an explicit opt-out of the planned-time reminder is stored (as the Mac does).</summary>
    public static void Remove(JsonObject task, int index)
    {
        var rows = ReminderSpec.Rows(task);
        if (!rows.IndexInRange(index)) return;
        rows.RemoveAt(index);
        if (rows.Count == 0) rows.Add(ReminderSpec.Relative(0, ReminderSpec.PlannedId, false).Raw);
        var array = new JsonArray();
        foreach (var r in rows) array.Add(r?.DeepClone());
        task["reminder_specs"] = array;
    }
}

static class ReminderListExtensions
{
    public static bool IndexInRange<T>(this List<T> list, int index) => index >= 0 && index < list.Count;
}
