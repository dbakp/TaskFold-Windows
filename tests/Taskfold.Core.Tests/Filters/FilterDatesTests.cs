using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of the date, window, time and creation sections of FilterTests.swift.</summary>
public class FilterDatesTests : FilterTestBase
{
    static readonly string[] Zones = ["Europe/Copenhagen", "America/New_York", "Australia/Lord_Howe", "Pacific/Auckland", "Pacific/Honolulu"];

    [Fact]
    public void DayWindowsParseRoundTripAndKeepExactOffsetsSeparate()
    {
        foreach (var (input, expected) in new[] { ("3 days", "planned_next_days"), ("-3 days", "planned_past_days"), ("date:3 days", "planned_next_days"), ("date:-3 days", "planned_past_days"), ("effective-due:3 days", "effective_due_next_days"), ("effective-due:-3 days", "effective_due_past_days"), ("deadline:3 days", "deadline_next_days"), ("deadline:-3 days", "deadline_past_days") })
        {
            var rule = Parse(input);
            Assert.Equal(FilterRule.Pred(expected, "3"), rule);
            RoundTrips(rule);
            Assert.Empty(rule.CaptureDefaults(Ctx, "2026-10-05"));
        }
        Assert.Equal(FilterRule.Pred("planned_next_days", "3"), Parse("DATE: 0003 DAYS"));
        Assert.Equal(FilterRule.Pred("planned_next_days", "1"), Parse("1 day"));
        Assert.Equal(FilterRule.Pred("planned_on", "in 3 days"), Parse("date:in 3 days"));
        Assert.Equal(FilterRule.Pred("planned_on", "3 days ago"), Parse("date:3 days ago"));
        Assert.Equal(FilterRule.Pred("created_on", "3 days ago"), Parse("created:-3 days"));
        Assert.Equal(FilterRule.Pred("next", "3"), Parse("next 3 days"));
        Assert.Equal(FilterRule.Pred("deadline_next", "3"), Parse("deadline:next3"));
        var combined = Parse("(3 days | -3 days) & !completed, deadline:3 days");
        Assert.Equal(combined, Parse(combined.Expression(Ctx)));
    }

    [Fact]
    public void DayWindowsRejectInvalidCountsAndNonRangeOperators()
    {
        foreach (var value in new[] { "0", "-0", "3651", "-3651", "1.5", "+3", "--3", "999999999999999999999999999" })
            foreach (var prefix in new[] { "", "date:", "effective-due:", "deadline:" }) Fails(prefix + value + " days");
        foreach (var input in new[] { "date before:3 days", "date after:-3 days", "3 days p1", "3 days at 14:00", "date:3 days at 14:00", "3 weeks", "due:3 days" }) Fails(input);
        foreach (var field in FilterDayWindow.Expressions.Keys)
        {
            foreach (var value in new[] { "", "0", "-3", "3651", "+3", "3 days", "3.0" })
                Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(FilterRule.Pred(field, value).Document()));
            FilterRule.FromDocument(FilterRule.Pred(field, "3650").Document());
        }
        Assert.Equal(FilterRule.Pred("search", "3 days"), Parse("search:\"3 days\""));
    }

    [Fact]
    public void DayWindowsBoundariesMissingDatesAndEffectiveDuePrecedence()
    {
        var rows = new[]
        {
            Task("before", ("due_date", "2026-10-01")), Task("past-start", ("due_date", "2026-10-02")), Task("yesterday", ("due_date", "2026-10-04")),
            Task("today", ("due_date", "2026-10-05")), Task("last", ("due_date", "2026-10-07")), Task("outside", ("due_date", "2026-10-08")),
            Task("deadline", ("deadline_date", "2026-10-06")), Task("both", ("due_date", "2026-10-20"), ("deadline_date", "2026-10-05")), Task("none"),
        };
        foreach (var (input, ids) in new[] { ("3 days", new[] { "today", "last" }), ("-3 days", new[] { "past-start", "yesterday" }), ("effective-due:3 days", new[] { "today", "last", "deadline" }), ("deadline:3 days", new[] { "deadline", "both" }), ("1 day", new[] { "today" }), ("-1 day", new[] { "yesterday" }) })
        {
            var rule = Parse(input);
            Assert.Equal(ids, R.Ids(rows.Where(r => Matches(rule, r))));
        }
        Assert.True(Matches(Parse("NOT 3 days"), Task("none")));
        Assert.False(FilterDayWindow.Matches("2026-10-05junk", "planned_next_days", "3", "2026-10-05", "UTC"));
    }

    [Fact]
    public void DayWindowsUseCivilDaysAcrossDSTLeapDaysAndViewerZones()
    {
        foreach (var zone in Zones)
            foreach (var (today, last, outside) in new[] { ("2026-03-28", "2026-03-30", "2026-03-31"), ("2026-10-24", "2026-10-26", "2026-10-27"), ("2028-02-28", "2028-03-01", "2028-03-02"), ("2026-12-30", "2027-01-01", "2027-01-02") })
            {
                var rule = Parse("3 days");
                foreach (var (day, expected) in new[] { (today, true), (last, true), (outside, false) })
                    Assert.Equal(expected, rule.Matches(Task(day, ("due_date", day)), today, "owner", [], zone));
                var past = Parse("-3 days");
                Assert.True(past.Matches(Task("start", ("due_date", today)), outside, "owner", [], zone));
                Assert.False(past.Matches(Task("end", ("due_date", outside)), outside, "owner", [], zone));
            }
        var fixedTask = Task("fixed", ("due_date", "2026-10-05"), ("due_time", "00:30"), ("time_zone", "Europe/Copenhagen"), ("scheduled_at", "2026-10-04T22:30:00Z"));
        Assert.True(Matches(Parse("1 day"), fixedTask));
        Assert.False(Matches(Parse("1 day"), fixedTask, zone: "America/New_York"));
        Assert.True(Matches(Parse("-1 day"), fixedTask, zone: "America/New_York"));
    }

    [Fact]
    public void ExplicitDateSourcesPreferPlansAndPreserveLegacyDocuments()
    {
        var rows = new[] { Task("plan", ("due_date", "2026-10-05")), Task("deadline", ("deadline_date", "2026-10-05")), Task("both", ("due_date", "2026-10-06"), ("deadline_date", "2026-10-05")), Task("neither") };
        foreach (var (expression, expected) in new[] { ("date:today", new[] { "plan" }), ("effective-due:today", new[] { "plan", "deadline" }), ("deadline on:today", new[] { "deadline", "both" }), ("effective-due:tomorrow", new[] { "both" }), ("due:2026-10-05", new[] { "plan" }), ("today", new[] { "plan" }), ("no date", new[] { "deadline", "neither" }) })
        {
            var rule = Parse(expression);
            Assert.Equal(expected, R.Ids(rows.Where(r => Matches(rule, r))));
            RoundTrips(rule);
        }
        var legacy = new JsonObject { ["version"] = 1, ["root"] = new JsonObject { ["op"] = "predicate", ["field"] = "due", ["value"] = "2026-10-05" } };
        var old = FilterRule.FromDocument(legacy);
        Assert.True(Rec.Same(legacy, old.Document()));
        Assert.False(Matches(old, rows[1]));
        Assert.Equal(FilterRule.Pred("before", "2026-10-06"), Parse("before:2026-10-06"));
        Assert.Equal(FilterRule.Pred("deadline_today", ""), Parse("deadline:today"));
        Assert.Equal(FilterRule.Pred("deadline_next", "7"), Parse("deadline:next7"));
    }

    [Fact]
    public void BeforeAndAfterExcludeBoundariesAndNeverMatchUndatedTasks()
    {
        var rows = new[]
        {
            Task("before", ("due_date", "2026-10-04"), ("deadline_date", "2026-10-06")), Task("on", ("due_date", "2026-10-05"), ("deadline_date", "2026-10-05")),
            Task("after", ("due_date", "2026-10-06"), ("deadline_date", "2026-10-04")), Task("fallback", ("deadline_date", "2026-10-04")), Task("none"),
        };
        foreach (var (expression, expected) in new[] { ("date before: today", new[] { "before" }), ("date after:today", new[] { "after" }), ("effective-due before:today", new[] { "before", "fallback" }), ("effective-due after:today", new[] { "after" }), ("deadline before:today", new[] { "after", "fallback" }), ("deadline after:today", new[] { "before" }) })
        {
            var rule = Parse(expression);
            Assert.Equal(expected, R.Ids(rows.Where(r => Matches(rule, r))));
            Assert.Equal(rule, Parse(rule.Expression(Ctx)));
        }
    }

    [Fact]
    public void DatePhrasesStayRelativeAcrossMidnightLeapDaysAndZones()
    {
        var tomorrow = Parse("date: tomorrow");
        var nextDay = Task("tomorrow", ("due_date", "2026-10-06"));
        Assert.True(Matches(tomorrow, nextDay));
        Assert.False(tomorrow.Matches(nextDay, "2026-10-06", "owner", [], "Europe/Copenhagen"));
        Assert.Equal("tomorrow", tomorrow.Document()["root"]!["value"]!.GetValue<string>());
        foreach (var zone in Zones)
            foreach (var (today, phrase, expected) in new[] { ("2026-10-24", "tomorrow", "2026-10-25"), ("2026-10-25", "in 7 days", "2026-11-01"), ("2026-04-04", "tomorrow", "2026-04-05"), ("2028-02-28", "tomorrow", "2028-02-29"), ("2028-03-01", "1 day ago", "2028-02-29"), ("2026-10-05", "Monday", "2026-10-05"), ("2026-10-05", "next Monday", "2026-10-12"), ("2026-10-05", "January 3", "2027-01-03"), ("2026-10-05", "6 October 2026", "2026-10-06") })
                Assert.Equal(expected, FilterDateReference.Day(FilterDateReference.Canonical(phrase), today, zone, new FilterDatePreferences()));
        Assert.Equal(FilterRule.Pred("planned_on", "in 7 days"), Parse("date: IN   7 DAYS"));
        Assert.Equal(FilterRule.Pred("planned_on", "today"), Parse("date:0 days ago"));
        Assert.Equal(FilterRule.And(FilterRule.Pred("planned_on", "jan 3, 2027"), FilterRule.Not(FilterRule.Pred("no_date", ""))), Parse("date:\"Jan 3, 2027\" AND NOT no date"));
    }

    [Fact]
    public void DateSourceUsesViewerDayForFixedPlansAndFloatingDeadlineFallback()
    {
        var fixedTask = Task("fixed", ("due_date", "2026-10-05"), ("due_time", "00:30"), ("time_zone", "Europe/Copenhagen"), ("scheduled_at", "2026-10-04T22:30:00Z"), ("deadline_date", "2026-10-05"));
        foreach (var expression in new[] { "date:today", "effective-due:today" })
        {
            var rule = Parse(expression);
            Assert.True(Matches(rule, fixedTask)); Assert.False(Matches(rule, fixedTask, zone: "America/New_York"));
        }
        var floating = fixedTask.Clone(); floating["time_zone"] = null; floating["scheduled_at"] = null;
        Assert.True(Matches(Parse("effective-due:today"), floating, zone: "America/New_York"));
        floating["due_date"] = null; floating["due_time"] = null;
        Assert.True(Matches(Parse("effective-due:today"), floating, zone: "America/New_York"));
        Assert.False(Matches(Parse("date:today"), floating, zone: "America/New_York"));
    }

    [Fact]
    public void DateGrammarRejectsAmbiguousWindowsMalformedValuesAndUnsupportedSections()
    {
        foreach (var expression in new[] { "date:", "date:2026-02-30", "date:2026-10-05T12:00:00Z", "date:31 February", "date:+4 hours", "date:in 3651 days", "date:today at 25:00", "date:today p1", "effective-due before:" }) Fails(expression);
        foreach (var value in new JsonNode?[] { null, 1, true, new JsonArray() })
            Assert.Throws<FilterFailure>(() => FilterRule.FromJson(new JsonObject { ["op"] = "predicate", ["field"] = "planned_on", ["value"] = value?.DeepClone() }));
        Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(new JsonObject { ["version"] = 2, ["root"] = FilterRule.Pred("planned_on", "tomorrow").ToJson() }));
        var mixed = Parse("(date: tomorrow OR deadline after: in 7 days) AND search:email");
        Assert.Equal(mixed, Parse(mixed.Expression(Ctx)));
    }

    [Fact]
    public void DateCaptureDefaultsDoNotChooseAPlanForDeadlineFallbackOrWindows()
    {
        Assert.Equal("2026-10-06", Parse("date:tomorrow").CaptureDefaults(Ctx, "2026-10-05", "Australia/Lord_Howe")["due_date"]!.GetValue<string>());
        Assert.Equal("2026-10-12", Parse("deadline on:in 7 days").CaptureDefaults(Ctx, "2026-10-05")["deadline_date"]!.GetValue<string>());
        foreach (var expression in new[] { "effective-due:today", "effective-due before:tomorrow", "effective-due after:yesterday", "date before:tomorrow", "deadline after:today", "NOT date:tomorrow", "date:tomorrow OR date:today", "date:tomorrow AND date:today" })
            Assert.Empty(Parse(expression).CaptureDefaults(Ctx, "2026-10-05"));
    }

    [Fact]
    public void CreationExpressionsCanonicalizeAndRoundTripWithoutChangingOldDateFields()
    {
        foreach (var (input, field, value) in new[] { ("created:today", "created_on", "today"), ("created on:Jan 3 2023", "created_on", "jan 3 2023"), ("created before: -365 days", "created_before", "365 days ago"), ("created after: yesterday", "created_after", "yesterday"), ("created:-0 days", "created_on", "today"), ("created after:\"in 3 days\"", "created_after", "in 3 days") })
        {
            var rule = Parse(input);
            Assert.Equal(FilterRule.Pred(field, value), rule);
            RoundTrips(rule);
            Assert.Empty(rule.CaptureDefaults(Ctx, "2026-10-05"));
        }
        Assert.Equal(FilterRule.Pred("due", "2026-10-05"), Parse("due:2026-10-05"));
        var capture = Parse("created before:-30 days AND #Work").CaptureDefaults(Ctx, "2026-10-05");
        Assert.Equal("work-id", capture["project_id"]!.GetValue<string>()); Assert.Single(capture);
        foreach (var value in new[] { "-3651 days", "--1 days", "-1.5 days", "-１ days", "- days", "today at 14:00", "2026-02-30", "", "tomorrow nonsense" }) Fails("created:" + value);
        foreach (var value in new JsonNode?[] { null, 2, true, new JsonArray() })
            Assert.Throws<FilterFailure>(() => FilterRule.FromJson(new JsonObject { ["op"] = "predicate", ["field"] = "created_on", ["value"] = value?.DeepClone() }));
    }

    [Fact]
    public void CreationFeedbackDoesNotSuggestUnsupportedTimesOrAnotherDateSource()
    {
        foreach (var value in new[] { "today at 14:00", "today at 25:00", "bad date", "", "2026-02-30" })
        {
            var e = Assert.Throws<FilterFailure>(() => FilterCreationReference.Canonical(value));
            Assert.Equal("Enter a creation date without a time. Try today, yesterday or -30 days.", e.Message);
        }
    }

    [Fact]
    public void CreationDatesUseViewerDayExclusiveBoundariesAndNeverPlanningFallback()
    {
        var rows = new[]
        {
            Task("before", ("created_at", "2026-10-04T21:59:59.999Z")), Task("start", ("created_at", "2026-10-04T22:00:00Z")), Task("end", ("created_at", "2026-10-05T23:59:59+02:00")),
            Task("after", ("created_at", "2026-10-05T22:00:00Z")), Task("legacy", ("created_at", "2026-10-05")), Task("unknown", ("due_date", "2026-10-05"), ("deadline_date", "2026-10-05")),
        };
        foreach (var (expression, expected) in new[] { ("created:today", new[] { "start", "end", "legacy" }), ("created before:today", new[] { "before" }), ("created after:today", new[] { "after" }) })
        {
            var rule = Parse(expression);
            Assert.Equal(expected, R.Ids(rows.Where(r => Matches(rule, r))));
        }
        Assert.Equal(new[] { "end", "after", "legacy" }, R.Ids(rows.Where(r => Matches(Parse("created:today"), r, zone: "UTC"))));
        foreach (var value in new[] { "", "not a date", "2026-02-30T12:00:00Z", "2026-10-05T24:00:00Z", "2026-10-05T12:60:00Z", "2026-10-05T12:00:00", "2026-10-05T12:00:00Z junk" })
            Assert.Null(FilterCreationReference.Day(Task("invalid", ("created_at", value)), "UTC"));
        Assert.Null(FilterCreationReference.Day(rows[1], "Invented/Zone"));
    }

    [Fact]
    public void CreationDatesHandleDSTFoldsHalfHourTravelAndCalendarOffsets()
    {
        foreach (var (zone, instant, day) in new[] { ("Europe/Copenhagen", "2026-10-25T00:30:00Z", "2026-10-25"), ("Europe/Copenhagen", "2026-10-25T01:30:00Z", "2026-10-25"), ("Europe/Copenhagen", "2026-03-29T22:00:00Z", "2026-03-30"), ("Australia/Lord_Howe", "2026-10-03T13:30:00Z", "2026-10-04"), ("Pacific/Honolulu", "2026-10-05T00:30:00Z", "2026-10-04"), ("Pacific/Apia", "2011-12-30T10:00:00Z", "2011-12-31") })
        {
            // Historic Samoa (2011) is only right with the IANA database; Windows' zone data lacks it.
            if (OperatingSystem.IsWindows() && zone == "Pacific/Apia") continue;
            Assert.Equal(day, FilterCreationReference.Day(Task("timed", ("created_at", instant)), zone));
        }
        Assert.Equal("2026-03-29", FilterDateReference.Day(FilterCreationReference.Canonical("-1 days"), "2026-03-30", "Europe/Copenhagen", new FilterDatePreferences()));
        Assert.Equal("2024-02-29", FilterDateReference.Day(FilterCreationReference.Canonical("-1 days"), "2024-03-01", "Australia/Lord_Howe", new FilterDatePreferences()));
    }

    [Fact]
    public void ClockFiltersCanonicalizeAndExcludeTheBoundaryMinute()
    {
        var rows = new[]
        {
            Task("before", ("due_date", "2026-10-05"), ("due_time", "13:59:00")), Task("on", ("due_date", "2026-10-05"), ("due_time", "14:00")),
            Task("after", ("due_date", "2026-10-06"), ("due_time", "14:01")), Task("all-day", ("due_date", "2026-10-05")), Task("deadline", ("deadline_date", "2026-10-05")),
        };
        foreach (var (expression, expected) in new[] { ("time before: 2 PM", new[] { "before" }), ("time:14:00", new[] { "on" }), ("time after:2pm", new[] { "after" }), ("today & time before:14:00", new[] { "before" }) })
        {
            var rule = Parse(expression);
            Assert.Equal(expected, R.Ids(rows.Where(r => Matches(rule, r))));
            RoundTrips(rule);
            Assert.True(rule.CaptureDefaults(Ctx, "2026-10-05").Count == 0 || expression.StartsWith("today"));
        }
        foreach (var (raw, expected) in new[] { ("12am", "00:00"), ("12 PM", "12:00"), ("1:05 AM", "01:05"), ("23:59", "23:59"), ("0:00", "00:00") }) Assert.Equal(expected, FilterTimeReference.Canonical(raw));
    }

    [Fact]
    public void DatedTimeFiltersCompareInstantsAndExcludeDateOnlyDeadlineFallback()
    {
        var rows = new[]
        {
            Task("past", ("due_date", "2026-10-04"), ("due_time", "23:59")), Task("before", ("due_date", "2026-10-05"), ("due_time", "13:59")), Task("on", ("due_date", "2026-10-05"), ("due_time", "14:00")),
            Task("after", ("due_date", "2026-10-05"), ("due_time", "14:01")), Task("future", ("due_date", "2026-10-06"), ("due_time", "01:00")), Task("all-day", ("due_date", "2026-10-04")), Task("deadline", ("deadline_date", "2026-10-04")),
        };
        foreach (var (expression, expected) in new[] { ("date before:today at 2pm", new[] { "past", "before" }), ("date:today at 14:00", new[] { "on" }), ("date after:today at 2pm", new[] { "after", "future" }), ("effective-due before:today at 2pm", new[] { "past", "before" }), ("date:today & time before:2pm", new[] { "before" }) })
        {
            var rule = Parse(expression);
            Assert.Equal(expected, R.Ids(rows.Where(r => Matches(rule, r))));
            Assert.Equal(rule, Parse(rule.Expression(Ctx)));
            Assert.True(rule.CaptureDefaults(Ctx, "2026-10-05").Count == 0 || expression.Contains("date:today &"));
        }
        Assert.Equal(FilterRule.Pred("planned_before", "tomorrow at 14:00"), Parse("date before: Tomorrow AT 2 PM"));
    }

    [Fact]
    public void TimedFiltersFollowViewerZoneAndPreserveTheChosenRepeatedInstant()
    {
        var fixedTask = Task("fixed", ("due_date", "2026-10-05"), ("due_time", "00:30:00"), ("time_zone", "Europe/Copenhagen"), ("scheduled_at", "2026-10-04T22:30:00Z"));
        Assert.True(Matches(Parse("time:00:30"), fixedTask));
        Assert.True(Matches(Parse("time:6:30pm"), fixedTask, zone: "America/New_York"));
        Assert.True(Matches(Parse("date: yesterday at 6:30pm"), fixedTask, zone: "America/New_York"));
        Assert.False(Matches(Parse("date: today at 6:30pm"), fixedTask, zone: "America/New_York"));
        var first = Task("fold", ("due_date", "2026-10-25"), ("due_time", "02:30"), ("time_zone", "Europe/Copenhagen"), ("scheduled_at", "2026-10-25T00:30:00Z"));
        var on = Parse("date:2026-10-25 at 02:30"); var after = Parse("date after:2026-10-25 at 02:30");
        Assert.True(Matches(on, first)); Assert.False(Matches(after, first));
        first["scheduled_at"] = "2026-10-25T01:30:00Z";
        Assert.False(Matches(on, first)); Assert.True(Matches(after, first)); Assert.True(Matches(Parse("time:02:30"), first));
    }

    [Fact]
    public void DatedTimeBoundariesUseNativeGapResolutionAndRelativeDays()
    {
        foreach (var (day, zone, requested, resolved) in new[] { ("2026-03-29", "Europe/Copenhagen", "02:15", "03:00"), ("2026-10-04", "Australia/Lord_Howe", "02:15", "02:30") })
        {
            var row = Task("gap", ("due_date", day), ("due_time", resolved), ("time_zone", zone));
            var rule = Parse("date: today at " + requested);
            Assert.True(rule.Matches(row, day, "owner", [], zone));
            Assert.False(rule.Matches(row, "2026-10-05", "owner", [], zone));
        }
        // Windows' own time zone data has no history for Samoa's 2011 date-line change, so this one
        // historic case only holds where the IANA database is used (macOS, Linux).
        if (!OperatingSystem.IsWindows())
            Assert.Null(FilterTimeReference.Boundary("2011-12-30 at 12:00", "2011-12-29", "Pacific/Apia", new FilterDatePreferences()));
    }

    [Fact]
    public void TimeGrammarRejectsMalformedRulesAndNeverNormalizesInvalidTasks()
    {
        foreach (var expression in new[] { "time:", "time:25:00", "time:13pm", "time:12:60", "time:14:0", "time:+2 hours", "time:now", "time:1 4:00", "time:14:00Z", "date:today at 2pm at 3pm", "date:tomorrow at now", "deadline on:today at 2pm", "deadline before:today at 14:00" }) Fails(expression);
        foreach (var value in new JsonNode?[] { null, 14, true, new JsonArray() })
            Assert.Throws<FilterFailure>(() => FilterRule.FromJson(new JsonObject { ["op"] = "predicate", ["field"] = "planned_time_before", ["value"] = value?.DeepClone() }));
        var rule = Parse("time before:23:59");
        var bad = new (string, JsonNode?)[][]
        {
            [("due_time", "14:00")], [("due_date", "2026-02-30"), ("due_time", "14:00")], [("due_date", "2026-10-05"), ("due_time", "25:00")],
            [("due_date", "2026-10-05"), ("due_time", "14:00:99")], [("due_date", "2026-10-05"), ("due_time", "14:00"), ("time_zone", "Missing/Zone")],
        };
        foreach (var fields in bad) Assert.False(Matches(rule, Task("bad", fields)));
    }

    [Fact]
    public void ElapsedWindowGrammarRoundTripBoundsAndDateOnlyRejection()
    {
        foreach (var (source, expected) in new[] { ("now", "now"), ("+4 hours", "+4 hours"), ("in one minute", "+1 minute"), ("in 120 minutes", "+2 hours"), ("-30 minutes", "-30 minutes"), ("+168 hours", "+168 hours") })
            foreach (var prefix in new[] { "date before", "date after", "effective-due before", "effective-due after" })
            {
                var rule = Parse(prefix + ":" + source);
                Assert.Equal(rule, Parse(rule.Expression(Ctx)));
                Assert.Equal(rule, FilterRule.FromDocument(rule.Document()));
                Assert.True(rule.UsesClockWindow); Assert.Contains(expected, rule.Expression(Ctx));
                Assert.Empty(rule.CaptureDefaults(Ctx, "2026-10-08"));
            }
        foreach (var bad in new[] { "date:now", "deadline before:+4 hours", "created before:now", "time before:now", "date before:+169 hours", "date before:+10081 minutes", "date before:+0 hours", "date before:+-2 hours", "date after:-one thousand minutes", "date before:+4 hours at 2pm", "date before:+999999999999999999999 hours" }) Fails(bad);
        Assert.Equal(FilterRule.Pred("before", "2026-10-08"), Parse("before:2026-10-08"));
    }

    [Fact]
    public void ElapsedWindowStrictMinutesAndTimedPlanRequirement()
    {
        var now = R.T("2026-10-08T10:00:59Z");
        JsonObject Row(string id, string day, string clock) => Task(id, ("due_date", day), ("due_time", clock));
        var rows = new[] { Row("past", "2026-10-07", "23:59"), Row("inside", "2026-10-08", "13:59"), Row("edge", "2026-10-08", "14:00"), Row("after", "2026-10-08", "14:01"), Row("all-day", "2026-10-08", ""), Row("bad-clock", "2026-10-08", "25:00"), Task("deadline-only", ("deadline_date", "2026-10-07")) };
        List<string> Ids(string expr) { var r = Parse(expr); return R.Ids(rows.Where(t => r.Matches(t, "2026-10-08", "a", [], "UTC", now: now))); }
        Assert.Equal(new[] { "past", "inside" }, Ids("date before:+4 hours"));
        Assert.Equal(new[] { "after" }, Ids("date after:+4 hours"));
        Assert.Equal(new[] { "past", "inside" }, Ids("effective-due before:+4 hours"));
        Assert.Equal(new[] { "inside" }, Ids("date after:now & date before:+4 hours"));
        Assert.Equal(new[] { "past" }, Ids("date before:-30 minutes"));
    }

    [Fact]
    public void ElapsedWindowMissingReaderClockFailsClosedThroughNegationAndBooleanGroups()
    {
        var row = Task("safe");
        foreach (var input in new[] { "date before:now", "NOT date before:now", "all OR date after:+1 hour", "NOT (date after:now AND p1)" })
        {
            var rule = Parse(input);
            Assert.False(rule.Matches(row, "2026-10-08", "a", [], "UTC"));
            Assert.False(rule.ResultMatches(row, Ctx, "2026-10-08", "UTC"));
        }
        var sections = Parse("NOT date before:now, all");
        Assert.True(sections.Matches(row, "2026-10-08", "a", [], "UTC"));
        Assert.Equal(new[] { 0, 1 }, TaskGrouping.QueryGroups([row], sections, "none", Ctx, "2026-10-08", "UTC").Select(g => g.Tasks.Count).ToArray());
    }

    [Fact]
    public void ElapsedWindowsUseAbsoluteElapsedTimeThroughDSTTravelAndMidnight()
    {
        foreach (var (instant, expected) in new[] { ("2026-03-29T00:30:00Z", "2026-03-29T04:30:00Z"), ("2026-10-25T00:30:00Z", "2026-10-25T04:30:00Z"), ("2026-10-03T15:15:00Z", "2026-10-03T19:15:00Z"), ("2026-10-08T23:30:00Z", "2026-10-09T03:30:00Z") })
        {
            var now = R.T(instant);
            Assert.Equal(R.T(expected), FilterClockWindow.Boundary("+4 hours", now));
            var fixedTask = Task("fixed", ("due_date", "2026-10-09"), ("due_time", "00:00"), ("time_zone", "Europe/Copenhagen"), ("scheduled_at", "2026-10-08T22:00:00Z"));
            var rule = Parse("date before:+4 hours");
            Assert.Equal(rule.Matches(fixedTask, "2026-10-08", "a", [], "Europe/Copenhagen", now: now), rule.Matches(fixedTask, "2026-10-08", "a", [], "Pacific/Honolulu", now: now));
            fixedTask["time_zone"] = null; fixedTask["scheduled_at"] = null;
            if (instant.EndsWith("23:30:00Z"))
            {
                Assert.True(rule.Matches(fixedTask, "2026-10-08", "a", [], "UTC", now: now));
                Assert.False(rule.Matches(fixedTask, "2026-10-08", "a", [], "Pacific/Honolulu", now: now));
            }
        }
    }

    [Fact]
    public void ElapsedQueriesKeepRelativeDocumentThroughSectionGrouping()
    {
        var rule = Parse("date before:+4 hours, date after:now & date before:+4 hours");
        var restored = FilterRule.FromDocument(rule.Document());
        Assert.Equal(rule, restored);
        var now = R.T("2026-10-08T10:00:00Z");
        var rows = new[] { Task("past", ("due_date", "2026-10-07"), ("due_time", "09:00")), Task("next", ("due_date", "2026-10-08"), ("due_time", "13:00")) };
        var groups = TaskGrouping.QueryGroups(rows, restored, "none", Ctx, "2026-10-08", "UTC", now: now);
        Assert.Equal(2, groups.Count);
        Assert.Equal(new HashSet<string> { "past", "next" }, groups[0].Tasks.Select(t => t.Id()).ToHashSet());
        Assert.Equal(new[] { "next" }, R.Ids(groups[1].Tasks));
        Assert.Empty(restored.CaptureDefaults(Ctx, "2026-10-08"));
    }

    [Fact]
    public void DatePreferenceFilterGroupingDefaultsAndTimedBoundaries()
    {
        var prefs = new FilterDatePreferences(6, 1); var day = "2026-10-08";
        var local = new FilterContext { Projects = Ctx.Projects, Sections = Ctx.Sections, Labels = Ctx.Labels, UserId = "owner", DatePreferences = prefs };
        var rule = Parse("date:next week, deadline:this weekend", local);
        Assert.Equal(rule, FilterRule.FromDocument(rule.Document())); Assert.Equal(rule, Parse(rule.Expression(local), local));
        var rows = new[] { Task("friday", ("due_date", "2026-10-09"), ("due_time", "13:59")), Task("monday", ("due_date", "2026-10-12")), Task("sunday", ("deadline_date", "2026-10-11")) };
        var groups = TaskGrouping.QueryGroups(rows, rule, "none", local, day, "UTC");
        Assert.Equal(new[] { new[] { "friday" }, new[] { "sunday" } }, groups.Select(g => R.Ids(g.Tasks).ToArray()).ToArray());
        Assert.Equal("2026-10-09", Parse("date:next week", local).CaptureDefaults(local, day, "UTC")["due_date"]!.GetValue<string>());
        var timed = Parse("date before:next week at 14:00", local);
        Assert.True(timed.Matches(rows[0], day, "owner", [], "UTC", datePreferences: prefs));
    }

    [Fact]
    public void DatePreferenceUnsupportedContextFailsClosedThroughNegationAndSafeIndependentQueries()
    {
        var row = Task("safe");
        var missing = new FilterContext { Projects = Ctx.Projects, Sections = Ctx.Sections, Labels = Ctx.Labels, UserId = "owner", DatePreferences = null };
        foreach (var input in new[] { "date:next week", "NOT deadline:this weekend", "all OR created before:next weekend", "NOT (date before:next week at 14:00 AND p1)" })
        {
            var rule = Parse(input);
            Assert.Throws<FilterFailure>(() => rule.Validate(missing));
            Assert.False(rule.Matches(row, "2026-10-08", "owner", [], "UTC", datePreferencesUnsupported: true));
        }
        var sections = Parse("NOT date:next week, all");
        Assert.True(sections.Matches(row, "2026-10-08", "owner", [], "UTC", datePreferencesUnsupported: true));
        Assert.Equal(new[] { 0, 1 }, TaskGrouping.QueryGroups([row], sections, "none", missing, "2026-10-08", "UTC").Select(g => g.Tasks.Count).ToArray());
    }

    [Fact]
    public void DatePreferencesDocumentAndWeekdayResolution()
    {
        var d = new FilterDatePreferences();
        Assert.True(Rec.Same(d.Document(), FilterDatePreferences.FromDocument(d.Document()).Document()));
        Assert.Equal(new FilterDatePreferences(), FilterDatePreferences.FromDocument(null));
        foreach (var bad in new[] { "{\"version\":2,\"next_week\":2,\"weekend\":7}", "{\"version\":1,\"next_week\":0,\"weekend\":7}", "{\"version\":1,\"next_week\":2,\"weekend\":8}", "{\"version\":1,\"next_week\":2.5,\"weekend\":7}", "{\"version\":1,\"next_week\":\"2\",\"weekend\":7}" })
            Assert.Throws<FilterFailure>(() => FilterDatePreferences.FromDocument(Rec.Parse(bad)));
        var thursday = new DateOnly(2026, 10, 8);
        Assert.Equal(new DateOnly(2026, 10, 12), d.Resolve("next week", thursday));
        Assert.Equal(new DateOnly(2026, 10, 10), d.Resolve("this weekend", thursday));
        Assert.Equal(new DateOnly(2026, 10, 17), d.Resolve("next weekend", thursday));
        Assert.Equal(new DateOnly(2026, 10, 10), d.Resolve("this weekend", new DateOnly(2026, 10, 10)));
        Assert.Equal(new DateOnly(2026, 10, 19), d.Resolve("next week", new DateOnly(2026, 10, 12)));
        Assert.Null(d.Resolve("soon", thursday));
        var row = FilterDatePreferences.Row([R.O(("id", "dates"), ("user_id", "ABC")), R.O(("id", "dates"), ("user_id", "x"))], "abc");
        Assert.Equal("ABC", row!.Str("user_id"));
    }

    [Fact]
    public void FutureSettingsAndUnknownEnvelopeRequireUpgrade()
    {
        var future = FilterRule.Pred("search", "Task").ToJson(); future["case_sensitive"] = true;
        Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(new JsonObject { ["version"] = 1, ["root"] = future }));
        var leaf = FilterRule.Pred("today", "");
        foreach (var rule in new[] { leaf, FilterRule.And(leaf), FilterRule.Or(leaf), FilterRule.Not(leaf), FilterRule.Sections(leaf, FilterRule.Pred("overdue", "")) })
        {
            var fields = rule.ToJson(); fields["future_options"] = new JsonObject { ["mode"] = "new semantics" };
            var e = Assert.Throws<FilterFailure>(() => FilterRule.FromJson(fields));
            Assert.Contains("Update Taskfold", e.Message);
        }
        var doc = leaf.Document(); doc["evaluation_zone"] = "UTC";
        Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(doc));
        foreach (var root in new JsonNode[]
        {
            new JsonObject { ["op"] = "and", ["children"] = new JsonArray(leaf.ToJson(), future.DeepClone()) },
            new JsonObject { ["op"] = "or", ["children"] = new JsonArray(future.DeepClone()) },
            new JsonObject { ["op"] = "not", ["child"] = future.DeepClone() },
            new JsonObject { ["op"] = "sections", ["children"] = new JsonArray(future.DeepClone(), FilterRule.Pred("overdue", "").ToJson()) },
        }) Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(new JsonObject { ["version"] = 1, ["root"] = root }));
    }

    [Fact]
    public void FutureQueryStaysUntouchedInItsRowAndSupportedDocumentsStillWork()
    {
        var document = new JsonObject { ["version"] = 1, ["root"] = new JsonObject { ["op"] = "predicate", ["field"] = "search", ["value"] = "email", ["case_sensitive"] = true } };
        var row = R.O(("id", "11111111-1111-4111-8111-111111111111"), ("name", "Future query"), ("query_ast", document));
        var before = row.Clone();
        Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(row["query_ast"]));
        Assert.True(Rec.Same(before, row)); // Refusing to decode never rewrites the stored row.
        var legacy = new JsonObject { ["version"] = 1, ["root"] = new JsonObject { ["op"] = "predicate", ["field"] = "all", ["value"] = "" } };
        Assert.Equal(FilterRule.Pred("all", ""), FilterRule.FromDocument(legacy));
        var noValue = new JsonObject { ["version"] = 1, ["root"] = new JsonObject { ["op"] = "predicate", ["field"] = "all" } };
        Assert.Equal(FilterRule.Pred("all", ""), FilterRule.FromDocument(noValue));
        Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(null));
        Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(new JsonObject()));
    }
}
