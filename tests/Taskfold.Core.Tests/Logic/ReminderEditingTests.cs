using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

/// <summary>The reminder sheet's draft (Swift ReminderSpecEditor) and the reminder list rows (TaskReminderEditor).</summary>
public class ReminderEditingTests
{
    static readonly TimeZoneInfo Device = RT.Copenhagen;
    static DateTimeOffset Now => RT.Now;

    static JsonObject TaskWith(params ReminderSpec[] specs) => RT.Task("task", specs);

    [Fact]
    public void NewReminderStartsTenMinutesBeforeThePlanAndBuildsARelativeRow()
    {
        var draft = ReminderDraft.New(Device, Now);
        Assert.Equal("relative", draft.Kind); Assert.True(draft.Before); Assert.Equal(10, draft.Minutes);
        var (spec, error) = draft.Build(Now, Device);
        Assert.Null(error); Assert.Equal(-10, spec!.Offset); Assert.Equal("relative", spec.Kind); Assert.True(spec.Enabled);
        draft.Before = false; draft.Minutes = 90;
        Assert.Equal(90, draft.Build(Now, Device).Spec!.Offset);
    }

    [Fact]
    public void FixedTimeNeedsTheFutureUnlessDeliveryIsOff()
    {
        var draft = ReminderDraft.New(Device, Now); draft.Kind = "absolute"; draft.Date = Now.AddHours(-1);
        Assert.False(draft.CanSave(Now));
        Assert.Equal("Choose a future time, or turn this reminder off.", draft.Build(Now, Device).Error);
        draft.Enabled = false; Assert.True(draft.CanSave(Now));
        Assert.False(draft.Build(Now, Device).Spec!.Enabled);
        draft.Enabled = true; draft.Date = Now.AddDays(1);
        var spec = draft.Build(Now, Device).Spec!;
        Assert.Equal("absolute", spec.Kind); Assert.Equal(draft.Date, spec.AbsoluteAt); Assert.Equal("Europe/Copenhagen", spec.Raw.StrOr("time_zone"));
    }

    [Fact]
    public void IndependentCalendarScheduleVersionTwoRoundTrips()
    {
        var draft = ReminderDraft.New(Device, Now);
        draft.Kind = "recurring"; draft.RepeatText = "every 2 weeks on monday and friday"; draft.RepeatTime = "08:30"; draft.Date = Now;
        Assert.NotNull(draft.RecurringSchedule); Assert.True(draft.CanSave(Now));
        var spec = draft.Build(Now, Device).Spec!;
        Assert.Equal("recurring", spec.Kind); Assert.Equal(2, spec.Raw["version"]!.GetValue<long>());
        Assert.Equal("08:30", spec.Schedule!.Time); Assert.Equal("Europe/Copenhagen", spec.Schedule.TimeZoneId);
        Assert.Equal(["local"], spec.Raw["channels"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.False(spec.Raw.ContainsKey("offset_minutes"));

        // Editing it again reads the same controls back.
        var again = ReminderDraft.Editing(spec, Device, Now);
        Assert.Equal("recurring", again.Kind); Assert.Equal("08:30", again.RepeatTime); Assert.Equal("Europe/Copenhagen", again.SourceZone);
        Assert.Equal(spec.Schedule.Expression, again.RepeatText);
        Assert.Equal(spec.Schedule.StartDay, again.StartDay);
    }

    [Fact]
    public void AnUnreadableRepeatRuleIsRefused()
    {
        var draft = ReminderDraft.New(Device, Now); draft.Kind = "recurring"; draft.RepeatText = "whenever I feel like it";
        Assert.Null(draft.RecurringSchedule); Assert.False(draft.CanSave(Now));
        Assert.Equal("Choose a valid calendar rule with a future occurrence.", draft.Build(Now, Device).Error);
        draft.RepeatText = "every! saturday"; // completion based rules belong to the task's repeat
        Assert.Null(draft.RecurringSchedule);
    }

    [Fact]
    public void ElapsedIntervalScheduleVersionThreeRoundTripsAndChecksItsLimits()
    {
        var draft = ReminderDraft.New(Device, Now);
        draft.Kind = "interval"; draft.Date = Now.AddHours(1); draft.IntervalText = "45";
        draft.LimitedCount = true; draft.CountText = "4"; draft.LimitedEnd = true; draft.End = Now.AddDays(2);
        var spec = draft.Build(Now, Device).Spec!;
        Assert.Equal("interval", spec.Kind); Assert.Equal(3, spec.Raw["version"]!.GetValue<long>());
        Assert.Equal(45, spec.IntervalSchedule!.IntervalMinutes); Assert.Equal(4, spec.IntervalSchedule.Count);
        Assert.Equal(draft.End, spec.IntervalSchedule.Until);
        Assert.Equal("Every 45 minutes · 4 alerts total", spec.Label);

        var again = ReminderDraft.Editing(spec, Device, Now);
        Assert.Equal("45", again.IntervalText); Assert.True(again.LimitedCount); Assert.Equal("4", again.CountText); Assert.True(again.LimitedEnd);

        foreach (var bad in new[] { "4", "10081", "abc", "", "1.5" }) { draft.IntervalText = bad; Assert.Null(draft.IntervalSchedule); Assert.False(draft.CanSave(Now)); }
        draft.IntervalText = "45"; draft.CountText = "1000"; Assert.Null(draft.IntervalSchedule);
        draft.CountText = "4"; draft.End = draft.Date.AddMinutes(-1); Assert.Null(draft.IntervalSchedule); // an end before the first alert
        Assert.Equal("Choose a valid interval with a future alert, or turn delivery off.", draft.Build(Now, Device).Error);
    }

    [Fact]
    public void AnEndedScheduleCanStillBeSavedWithDeliveryOff()
    {
        var draft = ReminderDraft.New(Device, Now);
        draft.Kind = "interval"; draft.Date = Now.AddDays(-10); draft.IntervalText = "60"; draft.LimitedCount = true; draft.CountText = "2";
        Assert.False(draft.CanSave(Now));
        draft.Enabled = false; Assert.True(draft.CanSave(Now));
        Assert.False(draft.Build(Now, Device).Spec!.Enabled);
    }

    [Fact]
    public void ChangingTheKindStartsAFreshRowButKeepsTheIdAndSameKindKeepsExtensions()
    {
        var original = ReminderSpec.Relative(-5);
        original.Raw["future_field"] = "kept";
        var sameKind = ReminderDraft.Editing(original, Device, Now); sameKind.Minutes = 15;
        var kept = sameKind.Build(Now, Device).Spec!;
        Assert.Equal(-15, kept.Offset); Assert.Equal("kept", kept.Raw.StrOr("future_field")); Assert.Equal(original.Id, kept.Id);

        var other = ReminderDraft.Editing(original, Device, Now);
        other.Kind = "interval"; other.Date = Now.AddHours(1);
        var changed = other.Build(Now, Device).Spec!;
        Assert.Equal(original.Id, changed.Id); Assert.False(changed.Raw.ContainsKey("offset_minutes")); Assert.False(changed.Raw.ContainsKey("anchor"));
        Assert.False(changed.Raw.ContainsKey("future_field"));
    }

    [Fact]
    public void TimeSensitivePresentationWrapsAndUnwrapsTheRow()
    {
        var draft = ReminderDraft.New(Device, Now); draft.Kind = "interval"; draft.Date = Now.AddHours(1); draft.TimeSensitive = true;
        var spec = draft.Build(Now, Device).Spec!;
        Assert.True(spec.TimeSensitive); Assert.Equal(4, spec.Raw["version"]!.GetValue<long>()); Assert.Equal("interval", spec.Kind);
        var again = ReminderDraft.Editing(spec, Device, Now);
        Assert.True(again.TimeSensitive); again.TimeSensitive = false;
        var plain = again.Build(Now, Device).Spec!;
        Assert.False(plain.TimeSensitive); Assert.Equal(3, plain.Raw["version"]!.GetValue<long>());
    }

    [Fact]
    public void ZoneChangeKeepsTheCivilDayAndRefusesAnUnknownZone()
    {
        var draft = ReminderDraft.New(Device, Now); draft.Kind = "recurring"; draft.Date = RT.At("2026-10-30T12:00:00Z");
        var day = draft.StartDay;
        draft.ChooseZone("America/New_York");
        Assert.Equal("America/New_York", draft.SourceZone); Assert.Equal(day, draft.StartDay);
        Assert.Throws<ReminderZoneException>(() => draft.ChooseZone("Not/AZone"));
    }

    [Fact]
    public void ApplyAppendsReplacesAndRefusesDuplicates()
    {
        var task = TaskWith();
        var first = ReminderDraft.New(Device, Now); first.Kind = "interval"; first.Date = Now.AddHours(2);
        var spec = first.Build(Now, Device).Spec!;
        Assert.Null(ReminderDraft.Apply(spec, task, null));
        var rows = ReminderSpec.Rows(task);
        Assert.Equal(2, rows.Count); // the legacy planned-time placeholder is materialised first
        Assert.Equal(spec.Id, ((JsonObject)rows[1]!).StrOr("id"));

        var twin = ReminderDraft.New(Device, Now); twin.Kind = "interval"; twin.Date = first.Date;
        Assert.Contains("already enabled", ReminderDraft.Apply(twin.Build(Now, Device).Spec!, task, null));

        var edit = ReminderDraft.Editing(spec, Device, Now); edit.IntervalText = "90";
        Assert.Null(ReminderDraft.Apply(edit.Build(Now, Device).Spec!, task, 1));
        Assert.Equal(90, ReminderSpec.FromRow(ReminderSpec.Rows(task)[1])!.IntervalSchedule!.IntervalMinutes);
        Assert.Contains("changed", ReminderDraft.Apply(edit.Build(Now, Device).Spec!, task, 0));
    }

    [Fact]
    public void ApplyRefusesTheTwentyFirstReminder()
    {
        var task = TaskWith();
        for (var i = 0; i < ReminderSpec.Maximum - 1; i++)
        {
            var d = ReminderDraft.New(Device, Now); d.Kind = "interval"; d.Date = Now.AddHours(1 + i);
            Assert.Null(ReminderDraft.Apply(d.Build(Now, Device).Spec!, task, null));
        }
        var extra = ReminderDraft.New(Device, Now); extra.Kind = "interval"; extra.Date = Now.AddDays(9);
        Assert.Contains("limit", ReminderDraft.Apply(extra.Build(Now, Device).Spec!, task, null));
    }

    [Fact]
    public void RemovingTheLastRowStoresAnExplicitPlannedOptOut()
    {
        var task = TaskWith(ReminderSpec.Relative(-30));
        ReminderDraft.Remove(task, 0);
        var rows = ReminderSpec.Rows(task);
        Assert.Single(rows);
        var spec = ReminderSpec.FromRow(rows[0])!;
        Assert.Equal(ReminderSpec.PlannedId, spec.Id); Assert.False(spec.Enabled);
    }

    [Fact]
    public void ListShowsEveryKindAndMarksLocationAndForeignRowsReadOnly()
    {
        var task = TaskWith(ReminderSpec.Relative(0, ReminderSpec.PlannedId), ReminderSpec.Relative(-30), RT.CalendarSpec());
        var rows = (JsonArray)task["reminder_specs"]!;
        rows.Add(RT.Obj("""{"version":6,"id":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","kind":"location","channels":["local"],"enabled":true,"requested_name":"Home","location_reference":{"version":1,"transition":"arrive","repeats":false}}"""));
        rows.Add(RT.Obj("""{"version":1,"id":"bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb","kind":"place_request","channels":["local"],"enabled":true,"place_request":{"name":"Office","transition":"leave","repeats":true}}"""));
        rows.Add(RT.Obj("""{"version":99,"id":"cccccccc-cccc-4ccc-8ccc-cccccccccccc","kind":"telepathy","channels":["local"],"enabled":true}"""));
        rows.Add(RT.Obj("""{"version":1,"id":"dddddddd-dddd-4ddd-8ddd-dddddddddddd","kind":"relative","anchor":"planned","offset_minutes":-5,"channels":["push"],"enabled":true}"""));
        var list = ReminderRows.Describe(task, Device, Now);
        Assert.Equal([ReminderRowKind.Planned, ReminderRowKind.Editable, ReminderRowKind.Editable, ReminderRowKind.Location, ReminderRowKind.Location, ReminderRowKind.Unsupported, ReminderRowKind.OtherChannel],
            list.Select(r => r.Kind));
        Assert.Equal("Arrive at Home · set on another device", list[3].Label); Assert.Equal("Once", list[3].Status);
        Assert.Equal("Leave Office · set on another device", list[4].Label); Assert.Equal("Every visit", list[4].Status);
        Assert.Equal("Unsupported reminder", list[5].Label);
        Assert.StartsWith("Next · ", list[2].Status); Assert.EndsWith("Europe/Copenhagen", list[2].Status);
    }

    [Fact]
    public void StatusLineFollowsTheMacWording()
    {
        var past = ReminderSpec.Absolute(Now.AddDays(-1));
        var off = ReminderSpec.Relative(-30, null, false);
        var noPlan = new JsonObject { ["id"] = "t", ["reminder_specs"] = new JsonArray(ReminderSpec.Relative(-30).Raw.Clone()) };
        Assert.Equal("This reminder time has passed", ReminderRows.Status(past, TaskWith(), Device, Now));
        Assert.Equal("Off", ReminderRows.Status(off, TaskWith(), Device, Now));
        Assert.Equal("Waiting for a planned date", ReminderRows.Status(ReminderSpec.Relative(-30), noPlan, Device, Now));
        Assert.StartsWith("Fixed instant · ", ReminderRows.Status(ReminderSpec.Absolute(Now.AddDays(1)), TaskWith(), Device, Now));
        var elapsed = ReminderSpec.Interval(ReminderIntervalSchedule.Create(Now.AddHours(1), 30)!);
        Assert.EndsWith("· elapsed time", ReminderRows.Status(elapsed, TaskWith(), Device, Now));
        var ended = ReminderSpec.Interval(ReminderIntervalSchedule.Create(Now.AddDays(-3), 60, 2)!);
        Assert.Equal("This schedule has ended", ReminderRows.Status(ended, TaskWith(), Device, Now));
    }
}
