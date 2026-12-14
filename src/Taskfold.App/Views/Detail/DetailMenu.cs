using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;

namespace Taskfold.App.Views.Detail;

/// <summary>Seams the workspace sets so the editor can reach the list it sits next to (kept here so no shared file needs a new member).</summary>
public static class DetailHooks
{
    /// <summary>Ids of the rows in the list, in the order they are shown.</summary>
    public static Func<IReadOnlyList<string>>? VisibleTaskIds { get; set; }
    /// <summary>Closes the task popover (the editor moves to its own window).</summary>
    public static Action? CloseInspector { get; set; }
    /// <summary>Id of the task the popover shows, or null.</summary>
    public static Func<string?>? OpenTaskId { get; set; }
    /// <summary>Opens the popover of the selected task with the title focused (Ctrl+E, the Details button).</summary>
    public static Action? ShowDetails { get; set; }
    /// <summary>Opens the expanded task view (the large centred editor over a scrim) for a task; the flag says whether the title takes the keyboard (false when the mouse opened it).</summary>
    public static Action<string, bool>? ExpandTask { get; set; }
    /// <summary>Opens the expanded view for the task the popover shows, else the selected task (Ctrl+Shift+Enter).</summary>
    public static Action? ExpandCurrent { get; set; }
    /// <summary>Closes the expanded view, saving it.</summary>
    public static Action? CloseExpanded { get; set; }
    /// <summary>Whether the expanded view is showing.</summary>
    public static Func<bool>? ExpandedIsOpen { get; set; }
}

/// <summary>The editor's "⋯" menu (Swift <c>TaskInspector.moreMenu</c>), header buttons and the commands behind the Task menu.</summary>
public sealed partial class TaskDetailView
{
    readonly SymbolIcon _headingIcon = new() { Symbol = Symbol.TextFont, FontSize = 16, IsVisible = false, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 3, 0, 0) };
    readonly TextBlock _kindStatus = K.Text("Heading · stays open", "meta", "TextSecondary");
    readonly Button _more = new();
    readonly MenuFlyout _menu = new() { Placement = PlacementMode.BottomEdgeAlignedRight };
    long? _menuClosedTick; // null until the menu has closed once (long.MinValue overflowed the gap and swallowed every real click)
    bool _menuToggleOff;
    readonly Button _detach = K.IconBtn(Symbol.WindowNew, "Open in a window (Ctrl+O)", () => { });
    readonly Button _expand = K.IconBtn(Symbol.FullScreenMaximize, "Expand (Ctrl+Shift+Enter)", () => { });
    readonly StackPanel _importReview = new() { Spacing = 4 };

    /// <summary>True when this editor lives in its own window (no next/previous, no detach).</summary>
    public bool IsDetached
    {
        get => _isDetached;
        set { _isDetached = value; _close.IsVisible = value; _detach.IsVisible = !value && !_expanded; }
    }
    bool _isDetached;
    readonly Button _close = K.IconBtn(Symbol.Dismiss, "Close (Esc)", () => { });
    internal Button CloseButton => _close;

    Control BuildHeaderButtons()
    {
        _more.Content = new SymbolIcon { Symbol = Symbol.MoreHorizontal, FontSize = 16 };
        _more.Classes.Add("ghost"); _more.Padding = new Thickness(6);
        ToolTip.SetTip(_more, "More actions");
        Avalonia.Automation.AutomationProperties.SetName(_more, "More actions");
        // The menu is filled and shown by hand, never through Button.Flyout: a MenuFlyout whose items are added in its Opening event is shown with an empty
        // (so invisible) presenter, and Button.Flyout opens it before any handler of ours could fill it.
        _menu.Closed += (_, _) => _menuClosedTick = Environment.TickCount64;
        // Pressing the button while the menu is open: the light dismiss closes it on the press, so the click that follows must not open it again.
        _more.AddHandler(PointerPressedEvent, (_, _) => _menuToggleOff = _menu.IsOpen || _menuClosedTick is { } closed && Environment.TickCount64 - closed < 250, RoutingStrategies.Tunnel, handledEventsToo: true);
        _more.Click += (_, _) => ToggleMenu();
        _detach.Click += (_, _) => Detach();
        // A mouse click on the button must not drop a caret in the title; Enter or Space on it (the keyboard) does.
        var expandByMouse = false;
        _expand.AddHandler(PointerPressedEvent, (_, _) => expandByMouse = true, RoutingStrategies.Tunnel, handledEventsToo: true);
        _expand.Click += (_, _) =>
        {
            var byMouse = expandByMouse; expandByMouse = false;
            if (_expanded) DetailHooks.CloseExpanded?.Invoke(); else { Flush(); DetailHooks.ExpandTask?.Invoke(_id, !byMouse); }
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Spacing = 2 };
        _close.IsVisible = false;
        Avalonia.Automation.AutomationProperties.SetName(_close, "Close task window");
        _close.Click += (_, _) => { Flush(); (TopLevel.GetTopLevel(this) as Window)?.Close(); };
        row.Children.Add(_expand); row.Children.Add(_detach); row.Children.Add(_more); row.Children.Add(_close);
        return row;
    }

    /// <summary>Opens the "..." menu with its items filled in (closes it when it is open).</summary>
    internal void ToggleMenu()
    {
        if (_menu.IsOpen) { _menu.Hide(); return; }
        if (_menuToggleOff) { _menuToggleOff = false; return; }
        FillMenu(_menu);
        if (_menu.Items.Count > 0) _menu.ShowAt(_more);
    }

    /// <summary>Whether the "..." menu is showing (self test).</summary>
    internal bool MenuIsOpen => _menu.IsOpen;

    internal int MenuItemCount => _menu.Items.Count;

    /// <summary>The "..." button (self test).</summary>
    internal Button MoreButton => _more;

    /// <summary>The expand button opens the large view; inside that view the same place closes it.</summary>
    void RefreshExpandButton()
    {
        _expand.Content = new SymbolIcon { Symbol = _expanded ? Symbol.Dismiss : Symbol.FullScreenMaximize, FontSize = 16 };
        var tip = _expanded ? "Close (Esc)" : "Expand (Ctrl+Shift+Enter)";
        ToolTip.SetTip(_expand, tip);
        Avalonia.Automation.AutomationProperties.SetName(_expand, _expanded ? "Close expanded task" : "Expand task");
        _detach.IsVisible = !IsDetached && !_expanded;
    }

    internal Button ExpandButton => _expand;
    internal Button DetachButton => _detach;

    // ---- Menu ----

    /// <summary>The items of the menu for the task as it is now (also read by the self test).</summary>
    internal List<string> MenuTitles()
    {
        var flyout = _menu;
        FillMenu(flyout);
        var titles = new List<string>();
        foreach (var item in flyout.Items) if (item is MenuItem m) { titles.Add(m.Header?.ToString() ?? ""); if (m.ItemsSource is null) foreach (var sub in m.Items.OfType<MenuItem>()) titles.Add("  " + sub.Header); }
        return titles;
    }

    internal MenuItem? FindMenuItem(string header)
    {
        var flyout = _menu;
        FillMenu(flyout);
        return Flatten(flyout.Items).FirstOrDefault(i => i.Header?.ToString() == header);
    }

    static IEnumerable<MenuItem> Flatten(IEnumerable<object?> items)
    {
        foreach (var item in items.OfType<MenuItem>()) { yield return item; foreach (var sub in Flatten(item.Items.Cast<object?>())) yield return sub; }
    }

    void FillMenu(MenuFlyout flyout)
    {
        flyout.Items.Clear();
        _team = null;
        var task = Task;
        if (task is null) return;
        MenuItem Item(string header, Symbol symbol, Action run, bool enabled = true, bool check = false)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, Icon = check ? new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 14 } : new SymbolIcon { Symbol = symbol, FontSize = 14 } };
            item.Click += (_, _) => run();
            return item;
        }
        var heading = Row.Kind(task) == TaskKind.Heading;
        var unsupported = Row.Kind(task) == TaskKind.Unsupported;

        flyout.Items.Add(Item("Format notes…", Symbol.TextFont, () => _ = FormatNotes()));
        flyout.Items.Add(new Separator());
        // Task type picker (the Mac's inline "Task or Heading" picker).
        flyout.Items.Add(Item("Task", Symbol.Checkmark, () => SetKind(false), !unsupported, check: !heading && !unsupported));
        flyout.Items.Add(Item("Heading", Symbol.TextFont, () => SetKind(true), !unsupported, check: heading));
        if (!SharedTask && !Team.IsTeam)
            flyout.Items.Add(Item(PinnedNotes.Contains(_id, Host.Rows("view_orders"), Host.UserId) ? "Unpin note" : "Pin note", Symbol.Pin, TogglePin));
        flyout.Items.Add(new Separator());
        flyout.Items.Add(Item("Indent", Symbol.TextIndentIncrease, () => _ = IndentAsync(), CanIndent(task)));
        flyout.Items.Add(Item("Outdent", Symbol.TextIndentDecrease, () => _ = OutdentAsync(), CanOutdent()));
        if (CanOutdent()) flyout.Items.Add(Item("Make it a task", Symbol.ArrowUpRight, () => _ = MakeTaskAsync()));
        flyout.Items.Add(new Separator());
        if (!Team.IsTeam) flyout.Items.Add(Item("Duplicate", Symbol.Copy, Duplicate));
        if (!Team.IsTeam) { var parked = IsSomeday(); flyout.Items.Add(Item(parked ? "Bring back from Someday" : "Move to Someday", Symbol.Clock, () => _ = Actions.SomedayAsync([Task ?? task], !parked))); }
        var move = new MenuItem { Header = SharedTask ? "Move shared task to project" : "Move to project", Icon = new SymbolIcon { Symbol = Symbol.Folder, FontSize = 14 } };
        var current = task.StrOr("project_id");
        void Add(string name, string? id)
        {
            var sub = new MenuItem { Header = name };
            if (string.Equals(id ?? "", current, StringComparison.OrdinalIgnoreCase)) sub.Icon = new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 14 };
            sub.Click += (_, _) => _ = Actions.MoveAsync([Task ?? task], id);
            move.Items.Add(sub);
        }
        Add("Inbox", null);
        foreach (var p in OrganizationOrder.Sorted(Host.Rows("projects").Where(p => !p.Bool("is_archived")))) Add(p.StrOr("name"), p.Id());
        // A shared task moves only through its reviewed move (Mac: "Move shared task…", disabled while an edit is waiting to be saved).
        if (Team.IsTeam) flyout.Items.Add(Item("Move shared task…", Symbol.FolderArrowRight, OpenTeamMove, Team.CanEdit && TeamTextClean));
        else flyout.Items.Add(move);
        if (!IsDetached) flyout.Items.Add(Item("Open in a window", Symbol.WindowNew, Detach));
        flyout.Items.Add(new Separator());
        var delete = Item(SharedTask || Team.IsTeam ? "Delete shared task…" : "Delete task…", Symbol.Delete, RequestDelete);
        delete.Foreground = K.Brush("Crimson");
        flyout.Items.Add(delete);
        if (TeamReadOnly) foreach (var shown in flyout.Items.OfType<MenuItem>()) if (shown.Header?.ToString() != "Open in a window") shown.IsEnabled = false;
    }

    // ---- Task type ----

    void SetKind(bool heading)
    {
        if (Task is not { } task) return;
        Flush();
        try
        {
            if (TaskKindRules.Change(task, heading) is not { } edit) return;
            _ = Actions.RunAsync([edit], heading ? "Made it a heading" : "Made it a task");
        }
        catch (TaskRuleException e) { Shell.Toast?.Invoke(e.Message); }
    }

    /// <summary>Makes the task a heading or an ordinary task (the "Task or Heading" choice).</summary>
    public void SetTaskKind(bool heading) => SetKind(heading);

    void RefreshKind(JsonObject task)
    {
        var kind = Row.Kind(task);
        var plain = kind == TaskKind.Task;
        _ring.IsVisible = plain;
        _headingIcon.IsVisible = !plain;
        _headingIcon.Symbol = kind == TaskKind.Heading ? Symbol.TextFont : Symbol.QuestionCircle;
        _kindStatus.IsVisible = !plain;
        _kindStatus.Text = kind == TaskKind.Heading ? "Heading · stays open" : "Task type unavailable";
        _detach.IsVisible = !IsDetached && !_expanded;

        _importReview.Children.Clear();
        if (TodoistHeadingConversion.From(task) is { } conversion)
        {
            var button = K.Btn("Review imported heading", () => ReviewImportedHeading(conversion), "quiet small");
            button.HorizontalAlignment = HorizontalAlignment.Left;
            _importReview.Children.Add(button);
        }
    }

    void ReviewImportedHeading(TodoistHeadingConversion conversion)
    {
        var remove = new CheckBox { Content = "Remove the leading * marker", IsChecked = conversion.RemoveMarkerByDefault, IsVisible = conversion.CanRemoveMarker };
        var result = K.Text(conversion.Title(remove.IsChecked == true), null, weight: Weight.SemiBold);
        remove.IsCheckedChanged += (_, _) => result.Text = conversion.Title(remove.IsChecked == true);
        var message = K.Text("", "meta", "Crimson");
        var panel = K.Stack(10,
            K.Text("Imported heading", "sectionHeader"),
            K.Text("This older Todoist import kept its heading as a task. Choose whether to make this copy a heading that stays open.", "note"),
            K.Text("Imported title", "meta", "TextSecondary"), K.Text(conversion.SourceTitle),
            K.Text("Title after conversion", "meta", "TextSecondary"), result, remove,
            K.Text("Notes, dates, reminders, files and nested tasks are kept. Todoist is unchanged; this choice applies only to this copy.", "meta", "TextSecondary"), message);
        if (conversion.TitleChangedSinceImport) panel.Children.Add(K.Text("Your title has changed since import. Your current wording is kept; the imported title will not replace it.", "meta", "TextSecondary"));
        var use = K.Btn("Use heading", () => { }, "primary");
        use.Click += async (_, _) =>
        {
            if (Task is not { } current) return;
            try
            {
                var edited = conversion.Applying(current, remove.IsChecked == true, authoringEnabled: true);
                var fields = new JsonObject { ["is_heading"] = true, ["title"] = edited["title"]?.DeepClone() };
                var edit = TaskKindRules.Change(current, true);
                if (edit is not null) foreach (var (k, v) in fields) edit.Fields[k] = v?.DeepClone();
                if (edit is not null && await Actions.RunAsync([edit], "Made it a heading")) Shell.CloseDialog(panel);
            }
            catch (Exception e) when (e is FeatureFailure or TaskRuleException) { message.Text = e.Message; }
        };
        panel.Children.Add(K.Wrap(8, use, K.Btn("Cancel", () => Shell.CloseDialog(panel), "quiet")));
        panel.Margin = new Thickness(20);
        _ = Shell.ShowDialogAsync(panel, "Review heading", 520, 560);
    }

    // ---- Notes ----

    /// <summary>Opens the "Format notes…" sheet for the task's notes.</summary>
    public System.Threading.Tasks.Task FormatNotes()
    {
        if (Task is null) return Task_.CompletedTask;
        Flush();
        var original = Task!.StrOr("description");
        return NoteFormatSheet.ShowAsync(original, text => SaveNoteText(original, text), "Format notes", "Apply");
    }

    /// <summary>Saves text the sheet produced, refusing when the notes changed meanwhile (the sheet keeps the draft).</summary>
    internal async Task<string?> SaveNoteText(string original, string text)
    {
        if (Task is not { } current) return "This task is no longer available. Your formatted draft is still here.";
        if (current.StrOr("description") != original && current.StrOr("description") != text)
            return "The notes changed while formatting was open. Copy your draft before reopening the current notes.";
        if (current.StrOr("description") == text) return null;
        return await Actions.PatchAsync(current, new JsonObject { ["description"] = text }, "Formatted notes") ? null : "The notes couldn’t be saved. Your formatted draft is still here; please try again.";
    }

    void TogglePin()
    {
        var pinned = PinnedNotes.Contains(_id, Host.Rows("view_orders"), Host.UserId);
        if (PinnedNotes.Change(_id, !pinned, Host.Rows("view_orders"), Host.UserId) is not { } change) { Shell.Toast?.Invoke("This note can’t be pinned."); return; }
        _ = Actions.SendAsync([change]);
        Shell.Toast?.Invoke(pinned ? "Note unpinned" : "Note pinned. Find it under Pinned Notes.");
    }

    /// <summary>Pins or unpins the notes of this task.</summary>
    public void SetPinned(bool pinned)
    {
        if (PinnedNotes.Contains(_id, Host.Rows("view_orders"), Host.UserId) != pinned) TogglePin();
    }

    // ---- Structure ----

    bool CanOutdent() => Host.Find("tasks", _id) is { } t && !string.IsNullOrEmpty(t.Str("parent_id"));

    bool CanIndent(JsonObject task)
    {
        if (task.Bool("completed")) return false;
        var tree = new TaskTree(Host.Rows("tasks"));
        if (tree.ParentId(_id) is { } parent) return tree.ChildIds(parent).FindIndex(c => TaskTree.Key(c) == TaskTree.Key(_id)) > 0;
        return PreviousRoot(task) is not null;
    }

    /// <summary>The root above this one in the list (same project and section, still open), which an indent nests under.</summary>
    string? PreviousRoot(JsonObject task)
    {
        var ids = DetailHooks.VisibleTaskIds?.Invoke();
        if (ids is null) return null;
        var tree = new TaskTree(Host.Rows("tasks"));
        string? previous = null;
        foreach (var id in ids)
        {
            if (string.Equals(id, task.Id(), StringComparison.OrdinalIgnoreCase)) return previous;
            if (Host.Find("tasks", id) is not { } row || tree.ParentId(id) is not null || row.Bool("completed")) continue;
            if (row.StrOr("project_id") == task.StrOr("project_id") && row.StrOr("section_id") == task.StrOr("section_id")) previous = id;
        }
        return null;
    }

    async Task TreeAsync(string label, Func<TaskTree, List<TreeEdit>> make)
    {
        Flush();
        try
        {
            var all = Host.Rows("tasks");
            var edits = TaskTree.Edits(make(new TaskTree(all)), all);
            await Actions.RunAsync(edits, label, TaskTree.Inverse(edits, all));
        }
        catch (TaskTreeException e) { Shell.Toast?.Invoke(e.Message); }
    }

    /// <summary>Nests the task under the one above it (Ctrl+]).</summary>
    public Task IndentAsync() => Task is { } t && CanIndent(t)
        ? TreeAsync("Indented task", tree => tree.Indent(_id, tree.ParentId(_id) is null ? PreviousRoot(t) : null))
        : Task_.CompletedTask;

    /// <summary>Moves the task up one level (Ctrl+[).</summary>
    public Task OutdentAsync() => CanOutdent() ? TreeAsync("Outdented task", tree => tree.Outdent(_id)) : Task_.CompletedTask;

    /// <summary>Detaches the task from its parent, keeping its own subtasks.</summary>
    public Task MakeTaskAsync() => CanOutdent() ? TreeAsync("Made it a task", tree => tree.MakeTask(_id)) : Task_.CompletedTask;

    // ---- Window and neighbours ----

    /// <summary>Opens this task in its own window and closes the popover (Ctrl+O).</summary>
    public void Detach()
    {
        if (IsDetached || Task is null) return;
        Flush();
        DetailWindow.Open(_id);
        DetailHooks.CloseInspector?.Invoke();
    }

    /// <summary>Shows the task below (<paramref name="delta"/> 1) or above (-1) in the list (Ctrl+Down / Ctrl+Up).</summary>
    public void OpenAdjacent(int delta)
    {
        if (IsDetached || DetailHooks.VisibleTaskIds?.Invoke() is not { Count: > 0 } ids) return;
        var index = ids.ToList().FindIndex(i => string.Equals(i, _id, StringComparison.OrdinalIgnoreCase));
        var target = index + delta;
        if (index < 0 || target < 0 || target >= ids.Count) return;
        Flush();
        Shell.OpenTask?.Invoke(ids[target]);
    }
}

/// <summary>Alias so the partial class can say <c>Task_.CompletedTask</c> next to its <c>Task</c> property.</summary>
static class Task_
{
    public static System.Threading.Tasks.Task CompletedTask => System.Threading.Tasks.Task.CompletedTask;
}

/// <summary>A task editor in its own window (the Mac's "Open in a window", ⌘O).</summary>
public static class DetailWindow
{
    /// <summary>Width of the window: the same as the popover card.</summary>
    const double PopoverWidth = 440;

    /// <summary>The window is as tall as its content needs, up to 80% of the work area.</summary>
    static double WorkHeightCap(Window? on)
    {
        var screen = on?.Screens?.ScreenFromWindow(on) ?? on?.Screens?.Primary;
        var work = screen is null || screen.Scaling <= 0 ? 800 : screen.WorkingArea.Height / screen.Scaling;
        return Math.Max(300, work * 0.8);
    }

    static readonly Dictionary<string, Window> Open_ = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The windows that are open (for the self test).</summary>
    internal static IReadOnlyCollection<Window> Windows => Open_.Values;

    /// <summary>Opens (or brings forward) the window of a task.</summary>
    public static Window Open(string id)
    {
        if (Open_.TryGetValue(id, out var existing)) { existing.Activate(); return existing; }
        var view = new TaskDetailView(id) { IsDetached = true };
        var title = AppHost.Current.Find("tasks", id)?.StrOr("title") ?? "";
        // No system caption bar: the card's own header carries the close button and is the drag area. BorderOnly keeps the resize borders, the system shadow and the Windows 11 rounded corners.
        var window = new Window
        {
            Title = title.Length == 0 ? "Task" : title, Width = PopoverWidth, SizeToContent = SizeToContent.Height, MinWidth = 320, MinHeight = 200,
            MaxHeight = WorkHeightCap(Shell.Window),
            WindowDecorations = WindowDecorations.BorderOnly,
            Content = new Border { Background = K.Brush("Surface"), BorderBrush = K.Brush("Separator"), BorderThickness = new Thickness(1), Child = view },
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        Avalonia.Automation.AutomationProperties.SetName(window, "Task details");
        window.Opened += (_, _) => { window.MaxHeight = WorkHeightCap(window); Taskfold.App.Platform.WindowChrome.RoundCorners(window); };
        window.Closed += (_, _) => { view.Flush(); Open_.Remove(id); };
        window.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape && e.Source is not TextBox) window.Close(); };
        Open_[id] = window;
        if (Shell.Window is { IsVisible: true } owner) window.Show(owner); else window.Show();
        return window;
    }
}
