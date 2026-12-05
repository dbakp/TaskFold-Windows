using System.Text.Json.Nodes;
using Taskfold.Core;
using Xunit;

namespace Taskfold.Core.Tests.Logic;

public class RecurrenceEditorTests
{
    static readonly DateOnly Wednesday = new(2026, 12, 9);

    static JsonObject Rule(JsonObject fields) => (JsonObject)fields["recurrence_pattern"]!;

    [Fact]
    public void EnableStartsDailyAndDatesATaskWithoutOne()
    {
        var fields = RecurrenceEditor.Enable(new JsonObject { ["title"] = "x" }, Wednesday);
        Assert.True(fields["is_recurring"]!.GetValue<bool>());
        Assert.Equal("daily", Rule(fields).StrOr("type"));
        Assert.Equal("2026-12-09", fields.Str("due_date"));
        Assert.True(Recurrence.Valid(Rule(fields)));
    }

    [Fact]
    public void EnableKeepsAnExistingRuleAndDate()
    {
        var task = new JsonObject { ["due_date"] = "2026-12-01", ["recurrence_pattern"] = new JsonObject { ["type"] = "weekly", ["interval"] = 2 } };
        var fields = RecurrenceEditor.Enable(task, Wednesday);
        Assert.Equal("weekly", Rule(fields).StrOr("type"));
        Assert.False(fields.ContainsKey("due_date"));
    }

    [Fact]
    public void DisableOnlyClearsTheFlag()
    {
        var fields = RecurrenceEditor.Disable(new JsonObject());
        Assert.False(fields["is_recurring"]!.GetValue<bool>());
        Assert.False(fields.ContainsKey("recurrence_pattern"));
    }

    [Fact]
    public void SetTypeDropsOldDayFieldsAndAnchorsMonthlyAndYearly()
    {
        var weekly = new JsonObject { ["type"] = "weekly", ["interval"] = 1, ["daysOfWeek"] = new JsonArray(1, 3) };
        var monthly = Rule(RecurrenceEditor.SetType(weekly, "monthly", Wednesday));
        Assert.Equal(9, monthly["dayOfMonth"]!.GetValue<int>());
        Assert.Null(monthly["daysOfWeek"]);
        var yearly = Rule(RecurrenceEditor.SetType(monthly, "yearly", Wednesday));
        Assert.Equal(12, yearly["monthOfYear"]!.GetValue<int>());
        Assert.True(Recurrence.Valid(yearly));
    }

    [Fact]
    public void FromCompletionMonthlyDoesNotPinTheDay()
    {
        var rule = new JsonObject { ["type"] = "daily", ["fromCompletion"] = true };
        var monthly = Rule(RecurrenceEditor.SetType(rule, "monthly", Wednesday));
        Assert.Null(monthly["dayOfMonth"]);
        Assert.True(RecurrenceEditor.FollowsCompletionDay(monthly));
        var pinned = Rule(RecurrenceEditor.SetFollowsCompletionDay(monthly, false, Wednesday));
        Assert.Equal(9, pinned["dayOfMonth"]!.GetValue<int>());
        Assert.False(RecurrenceEditor.FollowsCompletionDay(pinned));
    }

    [Fact]
    public void WeekdaysAreSortedAndRemovable()
    {
        var rule = new JsonObject { ["type"] = "weekly", ["interval"] = 1 };
        rule = Rule(RecurrenceEditor.ToggleWeekday(rule, 5, true));
        rule = Rule(RecurrenceEditor.ToggleWeekday(rule, 1, true));
        Assert.Equal([1, 5], RecurrenceEditor.Weekdays(rule).Order());
        Assert.Equal("Every week · Mon, Fri", Recurrence.Summary(rule));
        rule = Rule(RecurrenceEditor.ToggleWeekday(RecurrenceEditor.ToggleWeekday(rule, 1, false)["recurrence_pattern"]!.AsObject(), 5, false));
        Assert.Null(rule["daysOfWeek"]);
    }

    [Fact]
    public void IntervalIsClamped()
    {
        var rule = new JsonObject { ["type"] = "daily", ["interval"] = 1 };
        Assert.Equal(1, Rule(RecurrenceEditor.SetInterval(rule, 0))["interval"]!.GetValue<int>());
        Assert.Equal(365, Rule(RecurrenceEditor.SetInterval(rule, 9999))["interval"]!.GetValue<int>());
        Assert.Equal("days", RecurrenceEditor.Unit(Rule(RecurrenceEditor.SetInterval(rule, 3))));
    }

    [Fact]
    public void MonthlyModesProduceValidRules()
    {
        var monthly = new JsonObject { ["type"] = "monthly", ["interval"] = 1, ["dayOfMonth"] = 15 };
        var dates = Rule(RecurrenceEditor.SetMonthlyMode(monthly, "dates", Wednesday));
        Assert.Equal("dates", RecurrenceEditor.MonthlyMode(dates));
        Assert.Equal(15, dates["daysOfMonth"]![0]!.GetValue<int>());
        Assert.True(Recurrence.Valid(dates));
        var more = Rule(RecurrenceEditor.SetMonthDates(dates, [20, 1, 20]));
        Assert.Equal("Every month · Days 1, 20", Recurrence.Summary(more));
        Assert.Equal(more.ToJsonString(), Rule(RecurrenceEditor.SetMonthDates(more, [])).ToJsonString());
        var weekday = Rule(RecurrenceEditor.SetMonthlyMode(more, "weekday", Wednesday));
        Assert.Equal("weekday", RecurrenceEditor.MonthlyMode(weekday));
        Assert.Equal("Every month · First Wednesday", Recurrence.Summary(weekday));
        var last = Rule(RecurrenceEditor.SetWeekday(RecurrenceEditor.SetOrdinal(weekday, -1)["recurrence_pattern"]!.AsObject(), 5));
        Assert.Equal("Every month · Last Friday", Recurrence.Summary(last));
        var back = Rule(RecurrenceEditor.SetMonthlyMode(more, "day", Wednesday));
        Assert.Equal(1, back["dayOfMonth"]!.GetValue<int>());
        Assert.Null(back["daysOfMonth"]);
    }

    [Fact]
    public void EndAndCountAreSetAndCleared()
    {
        var rule = new JsonObject { ["type"] = "daily", ["interval"] = 1 };
        var ended = Rule(RecurrenceEditor.SetEnd(rule, new DateOnly(2027, 1, 1)));
        Assert.Equal("Every day · Until 2027-01-01", Recurrence.Summary(ended));
        Assert.True(RecurrenceEditor.SetEnd(ended, null)["recurrence_end_date"] is null);
        Assert.Null(Rule(RecurrenceEditor.SetEnd(ended, null))["endDate"]);
        Assert.Equal("Every day · 3 left", Recurrence.Summary(Rule(RecurrenceEditor.SetCount(rule, 3))));
        Assert.Null(Rule(RecurrenceEditor.SetCount(rule, null))["count"]);
    }

    [Fact]
    public void ReadingListsUpcomingDates()
    {
        var task = new JsonObject { ["due_date"] = "2026-12-09", ["is_recurring"] = true, ["recurrence_pattern"] = new JsonObject { ["type"] = "daily", ["interval"] = 2 } };
        var (summary, valid, upcoming) = RecurrenceEditor.Reading(task, Wednesday, 3);
        Assert.True(valid);
        Assert.Equal("Every 2 days", summary);
        Assert.Equal(3, upcoming.Count);
    }
}
