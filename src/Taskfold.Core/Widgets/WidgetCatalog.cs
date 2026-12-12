namespace Taskfold.Core;

/// <summary>The twelve widget kinds of the Mac app (TaskfoldWidgets.swift), in the order its widget bundle lists them.</summary>
public enum WidgetKind
{
    Today, Focus, Week, Capture, Deadline, SmallWindow, MyList, DayCapacity, InboxReset, PinnedNote, FocusSession, ProjectPulse,
}

/// <summary>The three sizes of the Windows widgets board.</summary>
public enum WidgetSize { Small, Medium, Large }

/// <summary>
/// One widget definition: the id is the Mac's widget kind (so the two apps name the same widget the same way) and is also the
/// <c>Definition Id</c> in the package manifest. <see cref="NeedsChoice"/> widgets show one thing the person picks
/// (a list, a note, a project); the others have a single card.
/// </summary>
public sealed record WidgetDefinition(WidgetKind Kind, string Id, string Title, string Description, bool NeedsChoice, IReadOnlyList<WidgetSize> Sizes);

/// <summary>What the widget provider offers: names and descriptions are the Mac's, the sizes are the sizes the Mac supports.</summary>
public static class WidgetCatalog
{
    const WidgetSize S = WidgetSize.Small, M = WidgetSize.Medium, L = WidgetSize.Large;

    /// <summary>Every widget, in the Mac's bundle order.</summary>
    public static readonly IReadOnlyList<WidgetDefinition> All =
    [
        new(WidgetKind.Today, "TaskfoldToday", "Today", "Today's scheduled tasks, overdue first.", false, [S, M, L]),
        new(WidgetKind.Focus, "TaskfoldFocus", "Focus", "One next action: outstanding scheduled work, then unscheduled priorities.", false, [S, M]),
        new(WidgetKind.Week, "TaskfoldWeek", "Week ahead", "See scheduled task counts for the next seven days. Tap to review your week.", false, [M]),
        new(WidgetKind.Capture, "TaskfoldCapture", "Quick capture", "Capture a thought in Inbox without assigning a date.", false, [S]),
        new(WidgetKind.Deadline, "TaskfoldDeadlines", "Deadline radar", "Missed and approaching hard cutoffs, independent of the work plan.", false, [S, M]),
        new(WidgetKind.SmallWindow, "TaskfoldSmallWindow", "A small window", "Pick a task with a known estimate that fits 10, 25 or 45 minutes.", false, [S, M]),
        new(WidgetKind.MyList, "TaskfoldMyList", "My list", "Your chosen project's, label's or saved filter's open tasks.", true, [S, M, L]),
        new(WidgetKind.DayCapacity, "TaskfoldDayCapacity", "Day capacity", "Your whole-day budget after task estimates and known calendar busy time, with missing estimates made clear.", false, [S, M]),
        new(WidgetKind.InboxReset, "TaskfoldInboxReset", "Inbox reset", "See what is still in Inbox and review a few tasks at a time. Move, edit, finish or keep each one.", false, [S, M]),
        new(WidgetKind.PinnedNote, "TaskfoldPinnedNote", "Pinned note", "Keep instructions, a checklist, or an idea within reach. Tap to read the full note.", true, [S, M, L]),
        new(WidgetKind.FocusSession, "TaskfoldFocusSession", "Focus session", "Keep one task's timer close. See when the session ends and reopen it to pause, resume or start again.", false, [S, M]),
        new(WidgetKind.ProjectPulse, "TaskfoldProjectPulse", "Project pulse", "Current project progress, recent completions and the work needing attention. Choose a project.", true, [S, M, L]),
    ];

    /// <summary>Settings key of "Hide task names in widgets" (off by default, like the Mac's per-widget privacy options).</summary>
    public const string HideTitlesSetting = "widgetsHideTitles";
    /// <summary>The folder (under the data root) and file the app publishes the cards to and the provider reads.</summary>
    public const string SnapshotFolder = "Widgets", SnapshotFile = "snapshot.json";

    /// <summary>The definition of a kind.</summary>
    public static WidgetDefinition Get(WidgetKind kind) => All.First(d => d.Kind == kind);

    /// <summary>The definition with this id, or null.</summary>
    public static WidgetDefinition? FromId(string? id) => All.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
}
