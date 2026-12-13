using System;
using System.Linq;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>What the tray shows about today: the digest, and whether anything was finished today (for the "You did it" empty state).</summary>
public sealed record TrayState(TrayDigest Digest, bool FinishedSomething, int Lingering = 0);

/// <summary>Reads today's tasks for the tray icon and its flyout.</summary>
public static class TrayData
{
    public static TrayState Load(AppHost host)
    {
        var snapshot = host.Snapshot;
        var source = new ListSource
        {
            Tasks = CompletionLinger.Overlay(snapshot.RowsOf("tasks")), Projects = snapshot.RowsOf("projects").ToList(),
            Sections = snapshot.RowsOf("sections").ToList(), Labels = snapshot.RowsOf("labels").ToList(),
            SavedViews = snapshot.RowsOf("saved_views").ToList(), ViewOrders = snapshot.RowsOf("view_orders").ToList(),
            UserId = host.UserId,
        };
        var today = Wire.Day(host.Today);
        var query = new ListQuery { Scope = TaskScope.Today, Today = today, TimeZone = host.ZoneId, Now = DateTimeOffset.Now, ShowBlocked = true };
        var rows = TaskLists.Today(source, query).SelectMany(s => s.Tasks).ToList();
        var digest = TrayDigest.Build(rows, today, host.ZoneId);
        var finished = digest.Total == 0 && source.Tasks.Any(t => Row.Completed(t) && CompletedToday(t, host));
        // A task checked a moment ago keeps its row until the linger ends but no longer counts as open (the Mac does the same).
        return new TrayState(digest, finished, rows.Count(t => CompletionLinger.IsLingering(t.Id())));
    }

    /// <summary>The running focus session if there is one, otherwise the task in progress or coming up next (same rule as the Today header).</summary>
    public static NowNextItem Now(AppHost host, DateTimeOffset now)
    {
        var tasks = host.Rows("tasks").ToList();
        if (Daily.FocusService.Instance.Active is { } s && tasks.FirstOrDefault(t => string.Equals(t.Id(), s.TaskId, StringComparison.OrdinalIgnoreCase)) is { } task && !s.Finished(now))
            return NowNextItem.OfFocus(new NowNextFocus(task.Id(), task.StrOr("title"), s.Remaining(now), s.Status == FocusStatus.Paused));
        return NowNext.Resolve(null, tasks, now, host.Zone);
    }

    static bool CompletedToday(System.Text.Json.Nodes.JsonObject task, AppHost host)
        => DateTimeOffset.TryParse(task.Str("completed_at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at)
           && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, host.Zone).DateTime) == host.Today;
}
