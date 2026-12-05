using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The Mac's multi-day calendar (3 days, 5 days, week): one card column per day. Column widths, which cards a day holds and in
/// what order, the open count in a column header, and what a drop on a day writes. Pure, so the Windows screen stays thin.
/// </summary>
public static class CalendarColumns
{
    /// <summary>Columns share the width equally down to this; a window too narrow even for this scrolls the period sideways.</summary>
    public const double MinimumColumnWidth = 96;

    /// <summary>Cards in columns narrower than this use the compact form: smaller type, a two-line title, no parent line, no count.</summary>
    public const double CompactCardWidth = 140;

    /// <summary>The hairline between two columns.</summary>
    public const double Divider = 1;

    /// <summary>How the columns fit the available width.</summary>
    /// <param name="ColumnWidth">Width of each column.</param>
    /// <param name="Compact">True when cards use the compact form.</param>
    /// <param name="Scrolls">True when the columns are wider than the pane and the period scrolls sideways.</param>
    public readonly record struct Fit(double ColumnWidth, bool Compact, bool Scrolls);

    /// <summary>The Mac's sizing: an equal share of the width (less the dividers), never narrower than <see cref="MinimumColumnWidth"/>.</summary>
    public static Fit Measure(double totalWidth, int days)
    {
        days = Math.Max(1, days);
        var share = Math.Max(0, (totalWidth - (days - 1) * Divider) / days);
        var width = Math.Max(share, MinimumColumnWidth);
        return new Fit(width, width < CompactCardWidth, share < MinimumColumnWidth);
    }

    /// <summary>One day's column.</summary>
    /// <param name="Day">The day.</param>
    /// <param name="Cards">Its tasks, in column order.</param>
    /// <param name="OpenCount">Open tasks in the column (the number beside the date).</param>
    /// <param name="IsToday">The current day: the weekday label and date read in the brand colour.</param>
    /// <param name="IsSelected">The selected day: a filled date circle and a tinted column.</param>
    public sealed record Column(DateOnly Day, IReadOnlyList<JsonObject> Cards, int OpenCount, bool IsToday, bool IsSelected)
    {
        /// <summary>The count beside the date: hidden in a compact column and when nothing is open.</summary>
        public bool ShowsCount(bool compact) => OpenCount > 0 && !compact;

        /// <summary>Screen-reader summary: "No tasks" or "3 tasks".</summary>
        public string Summary => OpenCount == 0 ? "No tasks" : OpenCount == 1 ? "1 task" : $"{OpenCount} tasks";
    }

    /// <summary>
    /// The tasks planned on a day in column order: the app's default order (priority bands, then the day's manual order), with open
    /// tasks ahead of completed ones. Headings never appear.
    /// </summary>
    public static List<JsonObject> Cards(IEnumerable<JsonObject> tasks, DateOnly day, IReadOnlyList<string> manualOrder, string zoneId)
    {
        var key = Civil.Key(day);
        var members = tasks.Where(t => Row.MayComplete(t) && CivilDay.PlannedDay(t, zoneId) == key).ToList();
        return DayPlacement.Arranged(members, manualOrder).Select((t, i) => (Task: t, Position: i))
            .OrderBy(x => x.Task.Bool("completed") ? 1 : 0).ThenBy(x => x.Position).Select(x => x.Task).ToList();
    }

    /// <summary>The ids of a day's manual order (the <c>view_orders</c> row whose id is the day).</summary>
    public static IReadOnlyList<string> ManualOrder(IEnumerable<JsonObject> viewOrders, DateOnly day)
    {
        var key = Civil.Key(day);
        var row = viewOrders.FirstOrDefault(r => r.Id() == key);
        return row?["ids"] is JsonArray ids ? ids.Select(i => i?.GetValue<string>() ?? "").Where(i => i.Length > 0).ToList() : new List<string>();
    }

    /// <summary>The columns for a run of days.</summary>
    public static List<Column> Build(IReadOnlyList<DateOnly> days, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> viewOrders, DateOnly today, DateOnly selected, string zoneId)
        => days.Select(day =>
        {
            var cards = Cards(tasks, day, ManualOrder(viewOrders, day), zoneId);
            return new Column(day, cards, cards.Count(t => !t.Bool("completed") && Row.MayComplete(t)), day == today, day == selected);
        }).ToList();

    /// <summary>
    /// What dropping a task on a day column writes, as on the Mac: the day's schedule change keeping the clock, the task placed at
    /// the end of its priority band in that day's manual order, and removal from This Evening. Nothing for a completed task.
    /// </summary>
    public static List<RowEdit> Drop(JsonObject task, DateOnly day, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> viewOrders, string account, DateOnly today, TimeZoneInfo zone)
    {
        if (Row.Completed(task)) return new();
        var key = Civil.Key(day);
        var members = tasks.Where(t => !Row.Completed(t) && CivilDay.PlannedDay(t, zone.Id) == key).ToList();
        var destination = DayPlacement.Arranged(members, ManualOrder(viewOrders, day));
        var others = destination.Where(t => t.Id() != task.Id()).ToList();
        var before = DayPlacement.Constrained(null, Row.Priority(task), others);
        // The order row is an upsert (the day may have no row yet), so it is prepared as a POST carrying the account, like every other order write.
        var changes = DayPlacement.Changes(task, key, destination.Select(t => t.Id()).ToList(), before, zone).Select(c => DayPlacement.Preparing(c, account)).ToList();
        // A task dropped on a day leaves This Evening in the same step, so one undo restores both.
        var evening = Planning.State(viewOrders, account, Civil.Key(today)).Evening;
        if (evening.Contains(task.Id()))
            changes.AddRange(Planning.RemoveFromEvening([task.Id()], tasks, viewOrders, account, Civil.Key(today), zone));
        return changes;
    }

    /// <summary>
    /// The column a pointer is over (for a drag between days), or null above or below the columns. Columns are
    /// <see cref="Fit.ColumnWidth"/> wide with a hairline between them; <paramref name="scrollX"/> is how far the period is scrolled.
    /// </summary>
    public static int? ColumnAt(double x, double scrollX, Fit fit, int days)
    {
        var pitch = fit.ColumnWidth + Divider;
        var index = (int)Math.Floor((x + scrollX) / pitch);
        return index < 0 || index >= days ? null : index;
    }
}
