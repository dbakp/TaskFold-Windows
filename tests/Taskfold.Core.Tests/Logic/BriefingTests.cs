using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

/// <summary>
/// Port of BriefingTests.swift for the pure parts: dismissal marker, drop rule, fit line (fed with the totals the ring
/// would give), morning cut-off, after-hours rule, title. Skipped (need DayPlan state/ring/clock-format code):
/// the card assembly tests (outcome morning/wrap-up, agenda line, ring agreement, action, vacation, one-card-at-a-time,
/// spoken group) - about 22 of the 41 Swift tests.
/// </summary>
public class BriefingTests
{
    const string Account = "owner";
    const string Thu = "2026-12-03";
    static readonly TimeZoneInfo Zone = Civil.Zone("Europe/Copenhagen")!;

    static DateTimeOffset At(string day, string hhmm, TimeZoneInfo? zone = null)
    {
        var p = hhmm.Split(':').Select(int.Parse).ToArray();
        return Civil.WallTime(Civil.Parse(day)!.Value, p[0], p[1], zone ?? Zone)!.Value;
    }

    static JsonObject Task(string id, int? minutes = null, int priority = 4, string? date = null, string created = "2026-11-01T09:00:00Z", Dictionary<string, JsonNode?>? extra = null)
    {
        var row = new JsonObject { ["id"] = id, ["user_id"] = Account, ["created_at"] = created, ["completed"] = false, ["title"] = "Task " + id, ["priority"] = priority, ["due_date"] = date ?? Thu };
        if (minutes is not null) row["duration_minutes"] = minutes;
        if (extra is not null) foreach (var (k, v) in extra) row[k] = v;
        return row;
    }

    static JsonObject Marker(string key, string user = "owner") => new() { ["id"] = key, ["user_id"] = user, ["ids"] = new JsonArray() };
    static BriefingDrop? Drop(IReadOnlyList<JsonObject> tasks, ISet<string>? excluding = null) => Briefing.DropCandidate(tasks, Thu, Zone, excluding);

    // MARK: Acceptance 1: when the morning card shows, and "Not today"

    [Fact]
    public void MorningCutoffShowsAtEightAndNotAfterTwelve()
    {
        var eight = new RescheduleWorkingHours(8 * 60, 16 * 60); // midpoint 12:00
        Assert.True(Briefing.IsBeforeMorningCutoff(At(Thu, "08:00"), eight, Zone));
        Assert.True(Briefing.IsBeforeMorningCutoff(At(Thu, "11:59"), eight, Zone));
        Assert.False(Briefing.IsBeforeMorningCutoff(At(Thu, "12:00"), eight, Zone));
        Assert.False(Briefing.IsBeforeMorningCutoff(At(Thu, "12:30"), eight, Zone));
        Assert.True(Briefing.IsBeforeMorningCutoff(At(Thu, "11:59"), null, Zone));
        Assert.False(Briefing.IsBeforeMorningCutoff(At(Thu, "12:30"), null, Zone));
        var nine = new RescheduleWorkingHours(); // 9 to 17, midpoint 13:00
        Assert.True(Briefing.IsBeforeMorningCutoff(At(Thu, "12:30"), nine, Zone));
        Assert.False(Briefing.IsBeforeMorningCutoff(At(Thu, "13:00"), nine, Zone));
    }

    [Fact]
    public void ALaterWorkingDayMidpointKeepsTheCardPastNoon()
    {
        var late = new RescheduleWorkingHours(10 * 60, 20 * 60); // midpoint 15:00
        Assert.True(Briefing.IsBeforeMorningCutoff(At(Thu, "12:30"), late, Zone));
        Assert.True(Briefing.IsBeforeMorningCutoff(At(Thu, "14:59"), late, Zone));
        Assert.False(Briefing.IsBeforeMorningCutoff(At(Thu, "15:00"), late, Zone));
        var early = new RescheduleWorkingHours(6 * 60, 14 * 60); // midpoint 10:00, noon is later
        Assert.True(Briefing.IsBeforeMorningCutoff(At(Thu, "11:59"), early, Zone));
        Assert.False(Briefing.IsBeforeMorningCutoff(At(Thu, "12:00"), early, Zone));
    }

    [Fact]
    public void NotTodayStaysDismissedUntilTomorrow()
    {
        var rows = new[] { Marker(Briefing.DismissKey("2026-12-02")) };
        Assert.False(Briefing.Dismissed(rows, Account, Thu));
        Assert.True(Briefing.Dismissed([.. rows, Marker(Briefing.DismissKey(Thu))], Account, Thu));
        Assert.False(Briefing.Dismissed([Marker(Briefing.DismissKey(Thu), "other")], Account, Thu));
        Assert.False(Briefing.Dismissed([Marker(Briefing.DismissKey(Thu))], "", Thu));
        Assert.False(Briefing.Dismissed([Marker(Briefing.DismissKey(Thu))], Account, "2026-12-04"));
    }

    [Fact]
    public void MarkDismissedWritesOneRowAndRemovesExpiredOnes()
    {
        var key = Briefing.DismissKey(Thu);
        var first = Briefing.MarkDismissed([], Account, Thu);
        Assert.Single(first);
        Assert.Equal("view_orders", first[0].Table); Assert.Equal(key, first[0].RecordId); Assert.Equal("POST", first[0].Method);
        Assert.Equal(Account, first[0].Fields.Str("user_id")); Assert.Empty(first[0].Fields.Arr("ids")!);
        Assert.Empty(Briefing.MarkDismissed([Marker(key)], Account, Thu));
        var old = Briefing.DismissKey("2026-12-01"); var future = Briefing.DismissKey("2026-12-09");
        var cleaned = Briefing.MarkDismissed([Marker(old), Marker(future), Marker(old, "other"), Marker("planning:day:2026-12-01")], Account, Thu);
        Assert.Equal(["DELETE", "POST"], cleaned.Select(m => m.Method));
        Assert.Equal(old, cleaned[0].RecordId);
        Assert.Throws<BreakdownFailureException>(() => Briefing.MarkDismissed([], "", Thu));
        Assert.Throws<BreakdownFailureException>(() => Briefing.MarkDismissed([Marker(key, "other")], Account, Thu));
    }

    [Fact]
    public void TheMarkerKeyIsOneSharedKey()
    {
        Assert.Equal("planning:brief:2026-12-03", Briefing.DismissKey(Thu));
        Assert.StartsWith("planning:", Briefing.DismissKey(Thu));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Briefing.DismissKey(Thu)) <= Briefing.MaxKeyBytes);
    }

    // MARK: Acceptance 2: the drop rule

    [Fact]
    public void DropRulePicksTheOldestQualifyingTask()
    {
        var tasks = new[]
        {
            Task("new", date: "2026-11-20"), Task("old", date: "2026-11-24"), Task("oldest", date: "2026-11-10"), Task("fresh", date: "2026-11-30"),
            Task("p2", priority: 2, date: "2026-10-01"), Task("deadline", date: "2026-10-02", extra: new() { ["deadline_date"] = "2026-12-20" }),
            Task("repeats", date: "2026-10-03", extra: new() { ["is_recurring"] = true }), Task("today"),
        };
        var drop = Drop(tasks);
        Assert.Equal("oldest", drop?.TaskId); Assert.Equal(23, drop?.DaysOverdue); Assert.Equal("Overdue for 23 days", drop?.Detail);
    }

    [Fact]
    public void DropRuleNeverPicksAPriorityOrADeadlineTask()
    {
        foreach (var priority in new[] { 1, 2, 3 }) Assert.Null(Drop([Task("p", priority: priority, date: "2026-11-01")]));
        Assert.Null(Drop([Task("d", date: "2026-11-01", extra: new() { ["deadline_date"] = "2026-12-30" })]));
        Assert.Null(Drop([Task("d", date: "2026-11-01", extra: new() { ["deadline_date"] = "2026-11-02" })]));
        Assert.Equal("plain", Drop([Task("p", priority: 1, date: "2026-10-01"), Task("plain", date: "2026-11-02")])?.TaskId);
    }

    [Fact]
    public void DropRuleNeedsSevenDaysAndOrdinaryOpenWork()
    {
        Assert.Null(Drop([Task("six", date: "2026-11-27")]));
        Assert.Equal(7, Drop([Task("seven", date: "2026-11-26")])?.DaysOverdue);
        var done = Task("done", date: "2026-10-01"); done["completed"] = true;
        var heading = Task("heading", date: "2026-10-01"); heading["is_heading"] = true;
        Assert.Null(Drop([done, heading, Task("undated", date: "")]));
        Assert.Null(Drop([Task("shared", date: "2026-10-01")], new HashSet<string> { "shared" }));
    }

    [Fact]
    public void DropRuleTiesGoToTheEarlierCreatedThenTheSmallerId()
    {
        var tasks = new[]
        {
            Task("b", date: "2026-11-01", created: "2026-10-05T09:00:00Z"), Task("a", date: "2026-11-01", created: "2026-10-06T09:00:00Z"),
            Task("c", date: "2026-11-01", created: "2026-10-05T09:00:00Z"),
        };
        Assert.Equal("b", Drop(tasks)?.TaskId);
        Assert.Equal("b", Drop(Enumerable.Reverse(tasks).ToList())?.TaskId);
    }

    // MARK: Acceptance 3: the fit line (totals as the ring would give them: 9-17 minus 150 minutes of meetings = 330 free)

    static BriefingLine Fit(int tasks, int estimated, int unestimated = 0, int free = 330) => Briefing.PlanLine(new BriefingTotals(tasks, estimated, unestimated, free));

    [Fact]
    public void FitLineSaysHowMuchRoomIsLeft()
    {
        var card = Fit(3, 285);
        Assert.Equal("3 planned, 4h 45m · fits with 45m to spare", card.Text);
        Assert.Equal(BriefingTone.Normal, card.Tone);
        Assert.Equal("3 planned, 4 hours 45 minutes, fits with 45 minutes to spare", card.Spoken);
        Assert.Equal(["3 planned"], card.Segments.Where(s => s.Strong).Select(s => s.Text));
    }

    [Fact]
    public void FitLineTurnsAmberWhenPlannedTimeExceedsFreeTime()
    {
        var plan = Fit(3, 405);
        Assert.Equal(BriefingTone.Warning, plan.Tone);
        Assert.Equal("3 planned, 6h 45m · about 1h 15m more than your free time", plan.Text);
        Assert.Equal("3 planned, 6 hours 45 minutes, about 1 hour 15 minutes more than your free time", plan.Spoken);
        Assert.Equal(["about 1h 15m more than your free time"], plan.Segments.Where(s => s.Alert).Select(s => s.Text));
        Assert.True(Fit(1, 60).Segments.All(s => !s.Alert));
    }

    [Fact]
    public void FitLineAtExactlyFullIsNotAmber()
    {
        var plan = Fit(1, 330);
        Assert.Equal(BriefingTone.Normal, plan.Tone); Assert.Equal("1 planned, 5h 30m · fits exactly", plan.Text);
    }

    [Fact]
    public void FitLineWithoutEstimatesOrWithSomeMissing()
    {
        Assert.Equal("3 planned · no estimates yet", Fit(3, 0, 3).Text);
        Assert.Equal("2 planned, 1h · fits with 4h 30m to spare · 1 without an estimate", Fit(2, 60, 1).Text);
        Assert.Equal("3 planned, 1h · fits with 4h 30m to spare · 2 without an estimate", Fit(3, 60, 2).Text);
        Assert.Equal("Nothing planned yet", Fit(0, 0).Text);
    }

    [Fact]
    public void FitLineWithoutWorkingHoursOnlyStatesThePlannedTime()
        => Assert.Equal("1 planned, 1h", Fit(1, 60, free: 0).Text);

    // MARK: The title, hours and time zones

    [Fact]
    public void TitleNamesTheWeekday()
    {
        Assert.Equal("Thursday at a glance", Briefing.Title(At(Thu, "08:00"), Zone));
        Assert.Equal("Friday at a glance", Briefing.Title(At("2026-12-04", "08:00"), Zone));
    }

    [Fact]
    public void TheCutoffFollowsTheCalendarsTimeZone()
    {
        var tokyo = Civil.Zone("Asia/Tokyo")!;
        var now = At("2026-12-03", "11:30", tokyo);
        Assert.True(Briefing.IsBeforeMorningCutoff(now, null, tokyo));
        Assert.False(Briefing.IsBeforeMorningCutoff(now.AddSeconds(45 * 60), null, tokyo));
    }

    [Fact]
    public void ADayOffUsesNoonAndTheEighteenHundredFallback()
    {
        const string saturday = "2026-12-05"; // outside the default working days
        var hours = new RescheduleWorkingHours();
        Assert.True(Briefing.IsBeforeMorningCutoff(At(saturday, "11:00"), hours, Zone));
        Assert.False(Briefing.IsBeforeMorningCutoff(At(saturday, "12:00"), hours, Zone));
        Assert.False(Briefing.IsAfterWorkingHours(At(saturday, "17:59"), hours, Zone));
        Assert.True(Briefing.IsAfterWorkingHours(At(saturday, "18:00"), hours, Zone));
        // A working day ends with its hours.
        Assert.False(Briefing.IsAfterWorkingHours(At(Thu, "16:59"), hours, Zone));
        Assert.True(Briefing.IsAfterWorkingHours(At(Thu, "17:00"), hours, Zone));
    }
}
