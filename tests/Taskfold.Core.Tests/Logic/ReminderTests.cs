using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static Taskfold.Core.Tests.RT;

namespace Taskfold.Core.Tests;

/// <summary>Port of the pure parts of ReminderTests.swift (scheduler, notification centre, workspace-route and Snapshot tests are skipped).</summary>
public class ReminderTests
{
    static DateTimeOffset Date(string iso) => At(iso);
    static int Hour(DateTimeOffset d, TimeZoneInfo z) => TimeZoneInfo.ConvertTime(d, z).Hour;
    static int Minute(DateTimeOffset d, TimeZoneInfo z) => TimeZoneInfo.ConvertTime(d, z).Minute;
    static string Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    static JsonArray Arr(params ReminderSpec[] specs) { var a = new JsonArray(); foreach (var s in specs) a.Add(s.Raw.Clone()); return a; }
    static JsonObject WithKey(JsonObject o, string key, JsonNode? value) { var c = o.Clone(); c[key] = value; return c; }
    static bool Same(IEnumerable<DueReminder> a, IEnumerable<DueReminder> b) => a.SequenceEqual(b);

    class Defaults : IReminderDefaults
    {
        readonly Dictionary<string, object> values = new();
        public string? GetString(string key) => values.TryGetValue(key, out var v) ? v as string : null;
        public bool GetBool(string key) => values.TryGetValue(key, out var v) && v is true;
        public bool Has(string key) => values.ContainsKey(key);
        public void Set(string key, string value) => values[key] = value;
        public void Set(string key, bool value) => values[key] = value;
    }

    [Fact]
    public void StableDigestEncodingMatchesLegacyForEveryByte()
    {
        var values = new List<string> { "", "abc", "é", "é", "\0\n\r\t\"\\", string.Concat(Enumerable.Repeat("👩🏽‍💻", 10000)) };
        values.AddRange(Enumerable.Range(0, 2048).Select(i => $"widget-signature-{i}|2026-10-27T10:00:00Z|\0|café"));
        var seen = new HashSet<byte>();
        var actual = values.Select(DueReminder.Digest).ToList();
        for (var i = 0; i < values.Count; i++)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(values[i]));
            foreach (var b in bytes) seen.Add(b);
            Assert.Equal(Hex(values[i]), actual[i]);
            Assert.Equal(64, actual[i].Length);
        }
        Assert.Equal(256, seen.Count);
        Assert.NotEqual(actual[2], actual[3]);
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", actual[0]);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", actual[1]);
    }

    [Fact]
    public void CompletionCycleInvalidatesOldNotificationWithoutChangingItsPlannedTime()
    {
        var row = Task();
        var first = Events(row).First();
        row["completion_version"] = Row.Num(0);
        Assert.Equal(first.Signature, Events(row).First().Signature);
        row["title"] = "Unrelated edit";
        Assert.Contains(Events(row), e => e.TaskId == first.TaskId && e.SpecId == first.SpecId && e.HasSignature(first.Signature));
        row["completion_version"] = Row.Num(2);
        var next = Events(row).First();
        Assert.Equal(first.Date, next.Date);
        Assert.NotEqual(first.Signature, next.Signature);
        Assert.False(next.HasSignature(first.Signature));
        Assert.Equal(next.RequestIdentifier("account"), first.RequestIdentifier("account"));
    }

    [Fact]
    public void LegacyPreferenceIsScopedAndDisablingDoesNotAffectAnotherAccount()
    {
        var defaults = new Defaults();
        defaults.Set("remindersEnabled", true);
        Assert.False(ReminderPreferences.Enabled("", defaults));
        Assert.True(ReminderPreferences.Enabled("FIRST", defaults));
        Assert.True(ReminderPreferences.Enabled("first", defaults));
        Assert.False(ReminderPreferences.Enabled("second", defaults));
        defaults.Set(ReminderPreferences.Key("second"), true);
        defaults.Set(ReminderPreferences.Key("first"), false);
        Assert.False(ReminderPreferences.Enabled("first", defaults));
        Assert.True(ReminderPreferences.Enabled("second", defaults));
    }

    [Fact]
    public void ReservedPlannedIdentityRequiresZeroRelativeOffset()
    {
        var reserved = ReminderSpec.Relative(0, ReminderSpec.PlannedId).Raw;
        reserved["offset_minutes"] = Row.Num(5);
        Assert.Null(ReminderSpec.FromRow(reserved));
    }

    [Fact]
    public void AddingDuplicateReminderDoesNotMutateTheTask()
    {
        var row = Task();
        var original = row.Clone();
        Assert.False(ReminderSpec.Append(ReminderSpec.Relative(0), row)); Assert.True(Row.Eq(row, original));
        Assert.True(ReminderSpec.Append(ReminderSpec.Relative(-10), row));
        var saved = row.Clone();
        Assert.False(ReminderSpec.Append(ReminderSpec.Relative(-10), row)); Assert.True(Row.Eq(row, saved));
        var disabled = ReminderSpec.Relative(-10); disabled.Raw["enabled"] = false;
        Assert.True(ReminderSpec.Append(disabled, row));
    }

    [Fact]
    public void PlannedToggleCannotEnableDuplicateZeroOffsetAndOverLimitRowsAreBounded()
    {
        var row = Task(); ReminderSpec.SetPlanned(false, row);
        Assert.True(ReminderSpec.Append(ReminderSpec.Relative(0), row));
        var saved = row.Clone(); Assert.False(ReminderSpec.SetPlanned(true, row)); Assert.True(Row.Eq(row, saved));
        row["reminder_specs"] = Arr(Enumerable.Range(0, 25).Select(i => ReminderSpec.Relative(i)).ToArray());
        Assert.Equal(20, Events(row).Count);
    }

    [Fact]
    public void MultipleAbsoluteAndRelativeRemindersFollowDifferentAnchors()
    {
        var absolute = ReminderSpec.Absolute(Now.AddSeconds(7200));
        var first = ReminderSpec.Relative(-30);
        var row = Task("task", first, ReminderSpec.Relative(15), absolute);
        var initial = Events(row);
        Assert.Equal(3, initial.Count);
        var anchor = TaskPlanning.Start(row, Copenhagen)!.Value;
        Assert.Equal(anchor.AddSeconds(-1800), initial.First(e => e.SpecId == first.Id).Date);
        row["due_date"] = "2026-10-26";
        var moved = Events(row);
        Assert.Equal(absolute.AbsoluteAt, moved.First(e => e.SpecId == absolute.Id).Date);
        Assert.NotEqual(initial.Last().Date, moved.Last().Date);
        Assert.Equal(3, moved.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void UndatedTaskRetainsRelativeButSchedulesAbsoluteAndCompletionCancelsAll()
    {
        var row = Task("task", ReminderSpec.Relative(-10), ReminderSpec.Absolute(Now.AddSeconds(3600)));
        row["due_date"] = null; row["due_time"] = null;
        Assert.Single(DueReminder.Plan([row], Now, Copenhagen));
        Assert.Equal(2, ReminderSpec.Rows(row).Count);
        row["completed"] = true;
        Assert.Empty(Events(row));
    }

    [Fact]
    public void DateOnlyEightAMOffsetsAndPassedEventsRemainEligibleForSnooze()
    {
        var row = Task("task", ReminderSpec.Relative(-60), ReminderSpec.Relative(30));
        row["due_time"] = null;
        var events = Events(row);
        Assert.Equal([7, 8], events.Select(e => Hour(e.Date, Copenhagen)));
        Assert.Equal(30, Minute(events[1].Date, Copenhagen));
        Assert.Empty(DueReminder.Plan([row], events[1].Date, Copenhagen));
        Assert.Equal(2, Events(row).Count);
    }

    [Fact]
    public void FixedSecondDSTFoldAndElapsedOffsetArePreservedAcrossTravel()
    {
        var row = Task("task", ReminderSpec.Relative(-30));
        row["due_time"] = "02:30"; row["time_zone"] = "Europe/Copenhagen"; row["scheduled_at"] = "2026-10-25T01:30:00Z";
        var travel = Zone("America/New_York");
        Assert.Equal(Date("2026-10-25T01:00:00Z"), Events(row, travel).First().Date);
        var absolute = ReminderSpec.Absolute(Date("2026-10-25T01:30:00Z"));
        Assert.Equal(absolute.Date(row, travel, Now), absolute.Date(row, Copenhagen, Now));
        row["time_zone"] = null; row["scheduled_at"] = null;
        Assert.NotEqual(Events(row, travel).First().Date, Events(row, Copenhagen).First().Date);
    }

    [Fact]
    public void ExplicitOptOutDefaultMaterializationAndRecurrence()
    {
        var row = Task();
        Assert.True(ReminderSpec.PlannedEnabled(row));
        Assert.True(ReminderSpec.Append(ReminderSpec.Absolute(Now.AddSeconds(3600)), row));
        Assert.Equal(2, ReminderSpec.Rows(row).Count);
        ReminderSpec.SetPlanned(false, row);
        Assert.Single(Events(row));
        var next = TaskPlanning.NextOccurrence(row, new DateOnly(2026, 10, 27), Copenhagen);
        Assert.Single(ReminderSpec.Rows(next));
        Assert.Empty(Events(next));
        var onlyAbsolute = Task("task", ReminderSpec.Absolute(Now.AddSeconds(3600)));
        Assert.NotEmpty(ReminderSpec.SuccessorRows(ReminderSpec.Rows(onlyAbsolute)));
        Assert.False(ReminderSpec.PlannedEnabled(TaskPlanning.NextOccurrence(onlyAbsolute, new DateOnly(2026, 10, 24), Copenhagen)));
    }

    [Fact]
    public void FutureMetadataMalformedRowsAndChannelChoicesAreNotRewritten()
    {
        var spec = ReminderSpec.Relative(-10); spec.Raw["future"] = new JsonObject { ["color"] = "rose" };
        var decoded = ReminderSpec.FromRow(Rec.Parse(spec.Raw.ToJsonString()));
        Assert.True(Row.Eq(spec.Raw, decoded!.Raw));
        var future = WithKey(spec.Raw, "version", Row.Num(2));
        var invalid = WithKey(spec.Raw, "offset_minutes", Row.Num(10081));
        var fractional = WithKey(spec.Raw, "offset_minutes", Row.Num(1.5));
        var push = WithKey(spec.Raw, "channels", new JsonArray("push"));
        Assert.Null(ReminderSpec.FromRow(invalid)); Assert.Null(ReminderSpec.FromRow(fractional));
        var row = Task(); row["reminder_specs"] = new JsonArray(future.Clone(), invalid.Clone(), push.Clone());
        Assert.Empty(Events(row));
        var values = ReminderSpec.Rows(row);
        ReminderSpec.SetPlanned(false, row);
        Assert.True(values.SequenceEqual(ReminderSpec.Rows(row).Take(3), new RowComparer()));
        Assert.True(values.SequenceEqual(ReminderSpec.SuccessorRows(values), new RowComparer()));
        Assert.False(ReminderSpec.FromRow(push)!.LocallyEditable);
    }

    class RowComparer : IEqualityComparer<JsonNode?>
    {
        public bool Equals(JsonNode? x, JsonNode? y) => Row.Eq(x, y);
        public int GetHashCode(JsonNode? obj) => 0;
    }

    [Fact]
    public void StableIdentityBoundsDuplicatesAndEarliestLimit()
    {
        var first = ReminderSpec.Relative(-10);
        var duplicate = ReminderSpec.FromRow(first.Raw)!; duplicate.Raw["id"] = first.Id.ToUpperInvariant();
        var row = Task("task", first, duplicate);
        Assert.Single(Events(row));
        row["reminder_specs"] = Arr(Enumerable.Range(0, 20).Select(i => ReminderSpec.Relative(i)).ToArray());
        Assert.False(ReminderSpec.Append(ReminderSpec.Relative(90), row));
        Assert.Equal(20, ReminderSpec.Rows(row).Count);
        var events = DueReminder.Plan([row], Now, Copenhagen, 2);
        Assert.Equal(2, events.Count); Assert.True(events[0].Date < events[1].Date);
        Assert.True(Same(Events(row), Events(row)));
        Assert.NotEqual(events[0].RequestIdentifier("one"), events[0].RequestIdentifier("two"));
    }

    [Fact]
    public void SemanticSignatureIgnoresJsonSpellingButRetainsScheduleChannelsAndCycle()
    {
        var at = Date("2026-10-25T00:30:00Z");
        var spec = ReminderSpec.Relative(0); var row = Task();
        var baseSignature = ReminderSignature.Make(row, spec, at);
        spec.Raw["extra"] = new JsonObject { ["future"] = "Keep intact" }; spec.Raw["at"] = "2027-01-01T00:00:00Z";
        Assert.Equal(baseSignature, ReminderSignature.Make(row, spec, at));
        spec.Raw["channels"] = new JsonArray("local", "push"); Assert.NotEqual(baseSignature, ReminderSignature.Make(row, spec, at));
        var channelSignature = ReminderSignature.Make(row, spec, at);
        spec.Raw["channels"] = new JsonArray("push", "local"); Assert.Equal(channelSignature, ReminderSignature.Make(row, spec, at));
        row["completion_version"] = Row.Num(2); Assert.NotEqual(channelSignature, ReminderSignature.Make(row, spec, at));
        var changed = ReminderSignature.Make(row, spec, at);
        Assert.NotEqual(changed, ReminderSignature.Make(row, spec, at.AddSeconds(1)));
    }

    [Fact]
    public void LegacySignaturesAcceptOnlyUnchangedCurrentScheduleAndCompletionCycle()
    {
        var row = Task();
        var ev = Events(row).First();
        var old = ev.LegacySignature!;
        Assert.True(ev.HasSignature(old)); Assert.False(ev.HasSignature("arbitrary"));
        var decoded = ev.Copy(); decoded.Signature = old; decoded.LegacySignature = null;
        bool Valid(IEnumerable<DueReminder> events) => events.Any(e => e.TaskId == decoded.TaskId && e.SpecId == decoded.SpecId && e.HasSignature(decoded.Signature) && e.Kind == decoded.Kind);
        Assert.True(Valid([ev]));
        row["completion_version"] = Row.Num(2);
        Assert.False(Valid(Events(row)));
        row["completion_version"] = Row.Num(0); row["due_time"] = "10:00";
        Assert.False(Valid(Events(row)));
        var same = ev.Copy(); same.LegacySignature = null; Assert.Equal(ev, same);
    }

    [Fact]
    public void IndependentScheduleDoesNotReadPlanAndQueuesDistinctOccurrences()
    {
        var spec = CalendarSpec();
        var row = Task("task", spec); row["due_date"] = null; row["due_time"] = null;
        var events = Events(row);
        Assert.Equal(60, events.Count); Assert.Equal(Date("2026-10-24T07:00:00Z"), events[0].Date);
        Assert.Equal(Date("2026-10-31T08:00:00Z"), events[1].Date);
        Assert.Equal(60, events.Select(e => e.Signature).Distinct().Count());
        Assert.Equal(60, events.Select(e => e.RequestIdentifier("account")).Distinct().Count());
        row["due_date"] = "2027-02-01"; row["due_time"] = "15:00";
        Assert.True(Same(events, Events(row)));
        row["completed"] = true; Assert.Empty(Events(row));
    }

    [Fact]
    public void CalendarSchedulesKeepSourceClockAcrossTravelDSTGapsAndFolds()
    {
        var spring = CalendarSpec("every day for 3 occurrences", "2026-03-28", "02:30");
        var dates = spring.Schedule!.Dates(Date("2026-03-27T00:00:00Z"));
        Assert.Equal(3, dates.Count);
        Assert.Equal([30, 0, 30], dates.Select(d => Minute(d, Copenhagen)));
        Assert.Equal([2, 3, 2], dates.Select(d => Hour(d, Copenhagen)));
        var autumn = CalendarSpec("every day for 3 occurrences", time: "02:30");
        var fall = autumn.Schedule!.Dates(Now);
        Assert.Equal(Date("2026-10-25T00:30:00Z"), fall[1]);
        Assert.False(autumn.Schedule!.Contains(Date("2026-10-25T01:30:00Z")));
        Assert.True(Same(Events(Task("task", autumn)), Events(Task("task", autumn), Zone("Pacific/Honolulu"))));
    }

    [Fact]
    public void CalendarRuleIntervalsCountsEndLimitsAndSkippedFifthWeekdays()
    {
        string[] Keys(ReminderSpec s, DateTimeOffset after) => s.Schedule!.Dates(after).Select(d => DayKey(d, Copenhagen)).ToArray();
        var weekly = CalendarSpec("every 2 weeks on monday and friday for 5 occurrences", "2026-10-19");
        Assert.Equal(["2026-10-19", "2026-10-23", "2026-11-02", "2026-11-06", "2026-11-16"], Keys(weekly, Date("2026-10-18T00:00:00Z")));
        var monthly = CalendarSpec("every month on 31 for 4 occurrences", "2027-01-31");
        Assert.Equal(["2027-01-31", "2027-02-28", "2027-03-31", "2027-04-30"], Keys(monthly, Now));
        var fifth = CalendarSpec("every month on fifth monday for 3 occurrences", "2026-01-01");
        Assert.Equal(["2026-03-30", "2026-06-29", "2026-08-31"], Keys(fifth, Date("2025-12-31T00:00:00Z")));
        var end = CalendarSpec("every day until 2026-10-26");
        Assert.Equal(3, end.Schedule!.Dates(Now).Count);
        Assert.Empty(end.Schedule!.Dates(Date("2026-10-26T08:00:00Z")));
        var leap = CalendarSpec("every year on february 29 for 3 occurrences", "2028-02-29");
        Assert.Equal(["2028-02-29", "2029-02-28", "2030-02-28"], Keys(leap, Now));
    }

    [Fact]
    public void UnlimitedScheduleJumpsFromHistoricalAnchorAndCountDoesNotReset()
    {
        var old = CalendarSpec("every day", "0001-01-01", zone: "Etc/UTC");
        var current = old.Schedule!.Dates(Now, 3);
        Assert.Equal(Date("2026-10-24T09:00:00Z"), current[0]); Assert.Equal(3, current.Count);
        var finite = CalendarSpec("every day for 5 occurrences");
        Assert.Equal(2, finite.Schedule!.Dates(Date("2026-10-26T08:00:00Z")).Count);
        Assert.Equal("Every day · 5 occurrences total", finite.Schedule!.Summary);
        Assert.Equal("Every day · 5 occurrences total · 09:00", finite.Label);
        Assert.Empty(finite.Schedule!.Dates(Date("2026-10-29T00:00:00Z")));
    }

    [Fact]
    public void MalformedCalendarRowsFailClosedAndKnownExtensionFieldsAreSemanticNeutral()
    {
        var spec = CalendarSpec();
        var ev = Events(Task("task", spec)).First();
        var edits = new (string, JsonNode?)[]
        {
            ("version", Row.Num(1)), ("time", "25:60"), ("time", "9:00"), ("time_zone", "missing"), ("time_zone", "GMT+0200"), ("start_day", "2026-02-30"),
            ("channels", new JsonArray("push")), ("channels", new JsonArray("local", "push")),
        };
        foreach (var (key, value) in edits) Assert.True(ReminderSpec.FromRow(WithKey(spec.Raw, key, value?.DeepClone())) is null, key);
        foreach (var (key, value) in new (string, JsonNode?)[] { ("count", Row.Num(1000)), ("fromCompletion", true), ("interval", Row.Num(0)) })
        {
            var raw = spec.Raw.Clone(); var pattern = raw.Obj("recurrence")!.Clone(); pattern[key] = value; raw["recurrence"] = pattern;
            Assert.True(ReminderSpec.FromRow(raw) is null, key);
        }
        var extended = ReminderSpec.FromRow(spec.Raw)!; extended.Raw["future"] = "preserve";
        var p = extended.Raw.Obj("recurrence")!.Clone(); p["future"] = "preserve rule"; extended.Raw["recurrence"] = p;
        Assert.Equal(ev.Signature, ReminderSignature.Make(Task("task", spec), extended, ev.Date));
        var row = Task("task", spec); Assert.False(ReminderSpec.Append(extended, row));
        var disabled = ReminderSpec.FromRow(extended.Raw)!; disabled.Raw["id"] = Guid.NewGuid().ToString().ToUpperInvariant(); disabled.Raw["enabled"] = false;
        Assert.True(ReminderSpec.Append(disabled, row));
    }

    [Fact]
    public void EditingCalendarRulePreservesExtensionsWithoutRetainingPreviousKnownLimits()
    {
        var previous = CalendarSpec("every week until 2027-01-01 for 5 occurrences");
        previous.Raw["future"] = "row extension";
        var pattern = previous.Raw.Obj("recurrence")!.Clone(); pattern["future"] = "rule extension"; previous.Raw["recurrence"] = pattern;
        var replacement = ReminderSpec.Recurring(ReminderCalendarSchedule.Make("every month on last friday", "02:30", "2026-10-24", "Europe/Copenhagen")!, previous.Id);
        var edited = previous.MergingSettings(replacement);
        Assert.NotNull(ReminderSpec.FromRow(edited.Raw));
        Assert.Equal("row extension", edited.Raw.Str("future")); Assert.Equal("rule extension", edited.Raw.Obj("recurrence")!.Str("future"));
        Assert.False(edited.Raw.Obj("recurrence")!.ContainsKey("count")); Assert.False(edited.Raw.Obj("recurrence")!.ContainsKey("endDate")); Assert.False(edited.Raw.Obj("recurrence")!.ContainsKey("daysOfWeek"));
        Assert.Equal("02:30", edited.Schedule!.Time);
        var invalid = replacement.Raw.Clone(); var rule = invalid.Obj("recurrence")!.Clone(); rule["type"] = "daily"; invalid["recurrence"] = rule;
        Assert.Null(ReminderSpec.FromRow(invalid));
        invalid = previous.Raw.Clone(); rule = invalid.Obj("recurrence")!.Clone(); rule["daysOfWeek"] = new JsonArray(6); rule["type"] = "daily"; invalid["recurrence"] = rule;
        Assert.Null(ReminderSpec.FromRow(invalid));
    }

    [Fact]
    public void CalendarReceiptReconstructsHistoricalOccurrenceAndRejectsChanges()
    {
        var spec = CalendarSpec(); var row = Task("task", spec);
        var ev = Events(row).First();
        DueReminder? Validate(JsonObject r, DateTimeOffset? date = null, string? signature = null)
            => DueReminder.Validated([r], r.StrOr("id"), spec.Id, signature ?? ev.Signature, date ?? ev.Date, Copenhagen);
        Assert.NotNull(Validate(row));
        Assert.Null(DueReminder.Validated([row], row.StrOr("id"), spec.Id, ev.Signature, null, Copenhagen));
        Assert.Null(Validate(row, ev.Date.AddSeconds(1)));
        row["title"] = "Renamed"; row["due_date"] = "2028-01-01"; Assert.Equal("Renamed", Validate(row)?.Title);
        row["completion_version"] = Row.Num(2); Assert.Null(Validate(row));
        row["completion_version"] = Row.Num(0); row["task_generation"] = Guid.NewGuid().ToString().ToUpperInvariant(); Assert.Null(Validate(row));
        row["task_generation"] = null; row["reminder_specs"] = new JsonArray(); Assert.Null(Validate(row));
        var edited = ReminderSpec.FromRow(spec.Raw)!; edited.Raw["time"] = "10:00"; row["reminder_specs"] = new JsonArray(edited.Raw.Clone()); Assert.Null(Validate(row));
    }

    [Fact]
    public void IndependentScheduleSurvivesTaskRecurrence()
    {
        var spec = CalendarSpec("every week until 2027-01-01 for 5 occurrences");
        var row = Task("task", spec);
        row["is_recurring"] = true; row["recurrence_pattern"] = new JsonObject { ["type"] = "daily" };
        var next = TaskPlanning.NextOccurrence(row, new DateOnly(2026, 10, 24), Copenhagen);
        Assert.True(ReminderSpec.Rows(next).SequenceEqual(ReminderSpec.Rows(row), new RowComparer()));
    }

    [Fact]
    public void IndependentCalendarUsesProlepticCivilDaysAndSkipsAbsentDaysWithoutLosingCount()
    {
        Assert.Null(ReminderCalendarSchedule.Make("every day", "09:00", "1500-02-29", "Etc/UTC"));
        var cutover = CalendarSpec("every day for 3 occurrences", "1582-10-04", zone: "Etc/UTC");
        Assert.Equal([-12220210800d, -12220124400d, -12220038000d], cutover.Schedule!.Dates(ReminderClock.FromSeconds(-12220329600)!.Value).Select(ReminderClock.Seconds));
        if (OperatingSystem.IsWindows()) return; // Windows time zone data has no record of Samoa skipping 30 December 2011.
        var skipped = CalendarSpec("every day for 3 occurrences", "2011-12-29", zone: "Pacific/Apia");
        var schedule = skipped.Schedule!;
        Assert.Equal(["2011-12-29", "2011-12-31", "2012-01-01"], schedule.Dates(Date("2011-12-28T00:00:00Z")).Select(d => DayKey(d, schedule.Zone)));
        var weekly = CalendarSpec("every saturday for 3 occurrences", "2011-12-24", zone: "Pacific/Apia");
        var w = weekly.Schedule!;
        Assert.Equal(["2011-12-24", "2011-12-31", "2012-01-07"], w.Dates(Date("2011-12-23T00:00:00Z")).Select(d => DayKey(d, w.Zone)));
        var interval = CalendarSpec("every 2 days for 3 occurrences", "2011-12-29", zone: "Pacific/Apia");
        Assert.Equal(["2011-12-29", "2011-12-31", "2012-01-02"], interval.Schedule!.Dates(Date("2011-12-28T00:00:00Z")).Select(d => DayKey(d, schedule.Zone)));
    }

    [Fact]
    public void SnoozeDelayFramesActionsAndFuturePreservation()
    {
        foreach (var value in new[] { 1, 5, 15, 30, 60, 120, 240, 1440 })
        {
            var document = ReminderSnooze.Changing(null, value)!;
            Assert.Equal(value, ReminderSnooze.Minutes(document));
            Assert.Equal(value, ReminderSnooze.MinutesOfAction(ReminderSnooze.Action(value)!));
        }
        Assert.Equal(60, ReminderSnooze.MinutesOfAction("taskfold.snooze.hour"));
        foreach (var action in new[] { "taskfold.snooze.minutes.0", "taskfold.snooze.minutes.1441", "taskfold.snooze.minutes.015", "taskfold.snooze.minutes.+15", "taskfold.snooze.minutes.15.0", "taskfold.snooze.minutes.15 ", "taskfold.snooze.hour.extra", "taskfold.complete" })
            Assert.True(ReminderSnooze.MinutesOfAction(action) is null, action);
        foreach (var value in new[] { -1, 0, 1441, int.MaxValue }) Assert.Null(ReminderSnooze.Changing(null, value));
        foreach (var field in new JsonNode?[] { true, "15", Row.Num(15.5), null })
            Assert.False(ReminderSnooze.ValidDocument(new JsonObject { ["version"] = Row.Num(1), ["snooze_minutes"] = field }));
        var supported = new JsonObject { ["version"] = Row.Num(1), ["snooze_minutes"] = Row.Num(15), ["extension"] = new JsonObject { ["marker"] = "retained" } };
        var changed = ReminderSnooze.Changing(supported, 30)!;
        Assert.True(Row.Eq(supported["extension"], changed["extension"]));
        var future = new JsonObject { ["version"] = Row.Num(2), ["future"] = new JsonObject { ["delay"] = "opaque" } };
        Assert.True(ReminderSnooze.ValidDocument(future)); Assert.Null(ReminderSnooze.Minutes(future)); Assert.Null(ReminderSnooze.Changing(future, 30));
    }

    [Fact]
    public void DefaultPreferenceDocumentIsVersionOneWithSixtyMinutes()
    {
        var d = ReminderSnooze.DefaultDocument();
        Assert.Equal("{\"version\":1,\"snooze_minutes\":60}", d.ToJsonString());
        Assert.True(ReminderSnooze.ValidDocument(d));
        Assert.Equal(60, ReminderSnooze.Minutes(d)); Assert.Equal(0, ReminderAutomatic.Minutes(d));
        Assert.Equal(["At planned time", "No automatic reminder", "15 minutes before", "1 hour before", "2 hours before"],
            new[] { ReminderAutomatic.Label(0), ReminderAutomatic.Label(-1), ReminderAutomatic.Label(15), ReminderAutomatic.Label(60), ReminderAutomatic.Label(120) });
    }

    [Fact]
    public void ServerSizedSnoozeMetadataRemainsBackupReadable()
    {
        var frame = new JsonObject { ["version"] = Row.Num(2), ["extension"] = new string('/', 5000) };
        Assert.True(ReminderSnooze.ValidDocument(frame));
        Assert.Null(ReminderSnooze.Minutes(frame));
        Assert.Null(ReminderSnooze.Changing(frame, 15));
        Assert.False(ReminderSnooze.ValidDocument(new JsonObject { ["version"] = Row.Num(2), ["extension"] = new string('a', 8192) }));
    }

    [Fact]
    public void SnoozeAccountRowDoesNotReadAnotherOwner()
    {
        var row = Rec.ParseObject("""{"id":"current","user_id":"owner","settings":{"version":1,"snooze_minutes":15}}""");
        Assert.Same(row, ReminderSnooze.RowFor([row], "OWNER"));
        Assert.Null(ReminderSnooze.RowFor([row], "other")); Assert.Null(ReminderSnooze.RowFor([row], ""));
        var foreign = row.Clone(); foreign["id"] = "other";
        Assert.Null(ReminderSnooze.RowFor([foreign], "owner"));
    }

    [Fact]
    public void AutomaticFramesPreserveSnoozeMetadataAndFutureDocuments()
    {
        var old = Rec.ParseObject("""{"version":1,"snooze_minutes":5,"extension":{"keep":true}}""");
        Assert.Equal(0, ReminderAutomatic.Minutes(old));
        foreach (var value in new[] { -1, 0, 1, 15, 1440, 10080 })
        {
            var changed = ReminderAutomatic.Changing(old, value)!;
            Assert.Equal(value, ReminderAutomatic.Minutes(changed));
            Assert.Equal(5, ReminderSnooze.Minutes(changed));
            Assert.True(Row.Eq(old["extension"], changed["extension"]));
            Assert.Equal(value, ReminderAutomatic.Minutes(ReminderSnooze.Changing(changed, 30)));
        }
        foreach (var value in new[] { -2, 10081, int.MaxValue }) Assert.Null(ReminderAutomatic.Changing(old, value));
        foreach (var value in new JsonNode?[] { null, true, "15", Row.Num(15.5), Row.Num(-2), Row.Num(10081) })
        {
            var raw = old.Clone(); raw[ReminderAutomatic.Field] = value;
            Assert.False(ReminderSnooze.ValidDocument(raw));
            Assert.Null(ReminderAutomatic.Changing(raw, 0));
        }
        var future = new JsonObject { ["version"] = Row.Num(2), [ReminderAutomatic.Field] = "opaque" };
        Assert.True(ReminderSnooze.ValidDocument(future)); Assert.Null(ReminderAutomatic.Minutes(future));
        Assert.Null(ReminderAutomatic.Changing(future, 0));
    }

    [Fact]
    public void AutomaticFirstTimedPlanStoresOrdinaryOffsetAndKeepsItAfterMove()
    {
        var previous = Task(); previous["due_time"] = null;
        var captured = ReminderAutomatic.Applying(Task(), previous, 15, Copenhagen);
        var spec = ReminderSpec.FromRow(ReminderSpec.Rows(captured).First())!;
        Assert.Equal(ReminderAutomatic.SpecId, spec.Id); Assert.Equal(-15, spec.Offset);
        Assert.True(Row.Eq(Row.Num(1), spec.Raw["version"]));
        var ev = Events(captured).First();
        Assert.Equal(-900, (ev.Date - TaskPlanning.Start(captured, Copenhagen)!.Value).TotalSeconds);
        var moved = captured.Clone(); moved["due_time"] = "10:00";
        var retained = ReminderAutomatic.Applying(moved, captured, 30, Copenhagen);
        Assert.True(Row.Eq(captured["reminder_specs"], retained["reminder_specs"]));
        Assert.Equal(3600, (Events(retained).First().Date - ev.Date).TotalSeconds);
        Assert.True(Row.Eq(Task(), ReminderAutomatic.Applying(Task(), Task(), 15, Copenhagen)));
        Assert.True(Row.Eq(previous, ReminderAutomatic.Applying(previous, null, 15, Copenhagen)));
        Assert.Equal(Civil.WallTime(Row.Due(previous)!.Value, 8, 0, Copenhagen), Events(previous).First().Date);
    }

    [Fact]
    public void AutomaticOffAtTimeAndCustomPlannedChoiceRemainExplicit()
    {
        var off = ReminderAutomatic.Applying(Task(), null, -1, Copenhagen);
        Assert.False(ReminderSpec.PlannedEnabled(off)); Assert.Empty(Events(off));
        Assert.True(Row.Eq(off, ReminderAutomatic.Applying(off, null, 15, Copenhagen)));
        var on = ReminderAutomatic.Applying(Task(), null, 0, Copenhagen);
        Assert.True(ReminderSpec.PlannedEnabled(on)); Assert.Single(Events(on));
        foreach (var enabled in new[] { true, false })
        {
            var chosen = Task(); Assert.True(ReminderSpec.SetPlanned(enabled, chosen));
            Assert.True(Row.Eq(chosen, ReminderAutomatic.Applying(chosen, null, 15, Copenhagen)));
        }
    }

    [Fact]
    public void AutomaticReplacesOnlyRecognizedPlaceholderAndDoesNotDuplicateCustom()
    {
        var manual = Task(); Assert.True(ReminderSpec.Append(ReminderSpec.Relative(-30), manual));
        var rows = ReminderSpec.Rows(manual);
        var first = ((JsonObject)rows[0]!).Clone(); first["extra"] = "keep";
        rows[0] = first;
        manual["reminder_specs"] = new JsonArray(rows.Select(r => r!.DeepClone()).ToArray());
        var captured = ReminderAutomatic.Applying(manual, null, 15, Copenhagen);
        var specs = ReminderSpec.Rows(captured).Select(ReminderSpec.FromRow).Select(s => s!).ToList();
        Assert.Equal([-15, -30], specs.Select(s => s.Offset!.Value).OrderByDescending(o => o)); Assert.Equal(2, specs.Count);
        Assert.Equal("keep", specs.First(s => s.Id == ReminderAutomatic.SpecId).Raw.Str("extra"));
        Assert.DoesNotContain(ReminderSpec.Rows(captured), r => ((JsonObject)r!).ContainsKey(ReminderAutomatic.Placeholder));
        var duplicate = ReminderAutomatic.Applying(manual, null, 30, Copenhagen);
        Assert.Single(ReminderSpec.Rows(duplicate)); Assert.True(Row.Eq(ReminderSpec.Rows(duplicate).First(), ReminderSpec.Rows(manual).Last()));
        var explicitRow = Task(); Assert.True(ReminderSpec.SetPlanned(true, explicitRow));
        Assert.True(Row.Eq(explicitRow, ReminderAutomatic.Applying(explicitRow, null, 15, Copenhagen)));
        var future = Task(); future["reminder_specs"] = new JsonArray(new JsonObject { ["version"] = Row.Num(99), ["extra"] = "opaque" });
        Assert.True(Row.Eq(future, ReminderAutomatic.Applying(future, null, 15, Copenhagen)));
    }

    [Fact]
    public void AutomaticCapacityPreservesManualRows()
    {
        var full = Task();
        var list = new JsonArray(ReminderAutomatic.LegacyPlaceholder);
        foreach (var i in Enumerable.Range(1, 19)) list.Add(ReminderSpec.Relative(-i).Raw);
        full["reminder_specs"] = list;
        var replaced = ReminderAutomatic.Applying(full, null, 60, Copenhagen);
        Assert.Equal(20, ReminderSpec.Rows(replaced).Count);
        Assert.True(ReminderSpec.Rows(replaced).Take(19).SequenceEqual(ReminderSpec.Rows(full).Skip(1), new RowComparer()));
        Assert.True(ReminderSpec.SuccessorRows(ReminderSpec.Rows(replaced)).SequenceEqual(ReminderSpec.Rows(replaced), new RowComparer()));
    }

    [Fact]
    public void LegacyClockRemovalKeepsItsExistingChoiceAcrossNewDefault()
    {
        var original = Task();
        var undated = original.Clone(); undated["due_time"] = null;
        var frozen = ReminderAutomatic.Applying(undated, original, 15, Copenhagen);
        Assert.Equal([0], ReminderSpec.Rows(frozen).Select(r => ReminderSpec.FromRow(r)!.Offset!.Value));
        var timedAgain = frozen.Clone(); timedAgain["due_time"] = "10:00";
        Assert.True(Row.Eq(timedAgain, ReminderAutomatic.Applying(timedAgain, frozen, 30, Copenhagen)));
        var manual = original.Clone(); Assert.True(ReminderSpec.Append(ReminderSpec.Relative(-30), manual));
        var saved = ReminderAutomatic.Applying(manual, original, 15, Copenhagen);
        Assert.Equal(new HashSet<int> { 0, -30 }, ReminderSpec.Rows(saved).Select(r => ReminderSpec.FromRow(r)!.Offset!.Value).ToHashSet());
        Assert.DoesNotContain(ReminderSpec.Rows(saved), r => ((JsonObject)r!).ContainsKey(ReminderAutomatic.Placeholder));
    }

    [Fact]
    public void MonthlyDateSetCalendarScheduleCountsClampedDatesOnce()
    {
        var schedule = CalendarSpec("every month on 30 and 31 for 5 occurrences", "2027-01-31").Schedule!;
        Assert.Equal(["2027-01-31", "2027-02-28", "2027-03-30", "2027-03-31", "2027-04-30"], schedule.Dates(Now).Select(d => DayKey(d, Copenhagen)));
        Assert.Equal(schedule, ReminderCalendarSchedule.Make(schedule.Expression, schedule.Time, schedule.StartDay, schedule.TimeZoneId));
    }

    [Fact]
    public void MonthlySetIndependentCalendarIntervalsCatchupAndSignatures()
    {
        var spec = CalendarSpec("every 2 months on 1, 15 and 31", "2026-01-01");
        var schedule = spec.Schedule!;
        var dates = schedule.Dates(Date("2026-03-10T00:00:00Z"), 4);
        Assert.Equal(["2026-03-15", "2026-03-31", "2026-05-01", "2026-05-15"], dates.Select(d => DayKey(d, Copenhagen)));
        var changed = CalendarSpec("every 2 months on 1 and 31", "2026-01-01");
        Assert.NotEqual(spec.SemanticKey, changed.SemanticKey);
        var shuffled = schedule.Raw; var rule = schedule.Rule.Clone(); rule["daysOfMonth"] = new JsonArray(31, 1, 15); shuffled["recurrence"] = rule;
        var reversed = ReminderCalendarSchedule.FromRaw(shuffled)!;
        Assert.Equal(schedule.SemanticFields, reversed.SemanticFields);
        Assert.Equal(schedule.Dates(Now, 4), reversed.Dates(Now, 4));
    }

    [Fact]
    public void ReplacingReminderCalendarRuleDoesNotRetainOldMonthSet()
    {
        var old = CalendarSpec("every month on 1 and 15");
        var replacement = CalendarSpec("every month on 31");
        var merged = old.MergingSettings(replacement);
        Assert.False(merged.Raw.Obj("recurrence")!.ContainsKey("daysOfMonth"));
        Assert.True(Row.Eq(Row.Num(31), merged.Schedule!.Rule["dayOfMonth"]));
    }

    [Fact]
    public void MonthlySetSignatureMatchesServerCanonicalFixture()
    {
        var schedule = ReminderCalendarSchedule.Make("every month on 15 and 31 for 3 occurrences", "09:00", "2026-10-15", "Europe/Copenhagen")!;
        var spec = ReminderSpec.Recurring(schedule, "f1751000-0000-4000-8000-000000000002");
        var row = new JsonObject { ["id"] = "f1751000-0000-4000-8000-000000000001", ["task_generation"] = "f1751000-0000-4000-8000-000000000003", ["completion_version"] = Row.Num(7) };
        var date = Date("2026-10-31T08:00:00Z");
        Assert.True(schedule.Contains(date));
        Assert.Equal("r5:9ed0659acab62189add81d4608ef6c8fc2cae2304c6404d2bcea7fa4db90a4b2", ReminderSignature.Make(row, spec, date));
    }
}
