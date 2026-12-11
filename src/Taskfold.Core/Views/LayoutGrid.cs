using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>English day and month names used by the Mac client's en locale.</summary>
public static class DayNames
{
    /// <summary>Sunday-first full weekday names.</summary>
    public static readonly string[] Weekdays = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    /// <summary>Sunday-first short weekday names.</summary>
    public static readonly string[] ShortWeekdays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    /// <summary>Short month names.</summary>
    public static readonly string[] ShortMonths = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    /// <summary>Full month names.</summary>
    public static readonly string[] Months = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];
    /// <summary>Civil day key <c>yyyy-MM-dd</c>.</summary>
    public static string Key(DateOnly d) => Wire.Day(d);
}

/// <summary>The ways a task scope can be laid out; the stored value lives in <c>view_preferences.layout</c> / <c>saved_views.layout</c>.</summary>
public static class TaskLayout
{
    /// <summary>List.</summary>
    public const string List = "list";
    /// <summary>Board.</summary>
    public const string Board = "board";
    /// <summary>Calendar.</summary>
    public const string Calendar = "calendar";
    /// <summary>All layouts in menu order.</summary>
    public static readonly IReadOnlyList<string> All = [List, Board, Calendar];

    /// <summary>Layouts valid for a scope. Saved filters stay list/board because older clients reject <c>calendar</c> there.</summary>
    public static IReadOnlyList<string> Available(TaskScope scope) => scope.Kind switch
    {
        TaskScopeKind.Project or TaskScopeKind.Upcoming => [List, Board, Calendar],
        TaskScopeKind.Today or TaskScopeKind.Label or TaskScopeKind.Inbox or TaskScopeKind.Saved => [List, Board],
        _ => [List],
    };

    /// <summary>A stored value that is not valid for the scope reads as list; the stored value itself is never rewritten.</summary>
    public static string Resolved(string stored, TaskScope scope) => Available(scope).Contains(stored) ? stored : List;

    /// <summary>Menu title.</summary>
    public static string Title(string layout) => layout switch { Board => "Board", Calendar => "Calendar", _ => "List" };
}

/// <summary>Kind of a board column.</summary>
public sealed record LayoutColumnKind(string Type, string Day = "", string Project = "", string Section = "")
{
    /// <summary>The overdue column.</summary>
    public static readonly LayoutColumnKind Overdue = new("overdue");
    /// <summary>A day column.</summary>
    public static LayoutColumnKind OfDay(string day) => new("day", Day: day);
    /// <summary>A project column (empty id is the Inbox).</summary>
    public static LayoutColumnKind OfProject(string project) => new("project", Project: project);
    /// <summary>A section column.</summary>
    public static LayoutColumnKind OfSection(string project, string section) => new("section", Project: project, Section: section);
}

/// <summary>One board column: a day, a project or a section, with the tasks it holds.</summary>
public sealed class LayoutColumn
{
    /// <summary>Stable id (<c>overdue</c>, <c>day:&lt;key&gt;</c>, <c>project:&lt;id&gt;</c>).</summary>
    public string Id { get; init; } = "";
    /// <summary>Column kind.</summary>
    public LayoutColumnKind Kind { get; init; } = LayoutColumnKind.Overdue;
    /// <summary>Heading.</summary>
    public string Title { get; init; } = "";
    /// <summary>Secondary heading (for example "Nov 11").</summary>
    public string? Subtitle { get; init; }
    /// <summary>Tasks in the column.</summary>
    public List<JsonObject> Tasks { get; init; } = new();
    /// <summary>Open tasks (not completed, not headings).</summary>
    public int OpenCount => Tasks.Count(t => ViewRows.MayComplete(t) && !TaskRow.Completed(t));
}

/// <summary>Upcoming as a board: Overdue first when needed, one column per day for the next seven days, then later days that hold work.</summary>
public static class UpcomingColumns
{
    /// <summary>Builds the columns for <paramref name="today"/> seen in <paramref name="timeZone"/>.</summary>
    public static List<LayoutColumn> Build(IEnumerable<JsonObject> tasks, DateOnly today, string timeZone, int days = 7)
    {
        var todayKey = DayNames.Key(today);
        var overdue = new List<JsonObject>(); var byDay = new Dictionary<string, List<JsonObject>>(); var seen = new HashSet<string>();
        foreach (var task in tasks)
        {
            if (!seen.Add(task.Id())) continue;
            var day = CivilDay.PlannedDay(task, timeZone);
            if (day.Length == 0) continue;
            if (string.CompareOrdinal(day, todayKey) < 0) { if (!TaskRow.Completed(task) && ViewRows.MayComplete(task)) overdue.Add(task); continue; }
            if (!byDay.TryGetValue(day, out var list)) byDay[day] = list = new List<JsonObject>();
            list.Add(task);
        }
        var columns = new List<LayoutColumn>();
        if (overdue.Count > 0)
            columns.Add(new LayoutColumn { Id = "overdue", Kind = LayoutColumnKind.Overdue, Title = "Overdue", Tasks = overdue.OrderBy(t => CivilDay.PlannedDay(t, timeZone), StringComparer.Ordinal).ToList() });
        var near = Enumerable.Range(0, Math.Max(0, days)).Select(i => DayNames.Key(today.AddDays(i)));
        foreach (var key in near.Union(byDay.Keys).OrderBy(k => k, StringComparer.Ordinal))
            columns.Add(new LayoutColumn { Id = "day:" + key, Kind = LayoutColumnKind.OfDay(key), Title = DayTitle(key, todayKey), Subtitle = DayDetail(key), Tasks = byDay.TryGetValue(key, out var l) ? l : new() });
        return columns;
    }

    /// <summary>Today, Tomorrow or the weekday name.</summary>
    public static string DayTitle(string key, string today)
    {
        if (Wire.ParseDay(key) is not { } date || Wire.ParseDay(today) is not { } t) return key;
        if (key == today) return "Today";
        if (date.DayNumber - t.DayNumber == 1) return "Tomorrow";
        return DayNames.Weekdays[(int)date.DayOfWeek];
    }

    /// <summary>"11 Nov": the day and abbreviated month the list's date headers use (<see cref="DayFormat.DayMonth"/>).</summary>
    public static string? DayDetail(string key, CultureInfo? culture = null) => Wire.ParseDay(key) is { } d ? DayFormat.DayMonth(d, culture) : null;
}

/// <summary>The one day-and-month format shared by list date headers and board column headers, so the two cannot drift.</summary>
public static class DayFormat
{
    /// <summary>"9 Dec": day then abbreviated month, in the given culture (the current culture when null).</summary>
    public static string DayMonth(DateOnly day, CultureInfo? culture = null) => day.ToString("d MMM", culture ?? CultureInfo.CurrentCulture);

    /// <summary>"Wed 9 Dec": the list header form, a weekday before <see cref="DayMonth"/>.</summary>
    public static string WeekdayDayMonth(DateOnly day, CultureInfo? culture = null) => day.ToString("ddd", culture ?? CultureInfo.CurrentCulture) + " " + DayMonth(day, culture);
}

/// <summary>Today and label boards: one column per project (the Inbox first), only for projects that hold tasks.</summary>
public static class ProjectColumns
{
    /// <summary>Id of the Inbox column.</summary>
    public const string InboxId = "project:";

    /// <summary>Builds the columns; unknown project ids become "Shared project" columns after the known ones.</summary>
    public static List<LayoutColumn> Build(IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> projects)
    {
        var byProject = new Dictionary<string, List<JsonObject>>(); var seen = new HashSet<string>();
        foreach (var task in tasks)
        {
            if (!seen.Add(task.Id())) continue;
            var key = task.StrOr("project_id");
            if (!byProject.TryGetValue(key, out var l)) byProject[key] = l = new List<JsonObject>();
            l.Add(task);
        }
        var columns = new List<LayoutColumn>();
        if (byProject.TryGetValue("", out var inbox) && inbox.Count > 0)
            columns.Add(new LayoutColumn { Id = InboxId, Kind = LayoutColumnKind.OfProject(""), Title = "Inbox", Tasks = inbox });
        var used = new HashSet<string> { "" };
        foreach (var p in projects)
            if (byProject.ContainsKey(p.Id()) && used.Add(p.Id()))
                columns.Add(new LayoutColumn { Id = "project:" + p.Id(), Kind = LayoutColumnKind.OfProject(p.Id()), Title = TaskRow.Name(p), Tasks = byProject[p.Id()] });
        foreach (var id in byProject.Keys.OrderBy(k => k, StringComparer.Ordinal))
            if (used.Add(id)) columns.Add(new LayoutColumn { Id = "project:" + id, Kind = LayoutColumnKind.OfProject(id), Title = "Shared project", Tasks = byProject[id] });
        return columns;
    }
}

/// <summary>
/// A month laid out as whole weeks, honouring the first weekday. Each task appears once, on the day it is next
/// due. Tasks without a date are counted for the footer instead of being placed.
/// </summary>
public sealed class MonthGrid
{
    /// <summary>One day cell.</summary>
    public sealed class Cell
    {
        /// <summary>Day key.</summary>
        public string Id { get; init; } = "";
        /// <summary>The civil day.</summary>
        public DateOnly Date { get; init; }
        /// <summary>Day of month.</summary>
        public int DayNumber { get; init; }
        /// <summary>Inside the displayed month.</summary>
        public bool InMonth { get; init; }
        /// <summary>The current day.</summary>
        public bool IsToday { get; init; }
        /// <summary>Before today.</summary>
        public bool IsPast { get; init; }
        /// <summary>Ordered tasks (priority, then planned time, then source order).</summary>
        public List<JsonObject> Tasks { get; init; } = new();
        /// <summary>Titles shown before "+n more".</summary>
        public int TitleLimit { get; init; } = 3;
        /// <summary>The first <see cref="TitleLimit"/> tasks.</summary>
        public List<JsonObject> VisibleTasks => Tasks.Take(TitleLimit).ToList();
        /// <summary>Tasks hidden behind "+n more".</summary>
        public int Overflow => MonthGrid.OverflowOf(Tasks.Count, TitleLimit).Extra;
        /// <summary>Open tasks on a past day are overdue.</summary>
        public bool IsOverdue(JsonObject task) => IsPast && !TaskRow.Completed(task) && ViewRows.MayComplete(task);
        /// <summary>Number of overdue tasks in the cell.</summary>
        public int OverdueCount => Tasks.Count(IsOverdue);
    }

    /// <summary>First day of the month.</summary>
    public DateOnly MonthStart { get; init; }
    /// <summary>Short weekday names starting at the first weekday.</summary>
    public List<string> WeekdaySymbols { get; init; } = new();
    /// <summary>Whole weeks of seven cells.</summary>
    public List<List<Cell>> Weeks { get; init; } = new();
    /// <summary>Open tasks without a date.</summary>
    public int UndatedCount { get; init; }

    /// <summary>All cells in order.</summary>
    public IEnumerable<Cell> Cells => Weeks.SelectMany(w => w);
    /// <summary>"3 tasks without a date" or null.</summary>
    public string? UndatedFooter => MonthGrid.UndatedFooterFor(UndatedCount);
    /// <summary>Cell by day key.</summary>
    public Cell? CellFor(string day) => Cells.FirstOrDefault(c => c.Id == day);

    /// <summary>Titles shown and hidden for a count.</summary>
    public static (int Shown, int Extra) OverflowOf(int count, int limit = 3) { var shown = Math.Max(0, Math.Min(count, limit)); return (shown, Math.Max(0, count - shown)); }

    /// <summary>Footer text for undated tasks.</summary>
    public static string? UndatedFooterFor(int count) => count > 0 ? $"{count} {(count == 1 ? "task" : "tasks")} without a date" : null;

    /// <summary>First day of the month <paramref name="offset"/> months from <paramref name="month"/>.</summary>
    public static DateOnly Shifted(DateOnly month, int offset) => new DateOnly(month.Year, month.Month, 1).AddMonths(offset);

    /// <summary>Days that hold at least one open task, for dot indicators.</summary>
    public static HashSet<string> BusyDays(IEnumerable<JsonObject> tasks, string timeZone)
    {
        var days = new HashSet<string>();
        foreach (var t in tasks)
        {
            if (TaskRow.Completed(t)) continue;
            var d = CivilDay.PlannedDay(t, timeZone);
            if (d.Length > 0) days.Add(d);
        }
        return days;
    }

    /// <summary>Builds the grid of the month containing <paramref name="month"/>.</summary>
    public static MonthGrid Build(DateOnly month, IEnumerable<JsonObject> tasks, DateOnly today, DayOfWeek firstWeekday, string timeZone, int titleLimit = 3)
    {
        var first = new DateOnly(month.Year, month.Month, 1);
        var lead = ((int)first.DayOfWeek - (int)firstWeekday + 7) % 7;
        var length = DateTime.DaysInMonth(first.Year, first.Month);
        var weekCount = (lead + length + 6) / 7;
        var todayKey = DayNames.Key(today);
        var byDay = new Dictionary<string, List<JsonObject>>(); var seen = new HashSet<string>(); int undated = 0;
        foreach (var task in tasks)
        {
            if (!seen.Add(task.Id())) continue;
            var day = CivilDay.PlannedDay(task, timeZone);
            if (day.Length == 0) { if (!TaskRow.Completed(task) && ViewRows.MayComplete(task)) undated++; continue; }
            if (!byDay.TryGetValue(day, out var l)) byDay[day] = l = new List<JsonObject>();
            l.Add(task);
        }
        var weeks = new List<List<Cell>>();
        for (int week = 0; week < weekCount; week++)
        {
            var row = new List<Cell>();
            for (int weekday = 0; weekday < 7; weekday++)
            {
                var date = first.AddDays(week * 7 + weekday - lead);
                var key = DayNames.Key(date);
                var ordered = (byDay.TryGetValue(key, out var l) ? l : new()).Select((t, i) => (t, i)).OrderBy(x => TaskRow.Priority(x.t)).ThenBy(x => x.t.StrOr("due_time"), Comparer<string>.Create(CompareTimes)).ThenBy(x => x.i).Select(x => x.t).ToList();
                row.Add(new Cell { Id = key, Date = date, DayNumber = date.Day, InMonth = date.Month == first.Month, IsToday = key == todayKey, IsPast = string.CompareOrdinal(key, todayKey) < 0, Tasks = ordered, TitleLimit = titleLimit });
            }
            weeks.Add(row);
        }
        var symbols = Enumerable.Range(0, 7).Select(i => DayNames.ShortWeekdays[((int)firstWeekday + i) % 7]).ToList();
        return new MonthGrid { MonthStart = first, WeekdaySymbols = symbols, Weeks = weeks, UndatedCount = undated };
    }

    /// <summary>Empty times sort last; otherwise ordinal.</summary>
    static int CompareTimes(string? a, string? b)
    {
        a ??= ""; b ??= "";
        if (a == b) return 0;
        if (a.Length == 0) return 1;
        if (b.Length == 0) return -1;
        return string.CompareOrdinal(a, b);
    }
}
