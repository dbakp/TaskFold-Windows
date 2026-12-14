using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentIcons.Common;
using Taskfold.Core;

namespace Taskfold.App.Models;

public enum SectionKind { Scope, Calendar, Someday, Habits, Assigned, Mentions }

/// <summary>What the content pane shows: a task list scope or one of the special sections.</summary>
public sealed record ShellSection(SectionKind Kind, TaskScope? Scope = null)
{
    public static ShellSection Of(TaskScope scope) => new(SectionKind.Scope, scope);
    public string Key => Kind == SectionKind.Scope ? Scope!.PreferenceKey : Kind.ToString().ToLowerInvariant();

    public static ShellSection? FromKey(string? key) => key switch
    {
        null or "" => null,
        "calendar" => new(SectionKind.Calendar), "someday" => new(SectionKind.Someday), "habits" => new(SectionKind.Habits),
        "assigned" => new(SectionKind.Assigned), "mentions" => new(SectionKind.Mentions),
        _ => TaskScope.FromPreferenceKey(key) is { } s ? Of(s) : null,
    };
}

public enum SidebarRowKind { Item, Header }

/// <summary>One line of the sidebar: a destination or a collapsible group header.</summary>
public sealed partial class SidebarRow : ObservableObject
{
    public SidebarRowKind Kind { get; init; }
    public string Title { get; init; } = "";
    public Symbol? Symbol { get; init; }
    public IBrush? Pebble { get; init; }
    public double Indent { get; init; }
    public ShellSection? Section { get; init; }
    public string HeaderKey { get; init; } = "";
    public string Count { get; init; } = "";
    public string Overdue { get; init; } = "";
    /// <summary>A small progress pill ("2 of 6", the starter project) shown in place of the count; empty for none.</summary>
    public string Pill { get; init; } = "";
    public bool CanAdd { get; init; }
    public string RecordId { get; init; } = "";
    /// <summary>Which hand-ordered sidebar list the row belongs to ("favorites", "projects" or "filters"); empty for the rest. Dragging a row reorders it inside its group.</summary>
    public string Group { get; init; } = "";

    [ObservableProperty] bool _isSelected;
    [ObservableProperty] bool _isExpanded = true;
    /// <summary>True while the sidebar is the compact icon rail: headers shrink to a hairline.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsHeader), nameof(ShowsRule))] bool _inRail;
    public bool ShowsHeader => IsHeader && !InRail;
    public bool ShowsRule => IsHeader && InRail;

    public bool IsItem => Kind == SidebarRowKind.Item;
    public bool IsHeader => Kind == SidebarRowKind.Header;
    public bool HasSymbol => Symbol is not null;
    public Symbol SymbolOrDefault => Symbol ?? FluentIcons.Common.Symbol.Circle;
    public bool HasPebble => Pebble is not null;
    public bool HasCount => Count.Length > 0;
    public bool HasPill => Pill.Length > 0;
    public bool HasOverdue => Overdue.Length > 0;
    /// <summary>Items with an overdue count show their one number in a filled badge, so the warning is a shape and not only a colour.</summary>
    public bool ShowsPlainCount => HasCount && !HasOverdue;
    public bool ShowsOverdueBadge => HasCount && HasOverdue;
    /// <summary>Tooltip of the count: "2 overdue, 5 today" on Today, empty for the rest.</summary>
    public string CountTip { get; init; } = "";
    /// <summary>Name for assistive technology: the title with what the count means.</summary>
    public string AutomationName => CountTip.Length > 0 ? Title + ", " + CountTip : HasCount ? Title + ", " + Count : HasPill ? Title + ", " + Pill : Title;
    /// <summary>The hash of a label is a heavy glyph; it is drawn a size smaller so it weighs the same as the other 16 px icons.</summary>
    public double IconSize => Symbol == FluentIcons.Common.Symbol.NumberSymbol ? 14 : 16;
    public Avalonia.Thickness Inset => new(Indent, 0, 0, 0);
}

/// <summary>Base of the flat list the content pane shows (headers and tasks interleaved).</summary>
public abstract class ListRow : ObservableObject { }

public sealed partial class HeaderRow : ListRow
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Count { get; init; } = "";
    public bool IsOverdue { get; init; }
    public bool IsFirst { get; init; }
    /// <summary>Capture defaults for "New task" under this header (a day, a section…).</summary>
    public string? Day { get; init; }
    public string? SectionId { get; init; }
    /// <summary>Upcoming day headers carry a "+" that opens capture for the day; <see cref="AddLabel"/> is its tooltip and accessible name.</summary>
    public bool ShowsAdd { get; init; }
    public string AddLabel { get; init; } = "";
    /// <summary>The order key tasks dropped on this header land under (a day, a project section, "planning:evening"…); empty when the group takes no drops.</summary>
    public string DropKey { get; init; } = "";
    public Avalonia.Thickness Margin => IsQuiet ? new(0, 0, 0, 0) : new(0, IsFirst ? 4 : 16, 0, 4);

    /// <summary>Upcoming only: a run of empty days folded into one quiet line ("Mon 23 – Fri 27 · nothing planned"); it has no title, count or "+".</summary>
    public bool IsQuiet { get; init; }
    public string QuietText { get; init; } = "";
    public bool IsNormal => !IsQuiet;
    /// <summary>The group is folded away (a chevron then shows; on an open group it is left out, as on the Mac).</summary>
    public bool IsCollapsed { get; init; }
    public Symbol Chevron => IsCollapsed ? Symbol.ChevronRight : Symbol.ChevronDown;
    /// <summary>The Overdue group offers "Reschedule", which opens Smart reschedule.</summary>
    public bool ShowsReschedule { get; init; }
    /// <summary>A project section header: "Add section" shows beside its "+" while the pointer or focus is on the header.</summary>
    public bool IsProjectSection { get; init; }
    public bool ShowsShortRule => !IsProjectSection;
    /// <summary>An Upcoming day's inline ring, drawn only on days with estimates.</summary>
    public IReadOnlyList<Taskfold.App.Controls.RingSegment>? RingSegments { get; init; }
    public double RingCapacity { get; init; }
    public bool ShowsRing => RingSegments is { Count: > 0 };
    /// <summary>"3h of 6h" (lead, then rest) beside an Upcoming day; the lead turns crimson when the day is over its time.</summary>
    public string FigureLead { get; init; } = "";
    public string FigureRest { get; init; } = "";
    public bool FigureAlert { get; init; }
    public bool HasFigure => FigureLead.Length + FigureRest.Length > 0;
    /// <summary>Name for assistive technology: the title with its load ("Saturday 21 Nov, day off").</summary>
    public string AutomationName { get => _automationName.Length > 0 ? _automationName : Title + (Count.Length > 0 ? ", " + Count : ""); init => _automationName = value; }
    readonly string _automationName = "";
    /// <summary>A day marked "Day off" in the planner's working hours.</summary>
    public bool DayOff { get; init; }
}

public sealed partial class TaskLine : ListRow
{
    public JsonObject Record { get; init; } = new();
    public string Id => Record.Id();
    public string Title { get; init; } = "";
    public string Note { get; init; } = "";
    public int Priority { get; init; } = 4;
    public bool Completed { get; init; }
    public bool IsHeading { get; init; }
    public IBrush? Pebble { get; init; }
    /// <summary>The done disc of the ring: the project colour (the Mac's doneColor), the Inbox colour without a project.</summary>
    public IBrush DoneBrush => Pebble ?? ShellModel.ProjectBrush(null);
    public string Labels { get; init; } = "";
    public string Due { get; init; } = "";
    public IBrush? DueBrush { get; init; }
    public string Time { get; init; } = "";
    public string Estimate { get; init; } = "";
    public string Progress { get; init; } = "";
    public string Deadline { get; init; } = "";
    public string ProjectName { get; init; } = "";
    /// <summary>Who a shared task is assigned to ("You" for the signed-in person); empty when unassigned or the project is private.</summary>
    public string Assignee { get; init; } = "";
    public bool IsRecurring { get; init; }
    public bool HasReminder { get; init; }
    /// <summary>How near the date is (overdue, today, tomorrow, this week, later): the row's date takes its colour from it.</summary>
    public DueRole Role { get; init; } = DueRole.Later;
    public bool IsDueToday => Role == DueRole.Today;
    public bool IsDueTomorrow => Role == DueRole.Tomorrow;
    public bool IsDueThisWeek => Role == DueRole.ThisWeek;
    public bool IsDueLater => Role == DueRole.Later;
    public int CommentCount { get; init; }
    public int AttachmentCount { get; init; }
    public bool HasComments => CommentCount > 0;
    public bool HasAttachments => AttachmentCount > 0;
    public string CommentsTip => TaskIndicators.CommentsText(CommentCount);
    public string AttachmentsTip => TaskIndicators.AttachmentsText(AttachmentCount);
    /// <summary>"Blocked by Book venue" or "Waiting on legal"; empty when nothing holds the task up. A lock for blocked work, an hourglass for waiting only.</summary>
    public string BlockedTip { get; init; } = "";
    public bool BlockedIsWaiting { get; init; }
    public bool HasBlocked => BlockedTip.Length > 0;
    public Symbol BlockedSymbol => BlockedIsWaiting ? Symbol.HourglassHalf : Symbol.LockClosed;
    /// <summary>"↳ Parent" for a subtask shown outside its parent (Today, Upcoming, a search…); empty otherwise.</summary>
    public string ParentLine { get; init; } = "";
    public bool HasParentLine => ParentLine.Length > 0;
    /// <summary>Compact density (Settings ▸ Appearance): tighter rows.</summary>
    public bool Compact { get; init; }
    public Avalonia.Thickness TextMargin => Compact ? new(0, 4, 0, 4) : new(0, 7, 0, 7);
    public Avalonia.Thickness RingMargin => Compact ? new(0, 6, 0, 0) : new(0, 9, 0, 0);
    public Avalonia.Thickness ChevronMargin => Compact ? new(2, 7, 0, 0) : new(2, 10, 0, 0);
    public Avalonia.Thickness TrailingMargin => Compact ? new(0, 6, 0, 0) : new(0, 9, 0, 0);
    public Avalonia.Thickness ActionMargin => Compact ? new(0, 1, 0, 0) : new(0, 4, 0, 0);
    /// <summary>The time and date share one button that opens the date popover.</summary>
    public bool HasDateButton => HasDue || HasTime;
    public string DateButtonName => "Change date, " + (HasDue ? DueAutomation : "") + (HasDue && HasTime ? ", " : "") + Time;
    /// <summary>An empty title reads "Untitled task", muted.</summary>
    public bool Untitled => Title.Trim().Length == 0;
    public string DisplayTitle => Untitled ? "Untitled task" : Title;
    public bool HasChildren { get; init; }
    public int Depth { get; init; }
    public string HeaderId { get; init; } = "";
    /// <summary>Key of the manual order this row belongs to (empty when the list is not hand-ordered).</summary>
    public string OrderKey { get; init; } = "";
    /// <summary>Key of the list this row sits in for drag and drop, whatever the sort (empty when the list takes no drops).</summary>
    public string DropKey { get; init; } = "";
    public string ParentId => Record.Str("parent_id") ?? "";

    [ObservableProperty] bool _isExpanded;

    public bool HasNote => Note.Length > 0;
    public bool HasLabels => Labels.Length > 0;
    public bool HasDue => Due.Length > 0;
    public bool HasTime => Time.Length > 0;
    /// <summary>The due date is past: the row says so with a glyph and its accessible name, not only with the red.</summary>
    public bool DueOverdue { get; init; }
    public string DueAutomation => DueOverdue ? "Overdue, " + Due : Due;
    public bool HasEstimate => Estimate.Length > 0;
    public bool HasProgress => Progress.Length > 0;
    public bool HasDeadline => Deadline.Length > 0;
    public bool HasPebble => Pebble is not null;
    public bool HasProjectName => ProjectName.Length > 0;
    public bool IsTask => !IsHeading;
    public Symbol Chevron => IsExpanded ? Symbol.ChevronDown : Symbol.ChevronRight;
    public bool HasAssignee => Assignee.Length > 0;
    /// <summary>"Added by Claude" while an AI agent's change to this task is recent (Settings ▸ Agents sets how long); empty otherwise.</summary>
    public string AddedBy { get; init; } = "";
    public bool HasAddedBy => AddedBy.Length > 0;
    public bool HasMeta => HasAssignee || HasProjectName || HasDeadline || HasProgress || HasLabels || HasAddedBy;
    public double TitleOpacity => Completed ? 0.45 : Untitled ? 0.6 : 1;
    public Avalonia.Thickness Inset => new(Depth * 24, 0, 0, 0);
    public TextDecorationCollection? TitleDecorations => Completed ? TextDecorations.Strikethrough : null;
    public FontWeight TitleWeight => IsHeading ? FontWeight.SemiBold : FontWeight.Normal;
}

/// <summary>The trailing "New task" line.</summary>
public sealed class AddRow : ListRow { public string Text { get; init; } = "New task"; }

/// <summary>Someday's "Review Someday" card (Review, Not now, Done reviewing); <see cref="Reviewing"/> is the state after "Review".</summary>
public sealed class ReviewRow : ListRow
{
    public string Message { get; init; } = "";
    public bool Reviewing { get; init; }
    public bool NotReviewing => !Reviewing;
}

/// <summary>Shown when a list has nothing in it.</summary>
public sealed class EmptyRow : ListRow
{
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    /// <summary>The next step the state offers ("Plan tomorrow", "Add task"); empty for none. <see cref="PrimaryTomorrow"/> aims it at tomorrow.</summary>
    public string Primary { get; init; } = "";
    public bool PrimaryTomorrow { get; init; }
    public string Secondary { get; init; } = "";
    /// <summary>The "Filter unavailable" state of a saved filter that cannot be evaluated: <see cref="Primary"/> opens the filter editor.</summary>
    public bool IsError { get; init; }
    public bool PrimaryEditsFilter { get; init; }
    /// <summary>A second, quieter line under <see cref="Detail"/>.</summary>
    public string Note { get; init; } = "";
    public bool HasNote => Note.Length > 0;
    public bool HasPrimary => Primary.Length > 0;
    public bool HasSecondary => Secondary.Length > 0;
}
