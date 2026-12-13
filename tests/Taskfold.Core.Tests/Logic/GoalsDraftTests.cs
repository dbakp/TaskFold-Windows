using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class GoalsDraftTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-06T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    static MomentumGoals Goals() => new MomentumGoals("Europe/Copenhagen") { DailyTarget = 3, WeeklyTarget = 15 }.Validated();

    [Fact]
    public void ADraftRoundTripsStoredGoalsAndKeepsDefaultsForSwitchedOffGoals()
    {
        var off = new MomentumGoals("UTC").Validated();
        var draft = GoalsDraft.From(off, Now);
        Assert.False(draft.Daily); Assert.Equal(5, draft.DailyTarget); Assert.False(draft.Weekly); Assert.Equal(20, draft.WeeklyTarget);
        var goals = Goals();
        var again = GoalsDraft.From(goals, Now).Apply(goals, Now);
        Assert.True(JsonNode.DeepEquals(goals.Document(), again.Document()));
    }

    [Fact]
    public void NumbersAreValidatedWithTheMacsMessages()
    {
        var goals = Goals();
        var draft = GoalsDraft.From(goals, Now);
        Assert.Equal("Use a daily goal between 1 and 10,000, or turn it off.", Assert.Throws<MomentumFailureException>(() => (draft with { DailyTarget = 0 }).Apply(goals, Now)).Message);
        Assert.Equal("Use a weekly goal between 1 and 10,000, or turn it off.", Assert.Throws<MomentumFailureException>(() => (draft with { WeeklyTarget = 10001 }).Apply(goals, Now)).Message);
        // A switched-off goal's number is ignored and the goal becomes 0.
        var off = (draft with { Daily = false, DailyTarget = 0 }).Apply(goals, Now);
        Assert.Equal(0, off.DailyTarget); Assert.Equal(15, off.WeeklyTarget);
        Assert.Equal(10000, (draft with { DailyTarget = 10000 }).Apply(goals, Now).DailyTarget);
    }

    [Fact]
    public void ActiveDaysWeekStartAndZoneAreChecked()
    {
        var goals = Goals();
        var draft = GoalsDraft.From(goals, Now);
        Assert.Throws<MomentumFailureException>(() => (draft with { ActiveDays = new HashSet<int>() }).Apply(goals, Now));
        Assert.Empty((draft with { Daily = false, ActiveDays = new HashSet<int>() }).Apply(goals, Now).ActiveWeekdays);
        Assert.Throws<MomentumFailureException>(() => (draft with { TimeZone = "Mars/Olympus" }).Apply(goals, Now));
        Assert.Throws<MomentumFailureException>(() => (draft with { WeekStart = 8 }).Apply(goals, Now));
        var moved = (draft with { WeekStart = 1, TimeZone = "UTC", ActiveDays = new HashSet<int> { 1, 7 } }).Apply(goals, Now);
        Assert.Equal(1, moved.WeekStart); Assert.Equal("UTC", moved.TimeZone); Assert.Equal([1, 7], moved.ActiveWeekdays.OrderBy(x => x));
    }

    [Fact]
    public void VacationStartsTodayEndsAndKeepsPastDaysExcluded()
    {
        var goals = Goals();
        var on = (GoalsDraft.From(goals, Now) with { Vacation = true, VacationUntil = "2026-10-12" }).Apply(goals, Now);
        Assert.True(on.VacationStatusAt(Now) is VacationStatus.On);
        Assert.Equal("2026-10-06", on.VacationFrom); Assert.Equal("2026-10-12", on.VacationUntil);
        // Changing the end date of a running vacation keeps its start.
        var later = (GoalsDraft.From(on, Now) with { VacationUntil = null }).Apply(on, Now);
        Assert.Equal("2026-10-06", later.VacationFrom); Assert.Null(later.VacationUntil);
        // Turning it off on a later day keeps the days already taken.
        var tomorrow = Now.AddDays(1);
        var off = (GoalsDraft.From(later, tomorrow) with { Vacation = false }).Apply(later, tomorrow);
        Assert.True(off.VacationStatusAt(tomorrow) is VacationStatus.Off);
        Assert.True(off.IsOnVacation("2026-10-06"));
        Assert.False(off.IsOnVacation("2026-10-07"));
        // Starting and stopping on the same day leaves no vacation day behind.
        var same = (GoalsDraft.From(on, Now) with { Vacation = false }).Apply(on, Now);
        Assert.False(same.IsOnVacation("2026-10-06"));
    }

    [Fact]
    public void UnknownStoredFieldsSurviveAnEdit()
    {
        var doc = Goals().Document(); doc["future_setting"] = "keep me";
        var goals = new MomentumGoals(doc, "UTC");
        var edited = (GoalsDraft.From(goals, Now) with { DailyTarget = 9 }).Apply(goals, Now);
        Assert.Equal("keep me", edited.Document()["future_setting"]!.GetValue<string>());
        Assert.Equal(9, edited.DailyTarget);
    }

    [Fact]
    public void ZoneChoicesAreUsableIanaNamesWithTheCurrentOneIncluded()
    {
        var choices = GoalsDraft.ZoneChoices("Europe/Copenhagen");
        Assert.Contains("UTC", choices); Assert.Contains("Europe/Copenhagen", choices);
        Assert.All(choices, id => Assert.NotNull(Civil.Zone(id)));
        Assert.Equal(choices.OrderBy(x => x, StringComparer.Ordinal), choices);
    }
}
