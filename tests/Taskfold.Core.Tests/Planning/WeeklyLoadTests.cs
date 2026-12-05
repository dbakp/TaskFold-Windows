using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class WeeklyLoadTests
{
    // 2026-11-11 is a Wednesday.
    static readonly DateTimeOffset Now = RingFixtures.At("2026-11-11", "08:00");
    static JsonObject T(string id, int? minutes, string date, bool done = false) => RingFixtures.Task(id, minutes, null, date, null, done);
    static WeeklyLoad Load(params JsonObject[] tasks) => WeeklyReviewReadings.Load(tasks, new List<PlannerEvent>(), new WorkingHours(), Now, RingFixtures.C);

    [Fact]
    public void LoadCoversTheSevenDaysAfterToday()
    {
        var load = Load(T("a", 60, "2026-11-11"), T("b", 60, "2026-11-12"));
        Assert.Equal(7, load.Days.Count);
        Assert.Equal("2026-11-12", load.Days[0].Day);
        Assert.Equal("2026-11-18", load.Days[6].Day);
        Assert.Equal(1, load.TaskCount);
        Assert.Equal(60, load.PlannedMinutes);
    }

    [Fact]
    public void WeekendIsOffAndEmptyWorkdaysAreClear()
    {
        var load = Load(T("a", 60, "2026-11-12"));
        Assert.Equal(WeeklyDayLoad.LoadState.Comfortable, load.Days[0].State); // Thursday
        Assert.Equal(WeeklyDayLoad.LoadState.Clear, load.Days[1].State);       // Friday
        Assert.Equal(WeeklyDayLoad.LoadState.Off, load.Days[2].State);         // Saturday
    }

    [Fact]
    public void FullAndOverStates()
    {
        var full = Load(T("a", 400, "2026-11-12"));
        Assert.Equal(WeeklyDayLoad.LoadState.Full, full.Days[0].State);
        Assert.Equal("Thursday is your fullest day. The rest of the week has room.", full.Message());
        var over = Load(T("a", 600, "2026-11-12"));
        Assert.Equal(WeeklyDayLoad.LoadState.Over, over.Days[0].State);
        Assert.StartsWith("Thursday looks full: about ", over.Message());
    }

    [Fact]
    public void MessagesForEmptyAndComfortableWeeks()
    {
        Assert.Equal("Nothing is planned for the next 7 days yet.", Load().Message());
        Assert.Equal("The week looks comfortable: 1h planned, 40h free.", Load(T("a", 60, "2026-11-12")).Message());
    }

    [Fact]
    public void SeveralOverDaysNameTheWorst()
    {
        var load = Load(T("a", 600, "2026-11-12"), T("b", 700, "2026-11-13"));
        Assert.Equal("2 days look full, most of all Friday. Spread some work out if you can.", load.Message());
    }

    [Fact]
    public void WeekSummaryRangeFiguresAndSentence()
    {
        var tasks = new[] { T("a", 120, "2026-11-09", done: true), T("b", 60, "2026-11-10"), T("c", 240, "2026-11-12") };
        var week = WeeklyReviewReadings.Week(tasks, new List<PlannerEvent>(), new WorkingHours(), Now, RingFixtures.C, 2);
        Assert.Equal("9–15 Nov", week.RangeLabel);
        Assert.Equal("This week · 9–15 Nov", week.Caption);
        Assert.Equal(7, week.Days.Count);
        Assert.Equal(420, week.PlannedMinutes);
        Assert.Equal(120, week.DoneMinutes);
        Assert.Equal("2h", week.Figure);
        Assert.Equal("done of 7h planned", week.Rest);
        Assert.True(week.Days[2].IsToday);
        Assert.Equal("Thursday", week.FullestDay!.Name);
        Assert.Equal(60, week.Days[1].SlippedMinutes);
        Assert.Equal("Thursday was your fullest day. Tuesday slipped the most.", week.Sentence);
    }

    [Fact]
    public void EmptyWeekHasOneLine()
    {
        var week = WeeklyReviewReadings.Week(new List<JsonObject>(), new List<PlannerEvent>(), null, Now, RingFixtures.C);
        Assert.True(week.IsEmpty);
        Assert.Equal("Nothing planned this week yet.", week.EmptyLine);
        Assert.Null(week.Sentence);
    }

    [Fact]
    public void RangeAcrossMonths()
    {
        var week = WeeklyReviewReadings.Week(new List<JsonObject>(), new List<PlannerEvent>(), null, RingFixtures.At("2026-12-02", "08:00"), RingFixtures.C);
        Assert.Equal("30 Nov – 6 Dec", week.RangeLabel);
    }
}
