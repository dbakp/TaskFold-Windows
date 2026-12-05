using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.QT;

namespace Taskfold.Core.Tests;

public class RecurrenceTests
{
    static JsonObject Rule(JsonNode? n) => (JsonObject)n!;

    [Fact]
    public void WeekdaySetsAndMultiWeekIntervalsHaveOneRuleAndCleanTitle()
    {
        var p = Quick("Review every 2 weeks on mon, wed and fri until 2026-12-31 for 7 occurrences at 9am !30mb p2 ~25m");
        Assert.Equal("Review", p.Title); Assert.Empty(p.Warnings);
        var r = Rule(Upd(p, "recurrence_pattern"));
        Assert.Equal("weekly", r.StrOr("type")); Assert.True(IsNum(r["interval"], 2));
        Assert.Equal([1, 3, 5], ((JsonArray)r["daysOfWeek"]!).Select(Row.IntegerOf).ToArray());
        Assert.True(IsNum(r["count"], 7)); Assert.Equal("2026-12-31", r.StrOr("endDate"));
        Assert.True(IsStr(Upd(p, "due_date"), "2026-10-07")); Assert.True(IsStr(Upd(p, "due_time"), "09:00"));
        Assert.True(IsNum(Upd(p, "duration_minutes"), 25)); Assert.True(IsNum(Upd(p, "priority"), 2));
        Assert.Equal(1, ((JsonArray)Upd(p, "reminder_specs")!).Count(x => x is JsonObject o && Row.NumberOf(o["offset_minutes"]) == -30));
        Assert.Single(p.Tokens, t => t.Group == "recurrence");
    }

    [Fact]
    public void WorkdayWeekendAndSingleWeekdayStartsAreExplicit()
    {
        Assert.True(IsStr(Upd(Quick("Review every weekday"), "due_date"), "2026-10-06"));
        Assert.True(IsStr(Upd(Quick("Review every weekend"), "due_date"), "2026-10-10"));
        Assert.True(IsStr(Upd(Quick("Review every tuesday"), "due_date"), "2026-10-13"));
        Assert.True(IsStr(Upd(Quick("Review every tuesday starting 2026-10-06"), "due_date"), "2026-10-06"));
    }

    [Theory]
    [InlineData("every first monday", "2026-11-02", 1)]
    [InlineData("every month on the last friday", "2026-10-30", -1)]
    [InlineData("every fifth monday", "2026-11-30", 5)]
    public void MonthlyNthLastPhrasesResolveFirstOccurrence(string phrase, string day, int ordinal)
    {
        var p = Quick("Review " + phrase);
        Assert.Equal("Review", p.Title); Assert.True(IsStr(Upd(p, "due_date"), day));
        Assert.True(IsNum(Rule(Upd(p, "recurrence_pattern"))["weekdayOrdinal"], ordinal));
    }

    [Fact]
    public void ExplicitDayPhraseResolvesFirstOccurrence()
    {
        var p = Quick("Review every 2 months on the 31st starting 2026-02-01");
        Assert.True(IsStr(Upd(p, "due_date"), "2026-02-28"));
        Assert.True(IsNum(Rule(Upd(p, "recurrence_pattern"))["dayOfMonth"], 31)); Assert.True(IsNum(Rule(Upd(p, "recurrence_pattern"))["interval"], 2));
    }

    [Fact]
    public void YearlyLeapAndOtherIntervalsKeepAnchors()
    {
        var p = Quick("Birthday every year on february 29 starting 2027-01-01");
        Assert.Equal("Birthday", p.Title); Assert.True(IsStr(Upd(p, "due_date"), "2027-02-28"));
        Assert.True(IsNum(Rule(Upd(p, "recurrence_pattern"))["dayOfMonth"], 29)); Assert.True(IsNum(Rule(Upd(p, "recurrence_pattern"))["monthOfYear"], 2));
        Assert.True(IsNum(Rule(Upd(Quick("Review every other year"), "recurrence_pattern"))["interval"], 2));
        Assert.True(IsNum(Rule(Upd(Quick("Review monthly", "2026-01-31"), "recurrence_pattern"))["dayOfMonth"], 31));
    }

    [Theory]
    [InlineData("every monday until 2026-12-31")]
    [InlineData("every 0 days until 2026-12-31")]
    [InlineData("every sixth friday")]
    [InlineData("every 999999999999999999999 months starting 2026-12-31")]
    [InlineData("every year on april 31")]
    [InlineData("every day until 2026-02-30")]
    [InlineData("every day starting 2026-12-31 until 2026-10-01")]
    [InlineData("every day for 0 occurrences")]
    public void DeclinedAndInvalidPhrasesCannotBecomeDatesOrRules(string phrase)
    {
        ISet<string> declined = phrase == "every monday until 2026-12-31" ? new HashSet<string> { "recurrence" } : new HashSet<string>();
        var p = Quick("Review " + phrase, disabled: declined);
        Assert.Equal("Review " + phrase, p.Title); Assert.Null(Upd(p, "recurrence_pattern")); Assert.Null(Upd(p, "due_date"));
    }

    [Fact]
    public void EscapedQuotedAndConflictingPhrasesStayLiteral()
    {
        var escaped = Quick(@"Review \every monday until 2026-12-31");
        Assert.Equal("Review every monday until 2026-12-31", escaped.Title); Assert.Empty(escaped.Updates);
        Assert.Empty(Quick("Review \"every monday until 2026-12-31\"").Updates);
        var conflict = Quick("Review every monday every friday");
        Assert.Equal("Review every monday every friday", conflict.Title); Assert.Empty(conflict.Updates); Assert.NotEmpty(conflict.Warnings);
    }

    [Fact]
    public void RepeatBoundsAreNotOrdinaryPlanDatesAndNewRuleClearsOldEnd()
    {
        var p = Quick("Review every 3 days starting 2026-11-01 until 2026-12-31 for 4 occurrences");
        Assert.Equal("Review", p.Title); Assert.True(IsStr(Upd(p, "due_date"), "2026-11-01"));
        var old = Task("2026-10-06", """{"type":"daily","interval":1,"endDate":"2026-10-10"}"""); old["recurrence_end_date"] = "2026-10-10";
        var result = p.Applying(old);
        Assert.Null(result["recurrence_end_date"]); Assert.Equal("2026-12-31", Rule(result["recurrence_pattern"]).StrOr("endDate"));
        Assert.Empty(Quick("Review every day", disabled: new HashSet<string> { "due_date" }).Updates);
    }

    [Fact]
    public void MissingFifthWeekdaySkipsWholeMonthsAndLastWeekdayDoesNotDrift()
    {
        Assert.Equal("2027-03-29", NextKey(Task("2026-11-30", """{"type":"monthly","interval":1,"weekdayOrdinal":5,"weekday":1}""")));
        Assert.Equal("2026-11-27", NextKey(Task("2026-10-30", """{"type":"monthly","interval":1,"weekdayOrdinal":-1,"weekday":5}""")));
    }

    [Fact]
    public void MonthlyAndYearlyClampsRetainIntentAfterShortMonths()
    {
        var t = Quick("Review monthly", "2026-01-31").Applying(NewTask());
        var day = "2026-01-31";
        foreach (var expected in new[] { "2026-02-28", "2026-03-31", "2026-04-30" })
        {
            t["due_date"] = day;
            day = NextKey(t)!; Assert.Equal(expected, day);
        }
        var leap = Task("2027-02-28", """{"type":"yearly","interval":1,"monthOfYear":2,"dayOfMonth":29}""");
        Assert.Equal("2028-02-29", NextKey(leap));
        leap["due_date"] = "2028-02-29";
        Assert.Equal("2029-02-28", NextKey(leap));
    }

    [Fact]
    public void LateCompletionSkipsMissedDatesWithoutUsingCompletionAsScheduledAnchor()
    {
        var scheduled = Task("2026-01-10", """{"type":"monthly","interval":3,"dayOfMonth":10}""");
        var change = Complete(scheduled, "2026-09-19");
        Assert.Equal(2, change.Count); Assert.Equal("2026-10-10", Str(change.Last().Fields, "due_date"));
        var dynamic = Task("2026-01-10", """{"type":"monthly","interval":3,"fromCompletion":true}""");
        Assert.Equal("2026-12-19", Str(Complete(dynamic, "2026-09-19").Last().Fields, "due_date"));
        var daily = Task("1900-01-01", """{"type":"daily","interval":1}""");
        Assert.Equal("2026-09-20", Str(Complete(daily, "2026-09-19").Last().Fields, "due_date"));
    }

    [Fact]
    public void MultiWeekCatchupPreservesSelectedCycleAndRemainingCount()
    {
        var t = Task("2026-10-05", """{"type":"weekly","interval":2,"daysOfWeek":[1,3],"count":3}""");
        var next = Complete(t, "2026-10-08");
        Assert.Equal("2026-10-19", Str(next.Last().Fields, "due_date")); Assert.True(IsNum(Rule(next.Last().Fields["recurrence_pattern"])["count"], 2));
        Assert.Equal("2026-10-21", Str(Complete(t, "2026-10-19").Last().Fields, "due_date"));
    }

    [Fact]
    public void CompletionBasedFixedZoneCrossesDstAndTravelWithOneSuccessor()
    {
        var t = Quick("Review every! 2 days starting 2026-10-23").Applying(NewTask());
        t["due_time"] = "09:00"; t["time_zone"] = "Europe/Copenhagen";
        var completion = Iso("2026-10-25T00:30:00Z");
        var a = TaskCompletion.Complete(t, [], completion, Z());
        var b = TaskCompletion.Complete(t, [], completion, Z("America/New_York"));
        Assert.Equal("2026-10-27", Str(a.Last().Fields, "due_date")); Assert.Equal("2026-10-27T08:00:00Z", Str(a.Last().Fields, "scheduled_at"));
        Assert.Equal(a.Last().RecordId, b.Last().RecordId); Assert.Equal(Str(a.Last().Fields, "scheduled_at"), Str(b.Last().Fields, "scheduled_at"));
    }

    [Fact]
    public void NewRulesRespectCountEndAndRejectMalformedUnsafeNumbers()
    {
        var t = Task("2026-10-30", """{"type":"monthly","interval":1,"weekdayOrdinal":-1,"weekday":5,"endDate":"2026-11-27"}""");
        Assert.Equal(2, Complete(t, "2026-11-26").Count);
        Assert.Single(Complete(t, "2026-11-27"));
        foreach (var rule in new[] { """{"type":"yearly","interval":1e999}""", """{"type":"monthly","weekdayOrdinal":0,"weekday":5}""", """{"type":"daily","interval":1.5}""", """{"type":"weekly","daysOfWeek":[99]}""" })
        {
            JsonObject r;
            try { r = J(rule); } catch (Exception) { continue; }
            t["recurrence_pattern"] = r; Assert.Null(NextKey(t));
        }
    }

    [Fact]
    public void SummaryDisclosesScopeAnchorBoundsAndOccurrenceLimit()
    {
        var p = Quick("Review every! 2 months on last friday until 2027-12-31 for 5 occurrences");
        var summary = Recurrence.Summary(Rule(Upd(p, "recurrence_pattern")));
        foreach (var text in new[] { "Every 2 months", "Last Friday", "From completion", "2027-12-31", "5 left" }) Assert.Contains(text, summary);
    }

    [Theory]
    [InlineData("""{"type":"weekly","interval":2,"daysOfWeek":[1,5],"fromCompletion":true}""", "2026-10-07", "2026-10-23")]
    [InlineData("""{"type":"monthly","interval":2,"weekdayOrdinal":-1,"weekday":5,"fromCompletion":true}""", "2026-10-30", "2027-01-29")]
    [InlineData("""{"type":"yearly","interval":1,"monthOfYear":2,"dayOfMonth":29,"fromCompletion":true}""", "2026-10-30", "2028-02-29")]
    public void CompletionCalendarConstraintsNeverShortenTheWaitingInterval(string rule, string completed, string expected)
        => Assert.Equal(expected, Str(Complete(Task("2026-10-05", rule), completed).Last().Fields, "due_date"));

    [Fact]
    public void LegacyUnspecifiedMonthEndIsStabilizedInTheSuccessor()
    {
        var original = Task("2026-01-31", """{"type":"monthly","interval":1}""");
        var first = Complete(original, "2026-01-31").Last().Fields;
        Assert.Equal("2026-02-28", first.StrOr("due_date"));
        Assert.True(IsNum(Rule(first["recurrence_pattern"])["dayOfMonth"], 31));
        Assert.Equal("2026-03-31", Str(Complete(first, "2026-02-28").Last().Fields, "due_date"));
    }

    [Theory]
    [InlineData("every day until next banana")]
    [InlineData("every monday and bananas starting 2027-01-01")]
    [InlineData("every day for 3 weeks")]
    [InlineData("every week on monday, banana until 2027-12-31")]
    [InlineData("every monday and every friday")]
    [InlineData("every monday and 2027-01-01")]
    public void UnsupportedSuffixesAndWeekdayListsRemainWholeLiterals(string phrase)
    {
        var p = Quick("Review " + phrase);
        Assert.Equal("Review " + phrase, p.Title); Assert.Empty(p.Updates); Assert.NotEmpty(p.Warnings);
    }

    [Fact]
    public void RepeatQuickEntryUsesSourceZoneAndShowsLegacyEndLimit()
    {
        var t = NewTask(); t["time_zone"] = "Europe/Copenhagen"; t["due_time"] = "09:00";
        var now = Iso("2026-10-05T23:30:00Z");
        var p = new QuickEntry("Review daily", now, Z("America/New_York"), null, null, t);
        Assert.True(IsStr(Upd(p, "due_date"), "2026-10-06"));
        t["recurrence_pattern"] = J("""{"type":"weekly","interval":1}"""); t["recurrence_end_date"] = "2026-12-31";
        Assert.Contains("2026-12-31", Recurrence.Summary(Recurrence.Effective(t)));
    }

    [Fact]
    public void LegacyEmptyEndDateRemainsAnUnlimitedRule()
    {
        var t = Task("2026-10-06", """{"type":"daily","interval":1,"endDate":""}""");
        Assert.Equal("2026-10-07", NextKey(t));
        var r = Rule(t["recurrence_pattern"]).Clone(); r["endDate"] = 123;
        Assert.False(Recurrence.Valid(r));
    }

    static string Multi(string days, int interval = 1) => $$"""{"type":"monthly","interval":{{interval}},"daysOfMonth":{{days}}}""";

    [Fact]
    public void MultipleMonthlyDatesStayWithinActiveMonthsAndKeepInterval()
    {
        var t = Task("2026-01-01", Multi("[1,15,31]", 2));
        foreach (var expected in new[] { "2026-01-15", "2026-01-31", "2026-03-01", "2026-03-15", "2026-03-31", "2026-05-01" })
        {
            var next = Complete(t, t.StrOr("due_date")).Last();
            Assert.Equal(expected, next.Fields.StrOr("due_date")); t = next.Fields.Clone();
            Assert.Equal([1, 15, 31], ((JsonArray)Rule(t["recurrence_pattern"])["daysOfMonth"]!).Select(Row.IntegerOf).ToArray()); Assert.Null(Rule(t["recurrence_pattern"])["dayOfMonth"]);
        }
    }

    [Fact]
    public void MonthlyDatesClampOnceThenRecoverAllRequestedDays()
    {
        var t = Task("2027-01-31", Multi("[30,31]"));
        foreach (var expected in new[] { "2027-02-28", "2027-03-30", "2027-03-31", "2027-04-30", "2027-05-30" })
        {
            var next = Complete(t, t.StrOr("due_date")).Last();
            Assert.Equal(expected, next.Fields.StrOr("due_date")); t = next.Fields.Clone();
        }
        Assert.Equal("2028-02-29", NextKey(Task("2028-01-31", Multi("[29,30,31]"))));
    }

    [Theory]
    [InlineData("2026-03-10", "2026-03-15")]
    [InlineData("2026-03-15", "2026-03-31")]
    [InlineData("2026-04-10", "2026-05-01")]
    [InlineData("2090-04-10", "2090-05-01")]
    public void LateCompletionFindsRemainingActiveMonthDateOrNextCycle(string at, string expected)
        => Assert.Equal(expected, Str(Complete(Task("2026-01-01", Multi("[1,15,31]", 2)), at).Last().Fields, "due_date"));

    [Fact]
    public void CompletionBasedMonthlySetWaitsEntireInterval()
    {
        var t = Task("2026-01-01", """{"type":"monthly","interval":2,"daysOfMonth":[1,15,31],"fromCompletion":true}""");
        Assert.Equal("2026-03-31", Str(Complete(t, "2026-01-16").Last().Fields, "due_date"));
        Assert.Equal("2026-03-15", Str(Complete(t, "2026-01-15").Last().Fields, "due_date"));
    }

    [Fact]
    public void MonthlyDateSetCountAndEndApplyToActualUniqueOccurrences()
    {
        var t = Task("2027-01-31", """{"type":"monthly","interval":1,"daysOfMonth":[30,31],"count":3,"endDate":"2027-03-30"}""");
        Assert.Equal(["2027-02-28", "2027-03-30"], Recurrence.Preview(t, Civil.Parse("2027-01-31")!.Value).Select(Civil.Key).ToArray());
        Assert.Null(NextKey(Task("2027-01-31", """{"type":"monthly","interval":1,"daysOfMonth":[30,31],"count":1,"endDate":"2027-03-30"}""")));
    }

    [Fact]
    public void MonthlySetRejectsAmbiguousInvalidAndNonMonthlyDefinitions()
    {
        Assert.Equal("Every month · Day 31", Recurrence.Summary(J(Multi("[31]"))));
        var rules = new List<JsonObject>();
        foreach (var bad in new[] { "[]", "[0]", "[32]", "[1,1]", "[1.5]", "[\"1\"]", "{}" }) rules.Add(J($$"""{"type":"monthly","interval":1,"daysOfMonth":{{bad}}}"""));
        foreach (var key in new[] { "dayOfMonth", "weekdayOrdinal", "weekday", "monthOfYear", "daysOfWeek" }) { var r = J(Multi("[1,15]")); r[key] = 1; rules.Add(r); }
        foreach (var type in new[] { "daily", "weekly", "yearly", "custom" }) { var r = J(Multi("[1,15]")); r["type"] = type; rules.Add(r); }
        foreach (var rule in rules)
        {
            Assert.False(Recurrence.Valid(rule));
            var t = Task("2026-01-01", "{}"); t["recurrence_pattern"] = rule; Assert.Null(NextKey(t));
        }
    }

    [Fact]
    public void QuickMonthlyListParsesWholePhraseWithBoundsAndKeepsInvalidListsLiteral()
    {
        var q = Quick("Invoices every 2 months on the 1st, 15th and 31st starting 2026-02-10 until 2027-12-31 for 4 occurrences p2");
        Assert.Equal("Invoices", q.Title); Assert.True(IsStr(Upd(q, "due_date"), "2026-02-15"));
        Assert.Equal([1, 15, 31], ((JsonArray)Rule(Upd(q, "recurrence_pattern"))["daysOfMonth"]!).Select(Row.IntegerOf).ToArray()); Assert.True(IsNum(Upd(q, "priority"), 2));
        foreach (var phrase in new[] { "every month on 1 and banana until 2027-12-31", "every month on 1, 32 starting 2027-01-01", "every month on 1 and 1", "every month on 1, 15 and 0" })
        {
            var b = Quick("Review " + phrase);
            Assert.Equal("Review " + phrase, b.Title); Assert.Null(Upd(b, "recurrence_pattern")); Assert.Null(Upd(b, "due_date"));
        }
    }

    [Fact]
    public void MonthlySetFixedZonePreservesClockAndIdentityAcrossDstAndTravel()
    {
        var t = Task("2026-10-15", Multi("[15,31]")); t["due_time"] = "09:00"; t["time_zone"] = "Europe/Copenhagen";
        var a = Complete(t, "2026-10-15").Last();
        var b = Complete(t, "2026-10-15", zone: "America/New_York").Last();
        Assert.Equal(a.RecordId, b.RecordId); Assert.Equal("2026-10-31T08:00:00Z", Str(a.Fields, "scheduled_at")); Assert.Equal(Str(a.Fields, "scheduled_at"), Str(b.Fields, "scheduled_at"));
    }

    [Fact]
    public void PreviewStabilizesLegacyMonthEndAndMatchesSuccessorCount()
    {
        var t = Task("2027-01-31", """{"type":"monthly","interval":1}""");
        Assert.Equal(["2027-02-28", "2027-03-31", "2027-04-30"], Recurrence.Preview(t, Civil.Parse("2027-01-31")!.Value, 3).Select(Civil.Key).ToArray());
        Assert.Empty(Recurrence.Preview(t, Civil.Parse("2027-01-31")!.Value, -1));
        Assert.Null(NextKey(Task("9999-12-31", Multi("[1,31]"))));
    }

    [Fact]
    public void SuccessorIdIsTheSpecDerivation()
    {
        // SHA256("com.taskfold.recurrence.v1|aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa|2026-10-07") shaped per SYNC_PROTOCOL section 7.
        var id = TaskCompletion.SuccessorId("AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA", "2026-10-07");
        var hex = Digest.Sha256Hex("com.taskfold.recurrence.v1|aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa|2026-10-07");
        Assert.Equal(hex[..8] + "-" + hex[8..12] + "-5" + hex[13..16] + "-a" + hex[17..20] + "-" + hex[20..32], id);
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-5[0-9a-f]{3}-a[0-9a-f]{3}-[0-9a-f]{12}$", id);
    }
}
