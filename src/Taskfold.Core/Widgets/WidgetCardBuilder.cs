using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One day's capacity figures, as the Day capacity widget prints them (minutes).</summary>
public sealed record WidgetCapacityInput(int Working, int Busy, int Estimated, int Unknown, int Overdue, bool CalendarIncluded)
{
    /// <summary>Working time left after the calendar and the task estimates; negative when over.</summary>
    public int After => Working - Busy - Estimated;
}

/// <summary>Everything the cards are built from: the local store's rows and a few readings of the moment.</summary>
public sealed class WidgetInputs
{
    /// <summary>Tasks, projects, sections, labels, saved views and view orders of the open workspace.</summary>
    public ListSource Source { get; init; } = new();
    public DateOnly Today { get; init; }
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    public DateTimeOffset Now { get; init; } = DateTimeOffset.Now;
    /// <summary>The running or paused focus session, if any.</summary>
    public FocusSession? Focus { get; init; }
    /// <summary>Today's and tomorrow's capacity; null when working hours are unknown.</summary>
    public WidgetCapacityInput? CapacityToday { get; init; }
    /// <summary>Leave task and note names off the cards (Settings ▸ Desktop).</summary>
    public bool HideTitles { get; init; }
}

/// <summary>
/// What each of the twelve widgets shows, built from the local store. The wording is the Mac widget's; the rules (which tasks, in which
/// order, what an empty card says) are the Mac's too. Pure functions of <see cref="WidgetInputs"/>: no I/O, unit tested.
/// </summary>
public static class WidgetCardBuilder
{
    /// <summary>Rows kept on a card (the large size shows seven).</summary>
    public const int MaxItems = 7;
    /// <summary>Choices offered per choosable widget.</summary>
    public const int MaxChoices = 30;
    /// <summary>Estimates the Small window widget fits.</summary>
    public const int WindowMinutes = 25;
    /// <summary>Days the Deadline radar looks ahead.</summary>
    public const int DeadlineDays = 7;

    static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    static readonly string[] Weekdays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

    // ---- Publication ---------------------------------------------------------------------------------------------

    /// <summary>The snapshot the provider reads: a card for every widget, and the choices and per-choice cards of the three choosable ones.</summary>
    public static WidgetSnapshot Snapshot(WidgetInputs inputs)
    {
        var cards = new Dictionary<string, WidgetCard>();
        var choosable = new Dictionary<string, WidgetChoiceSet>();
        foreach (var definition in WidgetCatalog.All)
        {
            if (!definition.NeedsChoice) { cards[definition.Id] = Card(definition.Kind, inputs); continue; }
            var choices = Choices(definition.Kind, inputs);
            choosable[definition.Id] = new WidgetChoiceSet
            {
                Choices = choices,
                Cards = choices.ToDictionary(c => c.Id, c => Card(definition.Kind, inputs, c.Id)),
            };
        }
        return new WidgetSnapshot { UpdatedAt = inputs.Now, Cards = cards, Choosable = choosable };
    }

    /// <summary>The card of a widget. <paramref name="choice"/> is the picked list, note or project for the widgets that need one.</summary>
    public static WidgetCard Card(WidgetKind kind, WidgetInputs inputs, string? choice = null)
    {
        var card = kind switch
        {
            WidgetKind.Today => Today(inputs),
            WidgetKind.Focus => Focus(inputs),
            WidgetKind.Week => Week(inputs),
            WidgetKind.Capture => Capture(),
            WidgetKind.Deadline => Deadline(inputs),
            WidgetKind.SmallWindow => SmallWindow(inputs),
            WidgetKind.MyList => MyList(inputs, choice),
            WidgetKind.DayCapacity => Capacity(inputs),
            WidgetKind.InboxReset => Inbox(inputs),
            WidgetKind.PinnedNote => PinnedNote(inputs, choice),
            WidgetKind.FocusSession => FocusSession(inputs),
            _ => ProjectPulse(inputs, choice),
        };
        return inputs.HideTitles ? Redacted(card) : card;
    }

    /// <summary>The card shown before the app has published anything, or after sign-out.</summary>
    public static WidgetCard OpenApp(WidgetKind kind)
    {
        var d = WidgetCatalog.Get(kind);
        return new WidgetCard
        {
            Id = d.Id, State = WidgetState.OpenApp, Title = d.Title, Message = "Open Taskfold", Hint = "Open Taskfold to load your tasks.",
            Url = TaskfoldLink.TodayUrl, Actions = [new WidgetAction("Open Taskfold", TaskfoldLink.TodayUrl)],
        };
    }

    /// <summary>The card of a list, note or project widget that has no (or a vanished) choice: it offers the choices.</summary>
    public static WidgetCard ChooseCard(WidgetKind kind, IReadOnlyList<WidgetChoice> choices, bool unavailable)
    {
        var d = WidgetCatalog.Get(kind);
        var (title, hint) = kind switch
        {
            WidgetKind.MyList => ("Choose your list", "Pick a project, label or saved filter."),
            WidgetKind.PinnedNote => ("Keep a thought close", "Pin notes in Taskfold, then choose one here."),
            _ => ("Choose a project", "Pick the project this widget follows."),
        };
        if (unavailable) (title, hint) = kind == WidgetKind.PinnedNote ? ("Note unavailable", "It was unpinned or removed. Choose another.") : ("Unavailable", "That is gone. Choose another.");
        if (choices.Count == 0 && kind == WidgetKind.PinnedNote) hint = "Pin notes in Taskfold, then choose one here.";
        return new WidgetCard { Id = d.Id, State = WidgetState.Choose, Title = d.Title, Message = title, Hint = hint, Choices = choices, Url = TaskfoldLink.TodayUrl };
    }

    // ---- Shared readings -----------------------------------------------------------------------------------------

    static string Day(DateOnly d) => Wire.Day(d);

    static ListQuery Query(WidgetInputs i, TaskScope scope) => new()
    {
        Scope = scope, Today = Day(i.Today), TimeZone = i.Zone.Id, Now = i.Now, ShowBlocked = true,
    };

    static bool Open(JsonObject t) => Row.MayComplete(t) && !Row.Completed(t);

    static Dictionary<string, JsonObject> ProjectsById(WidgetInputs i)
        => i.Source.Projects.GroupBy(p => p.Id()).ToDictionary(g => g.Key, g => g.First());

    static string HexOf(BrandRgb c) => $"#{(int)Math.Round(c.Red * 255):X2}{(int)Math.Round(c.Green * 255):X2}{(int)Math.Round(c.Blue * 255):X2}";

    /// <summary>The identity colour of a task's project (the Inbox's grey without one) and the nearest Adaptive Card colour name.</summary>
    static (string Hex, string Tone) Accent(JsonObject task, Dictionary<string, JsonObject> projects)
    {
        var projectId = task.StrOr("project_id");
        var hue = projects.TryGetValue(projectId, out var p) ? ProjectPalette.Hue(p.Str("color"), p.Id()) : ProjectPalette.Inbox;
        var tone = hue.Id switch { "home" or "garden" => "Good", "personal" => "Warning", "work" or "studio" or "travel" => "Accent", _ => "Default" };
        return (HexOf(hue.Pair.Light), tone);
    }

    static string ProjectName(JsonObject task, Dictionary<string, JsonObject> projects)
        => projects.TryGetValue(task.StrOr("project_id"), out var p) && p.StrOr("name").Length > 0 ? p.StrOr("name") : "Inbox";

    static string Priority(JsonObject t) => "P" + Row.Priority(t).ToString(CultureInfo.InvariantCulture);

    /// <summary>"Fri, Dec 12".</summary>
    static string LongDay(DateOnly d) => $"{Weekdays[(int)d.DayOfWeek]}, {Months[d.Month - 1]} {d.Day}";

    /// <summary>"Dec 14".</summary>
    static string ShortDay(DateOnly d) => $"{Months[d.Month - 1]} {d.Day}";

    /// <summary>"14:30" in the device's zone for a timed task, "" for an all-day one.</summary>
    static string Clock(JsonObject t, WidgetInputs i)
    {
        var due = t.StrOr("due_time");
        if (due.Length == 0) return "";
        if (TaskPlanning.Start(t, i.Zone) is { } start) return TimeZoneInfo.ConvertTime(start, i.Zone).ToString("HH:mm", CultureInfo.InvariantCulture);
        return due.Length >= 5 ? due[..5] : due;
    }

    static string TaskUrl(JsonObject t) => TaskfoldLink.ForTask(t.Id());

    /// <summary>Minutes as "45m", "2h", "1h 30m" (sign dropped; callers add "over").</summary>
    public static string Minutes(int value)
    {
        value = Math.Abs(value);
        if (value < 60) return value + "m";
        return value % 60 == 0 ? $"{value / 60}h" : $"{value / 60}h {value % 60}m";
    }

    static WidgetItem Item(JsonObject t, WidgetInputs i, Dictionary<string, JsonObject> projects, string detail, string trailing = "")
    {
        var (hex, tone) = Accent(t, projects);
        return new WidgetItem(t.StrOr("title"), detail, hex, TaskUrl(t), trailing, tone);
    }

    /// <summary>Scheduled tasks due today or earlier: Overdue, today's and This Evening, in the Today list's order.</summary>
    static List<JsonObject> TodayRows(WidgetInputs i)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return TaskLists.Today(i.Source, Query(i, TaskScope.Today)).SelectMany(s => s.Tasks).Where(t => Open(t) && seen.Add(t.Id())).ToList();
    }

    static string Plain(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

    // ---- The twelve cards ----------------------------------------------------------------------------------------

    static WidgetCard Today(WidgetInputs i)
    {
        var rows = TodayRows(i);
        var projects = ProjectsById(i);
        var today = Day(i.Today);
        var parentTitle = i.Source.Tasks.GroupBy(t => t.Id()).ToDictionary(g => g.Key, g => g.First().StrOr("title"));
        string Detail(JsonObject t)
        {
            var parts = new List<string>();
            if (t.StrOr("parent_id") is { Length: > 0 } parent && parentTitle.TryGetValue(parent, out var name)) parts.Add(name);
            var planned = CivilDay.PlannedDay(t, i.Zone.Id);
            var clock = Clock(t, i);
            parts.Add(string.CompareOrdinal(planned, today) < 0 && planned.Length > 0 ? "Overdue · " + Priority(t) : clock.Length == 0 ? Priority(t) : clock);
            return string.Join(" · ", parts);
        }
        return new WidgetCard
        {
            Id = "TaskfoldToday", Title = "Today", Subtitle = LongDay(i.Today), Headline = rows.Count.ToString(CultureInfo.InvariantCulture), HeadlineCaption = rows.Count == 1 ? "task" : "tasks",
            State = rows.Count == 0 ? WidgetState.Empty : WidgetState.Ready,
            Message = rows.Count == 0 ? "All clear for today" : "", Hint = rows.Count == 0 ? "No scheduled tasks outstanding." : "",
            Items = rows.Take(MaxItems).Select(t => Item(t, i, projects, Detail(t))).ToList(), Total = rows.Count,
            Actions = [new WidgetAction("Capture task", "taskfold://add")], Url = TaskfoldLink.TodayUrl, Accent = "#2F5BD3",
        };
    }

    static WidgetCard Focus(WidgetInputs i)
    {
        var projects = ProjectsById(i);
        var today = Day(i.Today);
        var task = TodayRows(i).FirstOrDefault()
            ?? Ordered(i.Source.Tasks.Where(t => Open(t) && CivilDay.PlannedDay(t, i.Zone.Id).Length == 0 && Row.Priority(t) <= 2), i).FirstOrDefault();
        if (task is null)
            return new WidgetCard
            {
                Id = "TaskfoldFocus", Title = "Focus", State = WidgetState.Empty, Message = "Space to focus", Hint = "Nothing due or high priority. Capture your next step.",
                Actions = [new WidgetAction("Capture task", "taskfold://add")], Url = "taskfold://add", Accent = "#7A3E9D",
            };
        var planned = CivilDay.PlannedDay(task, i.Zone.Id);
        var clock = Clock(task, i);
        var detail = planned.Length == 0 ? "Unscheduled priority · " + Priority(task)
            : string.CompareOrdinal(planned, today) < 0 ? "Overdue · " + Priority(task)
            : "Today · " + Priority(task) + (clock.Length == 0 ? "" : " · " + clock);
        return new WidgetCard
        {
            Id = "TaskfoldFocus", Title = "Focus", Message = task.StrOr("title"), Hint = detail, Footer = ProjectName(task, projects),
            Url = TaskUrl(task), Accent = "#7A3E9D",
        };
    }

    /// <summary>Planned day, then priority, then start time, then id (the Mac's order for undated and dated rows).</summary>
    static IEnumerable<JsonObject> Ordered(IEnumerable<JsonObject> rows, WidgetInputs i)
        => rows.OrderBy(t => CivilDay.PlannedDay(t, i.Zone.Id) is { Length: > 0 } d ? d : "9999", StringComparer.Ordinal)
            .ThenBy(Row.Priority).ThenBy(t => TaskPlanning.Start(t, i.Zone)?.UtcTicks ?? long.MaxValue).ThenBy(t => t.Id(), StringComparer.Ordinal);

    static WidgetCard Week(WidgetInputs i)
    {
        var open = i.Source.Tasks.Where(Open).ToList();
        var counts = Enumerable.Range(0, 7).Select(n => i.Today.AddDays(n)).Select(day => (Day: day, Count: open.Count(t => CivilDay.PlannedDay(t, i.Zone.Id) == Day(day)))).ToList();
        var max = Math.Max(1, counts.Max(c => c.Count));
        var overdue = open.Count(t => CivilDay.PlannedDay(t, i.Zone.Id) is { Length: > 0 } d && string.CompareOrdinal(d, Day(i.Today)) < 0);
        var total = counts.Sum(c => c.Count);
        return new WidgetCard
        {
            Id = "TaskfoldWeek", Title = "Next 7 days", Headline = total.ToString(CultureInfo.InvariantCulture), HeadlineCaption = "scheduled", Accent = "#0B7B73",
            Bars = counts.Select(c => new WidgetBar(Weekdays[(int)c.Day.DayOfWeek][..1], c.Count, c.Count == 0 ? 0 : Math.Max(15, 100 * c.Count / max))).ToList(),
            Footer = overdue > 0 ? $"{overdue} overdue" : "", Url = TaskfoldLink.UpcomingUrl, Total = total,
            State = total == 0 ? WidgetState.Empty : WidgetState.Ready,
        };
    }

    static WidgetCard Capture() => new()
    {
        Id = "TaskfoldCapture", Title = "Quick capture", Message = "Catch a thought", Hint = "Add a task in one tap.", Headline = "+",
        Actions = [new WidgetAction("Add task", "taskfold://add")], Url = "taskfold://add", Accent = "#2F5BD3",
    };

    static WidgetCard Deadline(WidgetInputs i)
    {
        var projects = ProjectsById(i);
        var today = i.Today;
        var last = today.AddDays(DeadlineDays - 1);
        var rows = i.Source.Tasks.Where(t => Open(t) && Row.Deadline(t) is { } d && d <= last)
            .OrderBy(t => Row.Deadline(t)!.Value).ThenBy(Row.Priority).ThenBy(t => t.Id(), StringComparer.Ordinal).ToList();
        var missed = rows.Count(t => Row.Deadline(t)!.Value < today);
        string When(JsonObject t) { var d = Row.Deadline(t)!.Value; return d == today ? "Today" : d < today ? "Missed · " + ShortDay(d) : ShortDay(d); }
        return new WidgetCard
        {
            Id = "TaskfoldDeadlines", Title = "Deadline radar", Headline = rows.Count.ToString(CultureInfo.InvariantCulture), HeadlineCaption = missed > 0 ? $"{missed} missed" : "",
            Subtitle = missed > 0 ? $"{missed} missed · next {DeadlineDays} days" : $"Hard cutoffs · next {DeadlineDays} days",
            State = rows.Count == 0 ? WidgetState.Empty : WidgetState.Ready,
            Message = rows.Count == 0 ? "Room to breathe" : "", Hint = rows.Count == 0 ? $"No missed deadlines or cutoffs in the next {DeadlineDays} days." : "",
            Items = rows.Take(MaxItems).Select(t => Item(t, i, projects, ProjectName(t, projects), When(t)) with { Tone = Row.Deadline(t)!.Value < today ? "Attention" : "Accent" }).ToList(),
            Total = rows.Count, Url = rows.Count > 0 ? TaskUrl(rows[0]) : TaskfoldLink.TodayUrl, Accent = "#C77B12",
        };
    }

    static WidgetCard SmallWindow(WidgetInputs i)
    {
        var projects = ProjectsById(i);
        var today = Day(i.Today);
        var ready = i.Source.Tasks.Where(t => Open(t) && (CivilDay.PlannedDay(t, i.Zone.Id) is { Length: 0 } || string.CompareOrdinal(CivilDay.PlannedDay(t, i.Zone.Id), today) <= 0)).ToList();
        var unknown = ready.Count(t => Row.DurationMinutes(t) is null);
        var fits = ready.Where(t => Row.DurationMinutes(t) is { } m && m <= WindowMinutes)
            .OrderBy(t => Row.Deadline(t)?.DayNumber ?? int.MaxValue)
            .ThenBy(t => CivilDay.PlannedDay(t, i.Zone.Id) is { Length: > 0 } d ? d : "9999", StringComparer.Ordinal)
            .ThenBy(Row.Priority).ThenBy(t => Row.DurationMinutes(t)!.Value).ThenBy(t => t.Id(), StringComparer.Ordinal).ToList();
        return new WidgetCard
        {
            Id = "TaskfoldSmallWindow", Title = "A small window", Subtitle = "Ready tasks · " + WindowMinutes + " min", Headline = WindowMinutes.ToString(CultureInfo.InvariantCulture), HeadlineCaption = "min",
            State = fits.Count == 0 ? WidgetState.Empty : WidgetState.Ready,
            Message = fits.Count == 0 ? "Nothing fits yet" : "",
            Hint = fits.Count == 0 ? (unknown > 0 ? $"{Plain(unknown, "task needs an estimate", "tasks need estimates")}. Add one in Taskfold." : "No known estimate fits this budget and scope.") : "",
            Items = fits.Take(MaxItems).Select(t => Item(t, i, projects, ProjectName(t, projects), Row.DurationMinutes(t) + "m")).ToList(), Total = fits.Count,
            Footer = fits.Count == 0 ? "" : $"{fits.Count} fit" + (unknown > 0 ? $" · {unknown} unestimated" : " · estimates only"),
            Url = fits.Count > 0 ? TaskUrl(fits[0]) : TaskfoldLink.TodayUrl, Accent = "#1A6FA3",
        };
    }

    // My list

    /// <summary>The projects, labels and saved filters a My list widget can follow (ids <c>project:</c>, <c>label:</c>, <c>view:</c>).</summary>
    static List<WidgetChoice> ListChoices(WidgetInputs i)
    {
        var archived = ProjectOrganization.ArchivedIds(i.Source.Projects);
        int Name(JsonObject a, JsonObject b) => TaskLists.StandardCompare(a.StrOr("name"), b.StrOr("name"));
        var choices = new List<WidgetChoice>();
        foreach (var p in i.Source.Projects.Where(p => !archived.Contains(p.Id()) && p.StrOr("name").Length > 0).OrderBy(p => p, Comparer<JsonObject>.Create(Name)))
            choices.Add(new("project:" + p.Id(), p.StrOr("name"), "Project"));
        foreach (var l in i.Source.Labels.Where(l => l.StrOr("name").Length > 0).OrderBy(l => l, Comparer<JsonObject>.Create(Name)))
            choices.Add(new("label:" + l.Id(), l.StrOr("name"), "Label"));
        foreach (var v in i.Source.SavedViews.Where(v => v.StrOr("name").Length > 0).OrderBy(v => v, Comparer<JsonObject>.Create(Name)))
            choices.Add(new("view:" + v.Id(), v.StrOr("name"), "Saved filter"));
        return choices.Take(MaxChoices).ToList();
    }

    static WidgetCard MyList(WidgetInputs i, string? choice)
    {
        var picked = ListChoices(i).FirstOrDefault(c => c.Id == choice);
        if (picked is null) return ChooseCard(WidgetKind.MyList, ListChoices(i), choice is not null);
        var id = picked.Id[(picked.Id.IndexOf(':') + 1)..];
        var scope = picked.Id.StartsWith("project:", StringComparison.Ordinal) ? TaskScope.Project(id)
            : picked.Id.StartsWith("label:", StringComparison.Ordinal) ? TaskScope.Label(id) : TaskScope.Saved(id);
        var query = Query(i, scope);
        if (scope.Kind == TaskScopeKind.Label) query.LabelName = i.Source.Labels.FirstOrDefault(l => l.Id() == id)?.StrOr("name") ?? "";
        var projects = ProjectsById(i);
        var rows = TaskLists.Matching(i.Source, query).Where(Open).ToList();
        string Detail(JsonObject t)
        {
            var parts = new List<string>();
            if (scope.Kind != TaskScopeKind.Project) parts.Add(ProjectName(t, projects));
            if (CivilDay.PlannedDay(t, i.Zone.Id) is { Length: > 0 } d && Civil.Parse(d) is { } day) parts.Add("Planned " + ShortDay(day));
            parts.Add(Priority(t));
            return string.Join(" · ", parts);
        }
        return new WidgetCard
        {
            Id = "TaskfoldMyList", Title = picked.Title, Subtitle = picked.Subtitle, Headline = rows.Count.ToString(CultureInfo.InvariantCulture),
            State = rows.Count == 0 ? WidgetState.Empty : WidgetState.Ready, Message = rows.Count == 0 ? "All clear" : "", Hint = rows.Count == 0 ? "No open tasks in this list." : "",
            Items = rows.Take(MaxItems).Select(t => Item(t, i, projects, Detail(t), Row.Deadline(t) is { } dl ? ShortDay(dl) : "")).ToList(), Total = rows.Count,
            Url = scope.Kind == TaskScopeKind.Project ? TaskfoldLink.ForProject(id) : scope.Kind == TaskScopeKind.Label ? TaskfoldLink.ForLabel(id) : TaskfoldLink.ForView(id),
            Accent = "#4338A8",
        };
    }

    static WidgetCard Capacity(WidgetInputs i)
    {
        if (i.CapacityToday is not { } c)
            return new WidgetCard
            {
                Id = "TaskfoldDayCapacity", Title = "Day capacity", Subtitle = "Today", State = WidgetState.OpenApp, Message = "Your day's plan",
                Hint = "Open Taskfold for capacity details.", Url = TaskfoldLink.TodayUrl, Accent = "#0B7B73",
            };
        var headline = c.Working == 0 ? "No workday" : Minutes(c.After) + (c.After < 0 ? " over" : "");
        var caption = c.Working == 0 ? Minutes(c.Estimated) + " task estimates" : c.After < 0 ? "over the day’s budget" : c.CalendarIncluded ? "whole day after known work" : "whole day after estimates";
        var estimate = c.Unknown == 0 ? "All planned tasks estimated" : $"{c.Unknown} unestimated";
        return new WidgetCard
        {
            Id = "TaskfoldDayCapacity", Title = "Day capacity", Subtitle = "Today", Headline = headline, HeadlineCaption = caption,
            Metrics = [new("Working", Minutes(c.Working)), new("Calendar", c.CalendarIncluded ? Minutes(c.Busy) : "—"), new("Tasks", Minutes(c.Estimated))],
            Hint = estimate + (c.Overdue == 0 ? "" : $" · {c.Overdue} overdue outside plan"),
            Footer = c.CalendarIncluded ? "Calendar busy time included" : "Calendar not included", Url = TaskfoldLink.TodayUrl, Accent = "#0B7B73",
        };
    }

    static WidgetCard Inbox(WidgetInputs i)
    {
        var projects = ProjectsById(i);
        var rows = TaskLists.Inbox(i.Source, Query(i, TaskScope.Inbox)).Where(Open).ToList();
        var priorities = rows.Count(t => Row.Priority(t) <= 2);
        var undated = rows.Count(t => CivilDay.PlannedDay(t, i.Zone.Id).Length == 0);
        var batch = Math.Min(5, rows.Count);
        return new WidgetCard
        {
            Id = "TaskfoldInboxReset", Title = "Inbox reset", Headline = rows.Count == 0 ? "Clear" : rows.Count.ToString(CultureInfo.InvariantCulture),
            HeadlineCaption = rows.Count == 0 ? "Room for a fresh thought" : "open in Inbox",
            State = rows.Count == 0 ? WidgetState.Empty : WidgetState.Ready,
            Items = rows.Take(3).Select(t => Item(t, i, projects, Priority(t))).ToList(), Total = rows.Count,
            Hint = rows.Count == 0 ? "" : $"{priorities} priorities · {undated} without dates",
            Footer = rows.Count == 0 ? "Open Inbox" : batch < rows.Count ? $"Review {batch} of {rows.Count}" : $"Review all {rows.Count}",
            Actions = [new WidgetAction(rows.Count == 0 ? "Open Inbox" : "Review", TaskfoldLink.InboxUrl)], Url = TaskfoldLink.InboxUrl, Accent = "#4338A8",
        };
    }

    // Pinned note

    static List<WidgetChoice> NoteChoices(WidgetInputs i)
        => PinnedNotes.Payload(i.Source.Tasks, i.Source.ViewOrders, i.Source.UserId)
            .Select(n => new WidgetChoice(n.StrOr("taskID"), n.StrOr("title").Length == 0 ? "Your pinned note" : n.StrOr("title"), n.Bool("completed") ? "Completed task notes" : "Task notes"))
            .OrderBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase).Take(MaxChoices).ToList();

    static WidgetCard PinnedNote(WidgetInputs i, string? choice)
    {
        var choices = NoteChoices(i);
        var note = PinnedNotes.Payload(i.Source.Tasks, i.Source.ViewOrders, i.Source.UserId).FirstOrDefault(n => n.StrOr("taskID") == choice);
        if (note is null || !choices.Any(c => c.Id == choice)) return ChooseCard(WidgetKind.PinnedNote, choices, choice is not null);
        var title = note.StrOr("title");
        var text = note.StrOr("text").Trim();
        return new WidgetCard
        {
            Id = "TaskfoldPinnedNote", Title = "Pinned note", Subtitle = note.Bool("completed") ? "Completed task notes" : "Task notes",
            Message = text.Length > 0 ? text : note.Bool("truncated") ? "Open Taskfold to read the full note." : "Add note text in task details.",
            Hint = title.Length == 0 ? "Your pinned note" : title, Footer = "Read full note", Url = TaskfoldLink.ForTask(choice!), Accent = "#7A3E9D",
            State = text.Length > 0 ? WidgetState.Ready : WidgetState.Empty,
        };
    }

    // Focus session

    static WidgetCard FocusSession(WidgetInputs i)
    {
        const string accent = "#C8102E";
        var idle = new WidgetCard
        {
            Id = "TaskfoldFocusSession", Title = "Focus session", State = WidgetState.Empty, Message = "No focus session", Hint = "Start one from a task to keep its timer close.",
            Actions = [new WidgetAction("Start a session", TaskfoldLink.FocusUrl)], Url = TaskfoldLink.FocusUrl, Accent = accent,
        };
        if (i.Focus is not { Status: not FocusStatus.Stopped } session || session.Finished(i.Now)) return idle;
        var task = i.Source.Tasks.FirstOrDefault(t => string.Equals(t.Id(), session.TaskId, StringComparison.OrdinalIgnoreCase));
        var remaining = (int)Math.Ceiling(session.Remaining(i.Now) / 60.0);
        var running = session.Status == FocusStatus.Running && session.EndDate is not null;
        var ends = running ? TimeZoneInfo.ConvertTime(session.EndDate!.Value, i.Zone).ToString("HH:mm", CultureInfo.InvariantCulture) : "";
        return new WidgetCard
        {
            Id = "TaskfoldFocusSession", Title = "Focus session", Subtitle = running ? "Running" : "Paused",
            Headline = running ? ends : Minutes(remaining), HeadlineCaption = running ? "ends at" : "left",
            Message = task?.StrOr("title") ?? "Focus session", Hint = running ? Minutes(remaining) + " left" : "Open Taskfold to resume",
            Url = task is null ? TaskfoldLink.FocusUrl : TaskUrl(task), Accent = accent,
            ExpiresAt = running ? session.EndDate : null,
            Expired = running ? idle with { Message = "Session finished", Hint = "Open Taskfold to start another or take a break." } : null,
        };
    }

    // Project pulse

    static List<WidgetChoice> ProjectChoices(WidgetInputs i)
    {
        var archived = ProjectOrganization.ArchivedIds(i.Source.Projects);
        return i.Source.Projects.Where(p => !archived.Contains(p.Id()) && p.StrOr("name").Length > 0)
            .OrderBy(p => p.StrOr("name"), StringComparer.CurrentCultureIgnoreCase).Take(MaxChoices)
            .Select(p => new WidgetChoice(p.Id(), p.StrOr("name"), "Project")).ToList();
    }

    static WidgetCard ProjectPulse(WidgetInputs i, string? choice)
    {
        var choices = ProjectChoices(i);
        var project = i.Source.Projects.FirstOrDefault(p => p.Id() == choice);
        if (project is null || !choices.Any(c => c.Id == choice)) return ChooseCard(WidgetKind.ProjectPulse, choices, choice is not null);
        var tasks = i.Source.Tasks.Where(t => t.StrOr("project_id") == choice && Row.MayComplete(t) && t.StrOr("parent_id").Length == 0).ToList();
        var done = tasks.Count(Row.Completed);
        var open = tasks.Where(t => !Row.Completed(t)).ToList();
        var percent = tasks.Count == 0 ? 0 : (int)Math.Round(100.0 * done / tasks.Count);
        var today = Day(i.Today);
        var overdue = open.Where(t => CivilDay.PlannedDay(t, i.Zone.Id) is { Length: > 0 } d && string.CompareOrdinal(d, today) < 0).ToList();
        var week = Enumerable.Range(0, 7).Select(n => i.Today.AddDays(n - 6)).Select(day => (Day: day, Count: tasks.Count(t => Row.Completed(t)
            && Wire.ParseInstant(t.Str("completed_at")) is { } at && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, i.Zone).DateTime) == day))).ToList();
        var max = Math.Max(1, week.Max(w => w.Count));
        var projects = ProjectsById(i);
        var attention = overdue.Concat(open.Where(t => !overdue.Contains(t) && Row.Priority(t) <= 2)).Take(3)
            .Select(t => Item(t, i, projects, overdue.Contains(t) ? "Overdue · " + Priority(t) : Priority(t))).ToList();
        return new WidgetCard
        {
            Id = "TaskfoldProjectPulse", Title = project.StrOr("name"), Subtitle = "Project", Headline = percent + "%", HeadlineCaption = "complete",
            Metrics = [new("Open", open.Count.ToString(CultureInfo.InvariantCulture)), new("Done", done.ToString(CultureInfo.InvariantCulture)), new("Overdue", overdue.Count.ToString(CultureInfo.InvariantCulture))],
            Bars = week.Select(w => new WidgetBar(Weekdays[(int)w.Day.DayOfWeek][..1], w.Count, w.Count == 0 ? 0 : Math.Max(15, 100 * w.Count / max))).ToList(),
            Items = attention, Total = attention.Count, Hint = tasks.Count == 0 ? "No tasks yet" : $"{done} of {tasks.Count} done",
            Footer = week.Sum(w => w.Count) is var recent and > 0 ? $"{recent} finished in the last 7 days" : "", Url = TaskfoldLink.ForProject(choice!),
            Accent = HexOf(ProjectPalette.Hue(project.Str("color"), project.Id()).Pair.Light),
            State = tasks.Count == 0 ? WidgetState.Empty : WidgetState.Ready,
        };
    }

    // ---- Choices -------------------------------------------------------------------------------------------------

    /// <summary>What a choosable widget can be pointed at (empty for the nine widgets that have one card).</summary>
    public static IReadOnlyList<WidgetChoice> Choices(WidgetKind kind, WidgetInputs inputs) => kind switch
    {
        WidgetKind.MyList => ListChoices(inputs),
        WidgetKind.PinnedNote => NoteChoices(inputs),
        WidgetKind.ProjectPulse => ProjectChoices(inputs),
        _ => [],
    };

    // ---- Privacy -------------------------------------------------------------------------------------------------

    /// <summary>The card with task and note names left out ("Hide task names in widgets").</summary>
    static WidgetCard Redacted(WidgetCard card) => card.State == WidgetState.Choose ? card with { Choices = card.Choices.Select(c => c with { Title = "Private" }).ToList() } : card with
    {
        Items = card.Items.Select(t => t with { Title = "Private task", Detail = "" }).ToList(),
        Message = card.Id switch
        {
            "TaskfoldFocus" => "Private task",
            "TaskfoldFocusSession" => card.Message is "No focus session" or "Session finished" ? card.Message : "Private task",
            "TaskfoldPinnedNote" => "Note is private",
            _ => card.Message,
        },
        Hint = card.Id is "TaskfoldPinnedNote" or "TaskfoldFocus" ? "Open Taskfold to read it." : card.Hint,
        Title = card.Id is "TaskfoldMyList" or "TaskfoldProjectPulse" ? "Private list" : card.Title,
        Subtitle = card.Id == "TaskfoldFocusSession" && card.Message is not ("No focus session" or "Session finished") ? "" : card.Subtitle,
        Footer = card.Id == "TaskfoldFocus" ? "" : card.Footer,
        Url = card.Id == "TaskfoldPinnedNote" ? TaskfoldLink.TodayUrl : card.Url,
    };
}
