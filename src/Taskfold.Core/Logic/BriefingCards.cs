using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>What the morning card's primary button does.</summary>
public enum BriefingAction
{
    ScheduleMyDay,
    PlanMyDay,
}

/// <summary>Why no card is shown.</summary>
public enum BriefingHidden { Vacation, Planned, Dismissed, ShutDown, PastMorning, NothingToBrief, NothingOpen }

/// <summary>The morning card: "Thursday at a glance", the agenda and plan lines, at most one drop suggestion and one primary action.</summary>
public sealed record BriefingMorning(string Day, string Title, BriefingLine? Agenda, BriefingLine Plan, int PlannedMinutes, int? FreeMinutes, int OverMinutes,
    BriefingDrop? Drop, BriefingAction Action)
{
    /// <summary>The whole card as one screen-reader group.</summary>
    public string Spoken => string.Join(". ", new[] { Title, Agenda?.Spoken, Plan.Spoken, Drop?.Spoken }.Where(s => s is not null));
    /// <summary>"Schedule My Day" or "Plan My Day".</summary>
    public string ActionTitle => Action == BriefingAction.ScheduleMyDay ? "Schedule My Day" : "Plan My Day";
}

/// <summary>The wrap-up card shown once working hours are over and planned work is still open.</summary>
public sealed record BriefingWrapUp(string Day, int Done, int Open)
{
    public string Title => "Wrap up the day";
    /// <summary>"5 done · 2 still open".</summary>
    public string Detail => $"{Done} done · {Open} still open";
    public string Spoken => $"{Title}. {Done} done, {Open} still open";
    public string Action => "Shut Down";
}

/// <summary>The decision: at most one card, or why there is none.</summary>
public sealed record BriefingOutcome(BriefingMorning? Morning, BriefingWrapUp? WrapUp, BriefingHidden? Hidden)
{
    public static BriefingOutcome OfMorning(BriefingMorning m) => new(m, null, null);
    public static BriefingOutcome OfWrapUp(BriefingWrapUp w) => new(null, w, null);
    public static BriefingOutcome Hide(BriefingHidden h) => new(null, null, h);
}

/// <summary>Everything the decision reads (Swift <c>Briefing.Inputs</c>).</summary>
public sealed class BriefingInputs
{
    public IReadOnlyList<JsonObject> Tasks { get; init; } = [];
    /// <summary>Today's calendar events; ignored without <see cref="CalendarConnected"/>.</summary>
    public IReadOnlyList<PlannerEvent> Events { get; init; } = [];
    /// <summary>False when no calendar is connected: the agenda line then uses working hours.</summary>
    public bool CalendarConnected { get; init; } = true;
    public WorkingHours? Hours { get; init; }
    public required DayPlanState State { get; init; }
    public bool Dismissed { get; init; }
    public bool Vacation { get; init; }
    public int CompletedToday { get; init; }
    public ISet<string> SharedTaskIds { get; init; } = new HashSet<string>();
    public required DateTimeOffset Now { get; init; }
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    public CultureInfo Culture { get; init; } = CultureInfo.GetCultureInfo("en-US");
}

public static partial class Briefing
{
    static RescheduleWorkingHours? Convert(WorkingHours? h) => h is null ? null : new RescheduleWorkingHours(h.Start, h.End, h.Weekdays);

    /// <summary><see cref="IsBeforeMorningCutoff(DateTimeOffset, RescheduleWorkingHours?, TimeZoneInfo)"/> for the planner's hours.</summary>
    public static bool IsBeforeCutoff(DateTimeOffset now, WorkingHours? hours, TimeZoneInfo zone) => IsBeforeMorningCutoff(now, Convert(hours), zone);

    /// <summary>Which card Today shows now, if any. One card at a time; the wrap-up card wins when working hours end before the morning cut-off.</summary>
    public static BriefingOutcome Outcome(BriefingInputs inputs)
    {
        if (inputs.Vacation) return BriefingOutcome.Hide(BriefingHidden.Vacation);
        var zone = inputs.Zone;
        var todayDate = Civil.Today(inputs.Now, zone);
        var today = Civil.Key(todayDate);
        if (inputs.State.ShutDown) return BriefingOutcome.Hide(BriefingHidden.ShutDown);

        if (DayPlan.IsAfterWorkingHours(inputs.Now, inputs.Hours, zone))
        {
            var open = DayPlan.OpenForShutdown(inputs.Tasks, inputs.State.PlannedIds, today, zone);
            if (open.Count == 0) return BriefingOutcome.Hide(BriefingHidden.NothingOpen);
            return BriefingOutcome.OfWrapUp(new BriefingWrapUp(today, Math.Max(0, inputs.CompletedToday), open.Count));
        }

        if (inputs.State.Planned) return BriefingOutcome.Hide(BriefingHidden.Planned);
        if (inputs.Dismissed) return BriefingOutcome.Hide(BriefingHidden.Dismissed);
        if (!IsBeforeCutoff(inputs.Now, inputs.Hours, zone)) return BriefingOutcome.Hide(BriefingHidden.PastMorning);
        return Morning(inputs, todayDate, today);
    }

    static BriefingOutcome Morning(BriefingInputs inputs, DateOnly todayDate, string today)
    {
        var zone = inputs.Zone;
        var todays = DayPlan.TodayTasks(inputs.Tasks, today, zone);
        var overdue = OverdueTasks(inputs.Tasks, today, zone);
        var drop = DropCandidate(inputs.Tasks, today, zone, inputs.SharedTaskIds);
        if (todays.Count == 0 && overdue.Count == 0) return BriefingOutcome.Hide(BriefingHidden.NothingToBrief);

        var bounds = PlannerClock.Bounds(todayDate, zone);
        var events = inputs.CalendarConnected ? inputs.Events.Where(e => e.End > bounds.Start && e.Start < bounds.End).ToList() : new List<PlannerEvent>();
        var ring = DayPlan.TodayRing(inputs.Tasks.ToList(), events, todayDate, inputs.Hours, zone);
        var totals = new BriefingTotals(ring.TaskCount, ring.PlannedMinutes, ring.UnestimatedCount, ring.HasWorkingHours ? ring.FreeMinutes : 0, 0);
        var ready = todays.Any(t => Row.DurationMinutes(t) is not null && !DayPlan.IsTimed(t, zone));
        var card = new BriefingMorning(today, Title(inputs.Now, zone), AgendaLine(events, inputs.CalendarConnected, totals, zone, inputs.Culture),
            PlanLine(totals), ring.PlannedMinutes, ring.HasWorkingHours ? ring.FreeMinutes : null, ring.OverMinutes, drop,
            ready ? BriefingAction.ScheduleMyDay : BriefingAction.PlanMyDay);
        return BriefingOutcome.OfMorning(card);
    }

    /// <summary>"3 meetings, first at 9:30 · 4h 30m free", or "4h 30m of working hours" without calendar access.</summary>
    public static BriefingLine? AgendaLine(IReadOnlyList<PlannerEvent> events, bool connected, BriefingTotals totals, TimeZoneInfo zone, CultureInfo? culture = null)
    {
        var hasHours = totals.WorkingMinutes > 0;
        if (!connected)
        {
            if (!hasHours) return null;
            var minutes = totals.WorkingMinutes;
            return new BriefingLine([new BriefingSegment(DayPlan.Duration(minutes), Strong: true), new BriefingSegment(" of working hours")], $"{DayPlan.Spoken(minutes)} of working hours");
        }
        var meetings = events.Where(e => !e.AllDay && e.End > e.Start).OrderBy(e => e.Start).ToList();
        var segments = new List<BriefingSegment>(); var spoken = new List<string>();
        if (meetings.Count > 0)
        {
            var count = meetings.Count == 1 ? "1 meeting" : $"{meetings.Count} meetings";
            var local = TimeZoneInfo.ConvertTime(meetings[0].Start, zone);
            var clock = ClockFormat.String(local.Hour, local.Minute, culture);
            segments.Add(new BriefingSegment(count, Strong: true)); segments.Add(new BriefingSegment($", first at {clock}"));
            spoken.Add($"{count}, first at {clock}");
        }
        else { segments.Add(new BriefingSegment("No meetings", Strong: true)); spoken.Add("No meetings"); }
        if (hasHours)
        {
            segments.Add(new BriefingSegment(" · ")); segments.Add(new BriefingSegment(DayPlan.Duration(totals.FreeMinutes) + " free", Strong: true));
            spoken.Add($"{DayPlan.Spoken(totals.FreeMinutes)} free");
        }
        else if (meetings.Count == 0) return null;
        return new BriefingLine(segments, string.Join(", ", spoken));
    }
}
