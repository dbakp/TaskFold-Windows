using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

/// <summary>Port of NowNextTests.swift (zone fixed to UTC instead of the device zone).</summary>
public class NowNextTests
{
    const string Id1 = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb", Id2 = "cccccccc-cccc-4ccc-8ccc-cccccccccccc", Id3 = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;
    static readonly DateTimeOffset Now = new(2026, 11, 13, 10, 0, 0, TimeSpan.Zero);
    static string Today => Civil.Key(Civil.Today(Now, Zone));

    static JsonObject Task(string id, string title, string? time = null, int? minutes = null, int priority = 4, string? due = null, bool done = false)
    {
        var f = new JsonObject { ["id"] = id, ["title"] = title, ["completed"] = done, ["priority"] = priority, ["due_date"] = due ?? Today };
        if (time is not null) f["due_time"] = time;
        if (minutes is not null) f["duration_minutes"] = minutes;
        return f;
    }

    static NowNextItem Next(string id, string title, string? time, bool inProgress) => NowNextItem.OfNext(new NowNextNext(id, title, time, inProgress));

    [Fact]
    public void RunningFocusWinsAndShowsRemainingTime()
    {
        var session = new NowNextFocusSession(Id1, 25, Now.AddMinutes(-7));
        var item = NowNext.Resolve(session, [Task(Id1, "Write report"), Task(Id2, "Other", time: "10:30")], Now, Zone);
        Assert.Equal(NowNextItem.ItemKind.Focus, item.Kind);
        var focus = item.Focus!;
        Assert.Equal("Write report", focus.Title); Assert.InRange(focus.Remaining, 18 * 60 - 1, 18 * 60 + 1); Assert.False(focus.Paused);
        Assert.Equal("▸ Write report · 18m", NowNext.CompactTitle(item));
        Assert.Equal(Id1, NowNext.TaskId(item));
    }

    [Fact]
    public void PausedFocusIsLabelledAndFinishedStoppedOrCompletedFocusFallsThrough()
    {
        var paused = new NowNextFocusSession(Id1, 25, Now).Paused(Now.AddSeconds(60));
        Assert.Equal("▸ Write · paused 24m", NowNext.CompactTitle(NowNext.Resolve(paused, [Task(Id1, "Write")], Now, Zone)));
        var finished = new NowNextFocusSession(Id1, 1, Now.AddSeconds(-3600));
        Assert.Equal(Next(Id1, "Write", null, false), NowNext.Resolve(finished, [Task(Id1, "Write")], Now, Zone));
        var stopped = new NowNextFocusSession(Id1, 25, Now).Stopped(Now);
        Assert.Null(NowNext.TaskId(NowNext.Resolve(stopped, [], Now, Zone)));
        var running = new NowNextFocusSession(Id1, 25, Now);
        Assert.Equal(NowNextItem.Clear, NowNext.Resolve(running, [Task(Id1, "Done", done: true)], Now, Zone));
    }

    [Fact]
    public void NextTimedBlockBeatsUntimedAndPicksSoonestUpcoming()
    {
        var tasks = new[] { Task(Id1, "Untimed", priority: 1), Task(Id2, "Later", time: "15:00"), Task(Id3, "Soon", time: "11:00") };
        Assert.Equal(Next(Id3, "Soon", "11:00", false), NowNext.Resolve(null, tasks, Now, Zone));
        Assert.Equal("11:00 Soon", NowNext.CompactTitle(Next(Id3, "Soon", "11:00", false)));
    }

    [Fact]
    public void BlockInProgressIsNowAndPassedBlockWithoutDurationIsNotCurrent()
    {
        var tasks = new[] { Task(Id1, "Meeting", time: "09:30", minutes: 60), Task(Id2, "Earlier", time: "08:00") };
        Assert.Equal(Next(Id1, "Meeting", "09:30", true), NowNext.Resolve(null, tasks, Now, Zone));
        Assert.Equal(Next(Id2, "Earlier", "08:00", false), NowNext.Resolve(null, [tasks[1]], Now, Zone));
    }

    [Fact]
    public void UntimedOrderedByPriorityThenTitleAndIgnoresOtherDaysCompletedAndHeadings()
    {
        var heading = Task("eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee", "Heading", priority: 1); heading["is_heading"] = true;
        var tasks = new[] { Task(Id1, "Zed", priority: 2), Task(Id2, "Alpha", priority: 2), Task(Id3, "Top", priority: 3, due: "2020-01-01"), Task("ffffffff-ffff-4fff-8fff-ffffffffffff", "Done", priority: 1, done: true), heading };
        Assert.Equal(Next(Id2, "Alpha", null, false), NowNext.Resolve(null, tasks, Now, Zone));
        Assert.Equal(NowNextItem.Clear, NowNext.Resolve(null, [], Now, Zone));
        Assert.Null(NowNext.CompactTitle(NowNextItem.Clear));
    }

    [Fact]
    public void FormattingHelpers()
    {
        Assert.Equal("0s", NowNext.RemainingText(0)); Assert.Equal("46s", NowNext.RemainingText(45.2)); Assert.Equal("2m", NowNext.RemainingText(61));
        Assert.Equal("1h 00m", NowNext.RemainingText(3600)); Assert.Equal("1h 05m", NowNext.RemainingText(3900));
        Assert.Equal("Short", NowNext.Truncated("Short", 24));
        Assert.Equal("A very lo…", NowNext.Truncated("A very long task title that goes on", 10));
        Assert.Equal("Nothing due today", NowNext.Summary(NowNextItem.Clear));
        Assert.Equal("Now: X at 09:00", NowNext.Summary(Next(Id1, "X", "09:00", true)));
    }
}
