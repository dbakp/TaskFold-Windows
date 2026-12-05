using System.Text.Json.Nodes;
using Xunit;

namespace Taskfold.Core.Tests;

/// <summary>Quick reminder text, travel/time zones, holiday policy and presentation ports (pure parts only).</summary>
public class ReminderMoreTests
{
    static readonly string Id = QuickReminderText.StableId("quick");
    static ReminderSpec? Q(string raw, string now = "2026-10-24T10:00:00Z", string zone = "Europe/Copenhagen")
        => QuickReminderText.Spec(raw, Id, R.At(now), R.Zone(zone), null);

    [Fact]
    public void RelativeDurations()
    {
        var now = R.At("2026-10-24T10:00:00Z");
        Assert.Equal(now.AddMinutes(30), Q("!30m")!.AbsoluteAt);
        Assert.Equal(now.AddMinutes(150), Q("!2h30m")!.AbsoluteAt);
        Assert.Equal(now.AddDays(1), Q("!1d")!.AbsoluteAt);
        Assert.Equal(-30, Q("!30mb")!.Offset);
        Assert.Equal(-60, Q("!1h before")!.Offset);
        Assert.Equal(45, Q("!45min after")!.Offset);
        Assert.Equal(0, Q("!0mb")!.Offset);
    }

    [Fact]
    public void InvalidTokensAreRejected()
    {
        foreach (var t in new[] { "!0m", "!25:60", "!13pm", "!2026-02-30 3pm", "!every! sat 9am", "!every 2 hours", "!nonsense" })
            Assert.Null(Q(t));
    }

    [Fact]
    public void AbsoluteClockForms()
    {
        var spec = Q("!2026-10-27 15:00")!;
        Assert.Equal(R.At("2026-10-27T14:00:00Z"), spec.AbsoluteAt);
        Assert.Equal("absolute", spec.Kind);
        Assert.Equal(R.At("2026-10-25T14:00:00Z"), Q("!tomorrow 3pm")!.AbsoluteAt);
        Assert.Equal(R.At("2026-10-28T14:00:00Z"), Q("!wed 3pm")!.AbsoluteAt);
        Assert.Equal(Q("!tomorrow 3pm")!.AbsoluteAt, Q("!tmr at 15:00")!.AbsoluteAt);
        Assert.Null(Q("!2026-10-01 3pm"));
    }

    [Fact]
    public void RecurringToken()
    {
        var s = Q("!every sat 9am", "2026-10-24T05:00:00Z")!;
        Assert.Equal("recurring", s.Kind);
        Assert.Equal("09:00", s.Raw.StrOr("time"));
        Assert.Equal("2026-10-24", s.Raw.StrOr("start_day"));
    }

    [Fact]
    public void LordHoweHalfHourDst()
    {
        var s = Q("!today 2:15am", "2026-10-03T14:00:00Z", "Australia/Lord_Howe");
        Assert.Equal(R.At("2026-10-03T15:30:00Z"), s!.AbsoluteAt);
    }

    [Fact]
    public void MergeRulesAndPattern()
    {
        var spec = Q("!30m")!;
        var rows = new List<JsonNode?>();
        Assert.True(QuickReminderText.Merge(spec, rows));
        Assert.Equal(2, rows.Count);
        Assert.False(QuickReminderText.Merge(spec, rows));
        var full = Enumerable.Range(0, ReminderSpec.Maximum).Select(i => (JsonNode?)ReminderSpec.Relative(-(i + 1), QuickReminderText.StableId("r" + i)).Raw).ToList();
        Assert.False(QuickReminderText.Merge(Q("!3h")!, full));
        Assert.Matches(QuickReminderText.Pattern, "call !30m now");
        Assert.Equal(QuickReminderText.StableId("a"), QuickReminderText.StableId("a"));
    }

    [Fact]
    public void ZonesChoicesAndMoves()
    {
        Assert.True(ReminderTimeZones.Valid("Europe/Copenhagen"));
        Assert.False(ReminderTimeZones.Valid("Nope/Nowhere"));
        Assert.Equal("UTC", ReminderTimeZones.SourceIdentifier(TimeZoneInfo.CreateCustomTimeZone("GMT+0530", TimeSpan.FromMinutes(330), "x", "x")));
        Assert.Contains("Europe/Copenhagen", ReminderTimeZones.Choices("Europe/Copenhagen"));
        var d = R.At("2026-10-24T07:00:00Z"); // 09:00 Copenhagen
        // The civil day is kept and resolved at noon of the new zone: 2026-10-24 12:00 Tokyo.
        Assert.Equal(R.At("2026-10-24T03:00:00Z"), ReminderTimeZones.MovingCivilDay(d, "Europe/Copenhagen", "Asia/Tokyo"));
        Assert.Throws<ReminderZoneException>(() => ReminderTimeZones.MovingCivilDay(R.At("2011-12-30T12:00:00Z"), "UTC", "Pacific/Apia"));
        Assert.Throws<ReminderZoneException>(() => ReminderTimeZones.MovingCivilDay(d, "UTC", "Not/A_Zone"));
    }

    [Fact]
    public void ClockPreviewShowsSourceAndDevice()
    {
        var s = ReminderCalendarSchedule.Make("every day", "09:00", "2026-03-27", "Europe/Copenhagen")!;
        var rows = ReminderClockPreview.Rows(s, R.At("2026-03-26T00:00:00Z"), R.Zone("Asia/Tokyo"));
        Assert.Equal(5, rows.Count);
        Assert.All(rows, r => Assert.NotNull(r.DeviceText));
        Assert.True(ReminderClockPreview.ClocksChange(rows));
        Assert.Null(ReminderClockPreview.Rows(s, R.At("2026-03-26T00:00:00Z"), s.Zone)[0].DeviceText);
    }

    static ReminderHolidayPolicy Policy(string[] dates, string mode = "skip", bool weekends = false, int year = 2026)
        => ReminderHolidayPolicy.FromRaw(R.Obj($$"""{"version":1,"year":{{year}},"dates":[{{string.Join(",", dates.Select(d => "\"" + d + "\""))}}],"source":"Reviewed workshop dates","region":"Workshop","digest":"{{new string('a', 64)}}","mode":"{{mode}}","avoid_weekends":{{(weekends ? "true" : "false")}}}"""))!;

    static ReminderSpec Hspec(ReminderHolidayPolicy p, string phrase = "every day for 5 occurrences", string start = "2026-01-01", string time = "09:00")
        => ReminderSpec.Recurring(ReminderCalendarSchedule.Make(phrase, time, start, "Europe/Copenhagen")!).SettingHolidayPolicy(p)!;

    static JsonObject HTask(ReminderSpec s) => new() { ["id"] = "90000000-0000-4000-8000-000000000001", ["title"] = "Holiday proof", ["reminder_specs"] = new JsonArray(s.Raw.DeepClone()) };
    static readonly DateTimeOffset Before = R.At("2025-12-30T00:00:00Z");

    [Fact]
    public void PolicyStrictOrderingCoverageAndVersion()
    {
        var p = Policy(["2026-01-01"]);
        Assert.NotNull(ReminderHolidayPolicy.FromRaw(p.Raw));
        foreach (var (k, v) in new (string, string)[] { ("year", "2025"), ("version", "2"), ("source", "\" \""), ("digest", "\"invalid\""), ("dates", "[\"2026-01-02\",\"2026-01-01\"]"), ("dates", "[\"2026-01-01\",\"2026-01-01\"]") })
        {
            var raw = (JsonObject)p.Raw.DeepClone(); raw[k] = JsonNode.Parse(v);
            Assert.Null(ReminderHolidayPolicy.FromRaw(raw));
        }
    }

    [Fact]
    public void SkipConsumesOriginalCountAndSignatureIsR8()
    {
        var s = Hspec(Policy(["2026-01-01", "2026-01-02"], weekends: true));
        var row = HTask(s);
        var events = DueReminder.Events([row], R.Copenhagen, Before);
        Assert.Equal(new[] { "2026-01-05" }, events.Select(e => R.DayKey(e.Date, R.Copenhagen)));
        Assert.StartsWith("r8:", events[0].Signature);
    }

    [Fact]
    public void MovesCoalesceAndCannotPassEndOrCoverage()
    {
        var p = Policy(["2026-01-01", "2026-01-02"], "next-day", true);
        var s = Hspec(p);
        Assert.Equal(new[] { "2026-01-05" }, s.HolidaySchedule!.Dates(Before).Select(d => R.DayKey(d, R.Copenhagen)));
        Assert.Empty(Hspec(p, "every day until 2026-01-04").HolidaySchedule!.Dates(Before));
        Assert.Empty(Hspec(Policy(["2026-12-31"], "next-day"), "every day", "2026-12-31").HolidaySchedule!.Dates(Before));
        Assert.Empty(s.HolidaySchedule!.Dates(R.At("2027-01-01T00:00:00Z")));
    }

    [Fact]
    public void MovedClockUsesDstResolverAndRejectsStaleResponses()
    {
        var s = Hspec(Policy(["2026-03-28"], "next-day"), "every day for 2 occurrences", "2026-03-28", "02:30");
        var row = HTask(s);
        var events = DueReminder.Events([row], R.Copenhagen, Before);
        Assert.Single(events);
        Assert.Equal(R.At("2026-03-29T01:00:00Z"), events[0].Date);
        var e = events[0];
        Assert.NotNull(DueReminder.Validated([row], row.StrOr("id"), s.Id, e.Signature, e.Date, R.Copenhagen));
        var changed = s.SettingHolidayPolicy(Policy(["2026-03-28"], "skip"))!;
        Assert.Null(DueReminder.Validated([HTask(changed)], row.StrOr("id"), s.Id, e.Signature, e.Date, R.Copenhagen));
        Assert.Null(DueReminder.Validated([row], row.StrOr("id"), s.Id, e.Signature, e.Date.AddSeconds(60), R.Copenhagen));
    }

    [Fact]
    public void TimeSensitiveWrapperOffPreservesSettings()
    {
        var s = Hspec(Policy(["2026-01-01"]));
        var elevated = s.SettingTimeSensitive(true)!;
        Assert.Equal(5, (int)elevated.Raw["schedule_version"]!.GetValue<double>());
        Assert.Equal(s, elevated.SettingTimeSensitive(false));
        var normal = elevated.SettingHolidayPolicy(null)!;
        Assert.True(normal.TimeSensitive);
        Assert.Equal(2, (int)normal.Raw["schedule_version"]!.GetValue<double>());
        Assert.Null(normal.Raw["holiday_policy"]);
        var events = DueReminder.Events([HTask(elevated)], R.Copenhagen, Before);
        Assert.All(events, e => { Assert.StartsWith("r7:", e.Signature); Assert.True(e.TimeSensitive); });
    }

    [Fact]
    public void CoverageNeededAndFooter()
    {
        var p = Policy(["2026-01-01"]);
        var daily = Hspec(p, "every day", "2026-01-01").HolidaySchedule!;
        Assert.Equal(new[] { 2026, 2027 }, HolidayYearCoverage.Needed(daily, R.At("2026-06-01T12:00:00Z")));
        var base5 = ReminderCalendarSchedule.Make("every day for 5 occurrences", "09:00", "2026-11-20", "Europe/Copenhagen")!;
        Assert.Contains("Reviewed workshop dates", HolidayYearCoverage.Footer(p, base5, R.At("2026-11-19T12:00:00Z")));
        Assert.Null(HolidayYearCoverage.Updated(p, [], 2026));
    }

    sealed class Defaults : IReminderDefaults
    {
        readonly Dictionary<string, object> v = new();
        public string? GetString(string key) => v.TryGetValue(key, out var x) ? x as string : null;
        public bool GetBool(string key) => v.TryGetValue(key, out var x) && x is true;
        public bool Has(string key) => v.ContainsKey(key);
        public void Set(string key, string value) => v[key] = value;
        public void Set(string key, bool value) => v[key] = value;
        public void Remove(string key) => v.Remove(key);
    }

    [Fact]
    public void TimeSensitivePreferenceKeysAreAccountScoped()
    {
        var d = new Defaults();
        Assert.False(ReminderPreferences.TimeSensitiveEnabled("A", d));
        d.Set(ReminderPreferences.TimeSensitiveKey("A"), true);
        Assert.True(ReminderPreferences.TimeSensitiveEnabled("a", d));
        Assert.False(ReminderPreferences.TimeSensitiveEnabled("b", d));
        Assert.False(ReminderPreferences.TimeSensitiveEnabled("", d));
    }
}
