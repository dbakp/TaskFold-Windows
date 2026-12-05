using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Daily;

public class DailyReadingsTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero); // a Wednesday
    static MomentumGoals Goals(int daily = 2, int weekly = 0) => new("UTC") { DailyTarget = daily, WeeklyTarget = weekly };

    static JsonObject Done(string id, DateTimeOffset at, string? project = null) => new()
    {
        ["id"] = id, ["title"] = id, ["completed"] = true, ["completed_at"] = Wire.Instant(at), ["project_id"] = project, ["kind"] = "task",
    };

    [Fact]
    public void CountsCompletionsPerDayInTheGoalsZone()
    {
        var tasks = new[] { Done("a", Now), Done("b", Now.AddHours(-1)), Done("c", Now.AddDays(-1)), new JsonObject { ["id"] = "open", ["completed"] = false } };
        var reading = InsightsReading.Build(tasks, Goals(), Now, 7);
        Assert.Equal(2, reading.Today);
        Assert.Equal(3, reading.Total);
        Assert.Equal(7, reading.Days.Count);
        Assert.True(reading.Days[^1].IsToday);
        Assert.Equal(1, reading.Days[^2].Count);
    }

    [Fact]
    public void WeekStartsOnTheGoalsWeekStart()
    {
        // Monday-start week (2): Mon 30 Nov .. Wed 2 Dec. A completion on Sunday 29 Nov is last week.
        var tasks = new[] { Done("a", Now), Done("b", Now.AddDays(-2)), Done("c", Now.AddDays(-3)) };
        var goals = Goals(); goals.WeekStart = 2;
        Assert.Equal(2, InsightsReading.Build(tasks, goals, Now, 14).Week);
    }

    [Fact]
    public void MomentumSeesAStreakOfMetDays()
    {
        var tasks = new List<JsonObject>();
        for (var d = 0; d < 3; d++) { tasks.Add(Done("x" + d, Now.AddDays(-d))); tasks.Add(Done("y" + d, Now.AddDays(-d))); }
        var summary = Momentum.Summary(InsightsReading.Build(tasks, Goals(), Now).Momentum, Goals(), Now);
        Assert.Equal(3, summary.DailyStreak.Length);
        Assert.Equal(6, summary.TotalCompletions);
    }

    [Fact]
    public void DaysBeforeTheFirstCompletionAreUntracked()
    {
        var reading = InsightsReading.Build([Done("a", Now)], Goals(), Now, 7);
        Assert.Equal(MomentumCoverage.Untracked, reading.Momentum.Days[0].Coverage);
        Assert.Equal(MomentumCoverage.Recorded, reading.Momentum.Days[^1].Coverage);
    }

    [Fact]
    public void ProjectPulseCountsOpenLateAndNear()
    {
        var project = new JsonObject { ["id"] = "p1", ["name"] = "Website" };
        var tasks = new[]
        {
            new JsonObject { ["id"] = "1", ["title"] = "late", ["project_id"] = "p1", ["due_date"] = "2026-11-30", ["completed"] = false },
            new JsonObject { ["id"] = "2", ["title"] = "near", ["project_id"] = "p1", ["deadline_date"] = "2026-12-05", ["completed"] = false },
            new JsonObject { ["id"] = "3", ["title"] = "other", ["project_id"] = "p2", ["due_date"] = "2026-11-01", ["completed"] = false },
            Done("4", Now, "p1"),
        };
        var pulse = ProjectPulse.Read(project, tasks, Now, TimeZoneInfo.Utc);
        Assert.Equal(3, pulse.Total);
        Assert.Equal(1, pulse.Completed);
        Assert.Equal(2, pulse.Open);
        Assert.Equal(1, pulse.Overdue);
        Assert.Equal(1, pulse.DueSoon);
        Assert.Equal(2, pulse.Attention.Count);
        Assert.Equal("late", pulse.Attention[0].Title);
        Assert.Equal(1, pulse.Completed7);
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(61, "01:01")]
    [InlineData(1449.2, "24:10")]
    [InlineData(3729, "1:02:09")]
    public void ClockText(double seconds, string expected) => Assert.Equal(expected, DailyText.Clock(seconds));

    [Fact]
    public void SummaryLine()
    {
        var ring = new TodayRing { TaskCount = 5, DoneCount = 3, PlannedMinutes = 270 };
        Assert.Equal("3 of 5 done · 4h 30m planned", DailyText.Summary(ring));
        Assert.Equal("", DailyText.Summary(new TodayRing()));
    }
}
