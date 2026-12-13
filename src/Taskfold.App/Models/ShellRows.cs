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
    public Avalonia.Thickness Margin => new(0, IsFirst ? 4 : 16, 0, 4);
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
    public bool HasMeta => HasAssignee || HasProjectName || HasDeadline || HasProgress || HasEstimate || HasLabels || HasAddedBy;
    public double TitleOpacity => Completed ? 0.45 : 1;
    public Avalonia.Thickness Inset => new(Depth * 24, 0, 0, 0);
    public TextDecorationCollection? TitleDecorations => Completed ? TextDecorations.Strikethrough : null;
    public FontWeight TitleWeight => IsHeading ? FontWeight.SemiBold : FontWeight.Normal;
}

/// <summary>The trailing "New task" line.</summary>
public sealed class AddRow : ListRow { }

/// <summary>Shown when a list has nothing in it.</summary>
public sealed class EmptyRow : ListRow
{
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    /// <summary>The next step the state offers ("Plan tomorrow", "Add task"); empty for none. <see cref="PrimaryTomorrow"/> aims it at tomorrow.</summary>
    public string Primary { get; init; } = "";
    public bool PrimaryTomorrow { get; init; }
    public string Secondary { get; init; } = "";
    public bool HasPrimary => Primary.Length > 0;
    public bool HasSecondary => Secondary.Length > 0;
}
