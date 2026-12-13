using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Media;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>Reads that several Daily screens share: working hours, the ring, goals and the habit rules.</summary>
public static class DailyServices
{
    /// <summary>The real recurrence engine plugged into the habit seam (set up by <c>DailyFeature.Register</c>).</summary>
    public static HabitRules HabitRules { get; set; } = Wired();

    public static HabitRules Wired() => new()
    {
        Effective = Recurrence.Effective,
        Valid = Recurrence.Valid,
        Summary = Recurrence.Summary,
        NextDay = (task, zone) => Recurrence.Next(task, zone, null),
    };

    /// <summary>Whether a task is tracked as a habit: true (tracked), false (could be) or null (not eligible, so the menu shows nothing).</summary>
    public static bool? HabitTracked(AppHost host, JsonObject task)
    {
        var tasks = host.Rows("tasks").ToList();
        var ids = Habits.Pruned(Habits.Ids(host.Rows(Habits.Table), host.UserId), tasks, host.UserId);
        if (Habits.IsTracked(task, ids)) return true;
        return Habits.Eligible(task, host.UserId, HabitRules) ? false : null;
    }

    /// <summary>Starts or stops tracking a task's series as a habit (Mac: Track as Habit / Stop Tracking Habit).</summary>
    public static async System.Threading.Tasks.Task SetHabitAsync(AppHost host, JsonObject task, bool tracked)
    {
        try { await TaskActions.Current.SendAsync(Habits.SetTracked(task, tracked, host.Rows("tasks").ToList(), host.Rows(Habits.Table), host.UserId, HabitRules)); }
        catch (FeatureFailure e) { TaskActions.Current.Fail(e.Message); }
    }

    /// <summary>The settings row of the planner (<c>view_preferences</c> id "planner").</summary>
    public static JsonObject? PlannerRow(AppHost host) => host.Find("view_preferences", "planner");

    /// <summary>Working hours, or null when none are stored or they cannot be read.</summary>
    public static WorkingHours? Hours(AppHost host)
    {
        if (PlannerRow(host) is not { } row || row["working_hours"] is not JsonObject doc) return null;
        try { return WorkingHours.FromDocument(doc); } catch (PlannerFailure) { return null; }
    }

    public static MomentumGoals Goals(AppHost host)
    {
        // Goals live in the "insights" row (the planner row holds the working hours), as on the Mac and in the backup format.
        var doc = host.Find("view_preferences", "insights")?["productivity_goals"];
        try { return new MomentumGoals(doc, host.ZoneId); } catch (Exception) { return new MomentumGoals(host.ZoneId); }
    }

    /// <summary>Today's ring from the task rows.</summary>
    public static TodayRing Ring(AppHost host)
        => DayPlan.TodayRing(host.Rows("tasks").ToList(), CalendarServices.Hub.PlannerEventsOn(host.Today, host.Zone), host.Today, Hours(host), host.Zone);

    /// <summary>Segments for the <see cref="DayRing"/> control, in each project's colour.</summary>
    public static List<Taskfold.App.Controls.RingSegment> Segments(AppHost host, TodayRing ring, string? ghostId = null)
        => ring.Segments.Select(s => new Taskfold.App.Controls.RingSegment(s.Minutes, Hue(host, s.ProjectId).Pair, s.Done, ghostId is not null && s.Id == ghostId, s.Id)).ToList();

    public static ProjectHue Hue(AppHost host, string? projectId)
    {
        if (string.IsNullOrEmpty(projectId)) return ProjectPalette.Inbox;
        var project = host.Find("projects", projectId);
        return project is null ? ProjectPalette.Inbox : ProjectPalette.Hue(project.Str("color"), project.Id());
    }

    public static IBrush ProjectBrush(AppHost host, string? projectId) => Ui.Brand(Hue(host, projectId).Pair);

    public static HabitCalendar Calendar(AppHost host) => new(host.Zone, DayOfWeek.Monday);

    public static string TaskTitle(AppHost host, string? id) => id is null ? "" : host.Find("tasks", id)?.StrOr("title") ?? "";
}
