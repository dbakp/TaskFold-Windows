using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;
using AvCalendar = Avalonia.Controls.Calendar;

namespace Taskfold.App.Views.Detail;

public sealed partial class TaskDetailView
{
    bool _dependenciesOpen, _depsShown;
    bool _showAllComments;
    readonly bool _forceComments;
    readonly TextBox _subtaskBox = new() { Watermark = "Add subtask" };
    /// <summary>The add-subtask field (self tests type into it).</summary>
    internal TextBox SubtaskBox => _subtaskBox;
    internal Controls.QuickCompletionPopup? SubtaskCompletion { get; private set; }
    /// <summary>Words of the subtask being typed that were kept as text (Esc on a suggestion, a click on a marked word).</summary>
    readonly QuickComposer _subtaskDeclines = new();
    readonly TextBox _blockerBox = new() { Watermark = "Add a blocker: search your tasks" };
    readonly TextBox _waitingBox = new() { Watermark = "Waiting on someone or something" };
    Control _blockerRow = null!, _waitingRow = null!;
    readonly TextBox _commentBox = new() { Watermark = "Write a comment", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 56 };

    readonly TextBlock _imageStatus = new() { IsVisible = false, Classes = { "meta", "secondary" } };

    public TaskDetailView(string id, bool forceComments) : this(id) { _forceComments = forceComments; Refresh(); }

    /// <summary>Previews and self tests of a local workspace switch the comment box on (a real one needs an account).</summary>
    internal static bool PreviewComments;

    bool CommentsAvailable => (_forceComments || PreviewComments || Host.Mode == AccountMode.Cloud) && !SharedTask && !Team.IsTeam;

    void RefreshSections() { foreach (var s in _sections) s.Last = "\u0000"; Refresh(); }

    static Control SectionHeader(string title, string? trailing = null)
    {
        var left = K.Text(title, "sectionHeader", wrap: false);
        if (trailing is null) { left.Margin = new Thickness(0, 0, 0, 4); return left; }
        // The plain count style (as on the Mac): regular weight, tabular digits, tertiary, right after the title.
        var summary = K.Text(trailing, "meta", "TextSecondary", Weight.Normal, wrap: false);
        summary.FontFeatures = Avalonia.Media.FontFeatureCollection.Parse("tnum");
        left.VerticalAlignment = VerticalAlignment.Center;
        summary.VerticalAlignment = VerticalAlignment.Center;
        var row = K.Wrap(6, left, summary);
        row.Margin = new Thickness(0, 0, 0, 4);
        Avalonia.Automation.AutomationProperties.SetName(row, title + ", " + trailing);
        return row;
    }

    // ---- Links ----

    string LinksSignature(JsonObject t) => t.StrOr("title") + "\n" + t.StrOr("description");

    void BuildLinks(StackPanel panel, JsonObject task)
    {
        var urls = Linkify.Urls(task.StrOr("title") + "\n" + task.StrOr("description"));
        if (urls.Count == 0) return;
        panel.Spacing = 4;
        panel.Children.Add(SectionHeader("Links"));
        // Page titles load on their own only for your own tasks in projects that are not shared; the link's menu loads the others.
        var auto = LinkService.MayAutoFetch(task);
        foreach (var url in urls)
        {
            var captured = url;
            if (auto) LinkService.Titles.Prefetch(url);
            var name = K.Text(LinkService.Titles.TitleFor(url) ?? Linkify.ShortLabel(url), null, wrap: false);
            Views.Links.LinkUi.Bind(name, url, () => LinkService.Titles.TitleFor(captured) ?? Linkify.ShortLabel(captured));
            var text = K.Stack(0, name, K.Text(Linkify.Host(url), "meta", "TextSecondary", wrap: false));
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*") };
            grid.Children.Add(new SymbolIcon { Symbol = Symbol.Globe, FontSize = 15, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(text, 1); grid.Children.Add(text);
            var button = new Button { Content = grid, Tag = "link:" + url }; button.Classes.Add("pick");
            Views.Links.LinkUi.Attach(button, url, () => auto);
            button.Click += async (_, _) => await LinkService.OpenAsync(this, captured);
            panel.Children.Add(button);
        }
    }

    // ---- Subtasks ----

    void BuildSubtasksSection()
    {
        var list = new StackPanel { Spacing = 0 };
        var header = new ContentControl();
        _subtaskBox.Classes.Add("ghostfield");
        _subtaskBox.VerticalAlignment = VerticalAlignment.Center;
        // The same smart words as everywhere a title is typed; a subtask stays in its parent's project and section, so those are neither offered nor read.
        SubtaskCompletion = Controls.QuickCompletionPopup.Attach(_subtaskBox, () => Task?.Str("project_id"), planning: false, declines: _subtaskDeclines, extraDisabled: () => QuickEntryTitle.DisabledForSubtask(Team.IsTeam));
        Controls.QuickHighlight.Attach(_subtaskBox, (Func<string, QuickEntry?>)(text =>
            AppHost.Current is null || Task is not { } open ? null : Actions.Parse(text, open.Str("project_id"), _subtaskDeclines.Disabled(QuickEntryTitle.DisabledForSubtask(Team.IsTeam)))), _subtaskDeclines);
        _subtaskBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            var text = (_subtaskBox.Text ?? "").Trim();
            if (text.Length == 0 || Task is not { } parent) return;
            var defaults = new JsonObject { ["parent_id"] = _id };
            if (parent.StrOr("project_id").Length > 0) defaults["project_id"] = parent.StrOr("project_id");
            if (parent.StrOr("section_id").Length > 0) defaults["section_id"] = parent.StrOr("section_id");
            var disabled = _subtaskDeclines.Disabled(QuickEntryTitle.DisabledForSubtask(Team.IsTeam));
            _subtaskBox.Text = "";
            _ = Actions.AddAsync(text, defaults, disabled); // a subtask stays in its parent's project and section; words kept as text stay in the title
        };
        // The ghost row: a plus and "Add subtask" like a row of the list, a text entry only once it has the keyboard.
        var plus = new SymbolIcon { Symbol = Symbol.Add, FontSize = 14, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false };
        var addGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("20,*"), ColumnSpacing = 8 };
        addGrid.Children.Add(plus);
        Grid.SetColumn(_subtaskBox, 1); addGrid.Children.Add(_subtaskBox);
        var addRow = new Border { Child = addGrid, Padding = new Thickness(4, 0), MinHeight = 32 };
        addRow.Classes.Add("hoverrow");
        addRow.PointerPressed += (_, e) => { if (e.Source is not TextBox) _subtaskBox.Focus(); };
        _subtaskRow = addRow;
        var host = K.Stack(0, header, list, addRow);
        AddSection(host,
            t => string.Join("|", new TaskTree(Host.Rows("tasks")).Children(_id).Select(c => string.Join(",", c.Id(), c.StrOr("title"), c.Bool("completed"), c.Int("priority", 4), c.Double("child_order")))),
            task =>
            {
                var tree = new TaskTree(Host.Rows("tasks"));
                var kids = tree.Children(_id);
                var (done, total) = tree.DirectChildProgress(_id);
                header.Content = total == 0 ? null : SectionHeader("Subtasks", $"{done} of {total}");
                addRow.IsVisible = tree.Depth(_id) < TaskTree.MaximumAncestors - 1;
                list.Children.Clear();
                for (var i = 0; i < kids.Count; i++)
                {
                    var kid = kids[i];
                    var id = kid.Id();
                    var previous = i > 0 ? kids[i - 1].Id() : null;
                    var next = i < kids.Count - 1 ? kids[i + 1].Id() : null;
                    var ring = new CheckRing { Diameter = 16, Priority = kid.Int("priority", 4), IsChecked = kid.Bool("completed"), IsHeading = kid.Bool("is_heading"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                    ring.Toggled += (_, _) => { if (Host.Find("tasks", id) is { } live) _ = Actions.ToggleAsync(live); };
                    var name = K.Text(kid.StrOr("title").Length == 0 ? "Untitled task" : kid.StrOr("title"), null, wrap: false);
                    var title = new Button { Content = name };
                    title.Classes.Add("subtitle");
                    title.Padding = new Thickness(0, 6);
                    Avalonia.Automation.AutomationProperties.SetName(title, "Open subtask " + name.Text);
                    if (kid.Bool("completed")) { name.TextDecorations = TextDecorations.Strikethrough; name.Opacity = 0.5; }
                    ToolTip.SetTip(title, "Open subtask");
                    title.Click += (_, _) => Shell.OpenTask?.Invoke(id);
                    var up = K.IconBtn(Symbol.ChevronUp, "Move up", () => Reorder(id, previous is null ? null : TreePosition.Before(previous)), 12); if (previous is null) { up.Opacity = 0; up.IsHitTestVisible = false; up.Focusable = false; }
                    var down = K.IconBtn(Symbol.ChevronDown, "Move down", () => Reorder(id, TreePosition.After(next!)), 12); if (next is null) { down.Opacity = 0; down.IsHitTestVisible = false; down.Focusable = false; }
                    var more = K.IconBtn(Symbol.MoreHorizontal, "Subtask actions", () => { }, 12);
                    more.Tag = "subtaskMore";
                    Avalonia.Automation.AutomationProperties.SetName(more, "Subtask actions");
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    actions.Classes.Add("rowactions");
                    actions.Children.Add(up); actions.Children.Add(down); actions.Children.Add(more);
                    var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("20,*,Auto"), ColumnSpacing = 8 };
                    grid.Children.Add(ring);
                    Grid.SetColumn(title, 1); grid.Children.Add(title);
                    Grid.SetColumn(actions, 2); grid.Children.Add(actions);
                    var row = new Border { Child = grid, Tag = id, Padding = new Thickness(4, 0), MinHeight = 32, BorderThickness = new Thickness(0, 2, 0, 2), BorderBrush = Brushes.Transparent, Focusable = true };
                    row.Classes.Add("hoverrow");
                    AttachSubtaskDrag(row, list);
                    AttachSubtaskMenu(row, more, id);
                    list.Children.Add(row);
                }
            });
    }

    Border? _subtaskRow;

    // ---- A subtask's own menu: right-click, the "..." button, Shift+F10 / the Menu key, and double-click or Enter to open ----

    void AttachSubtaskMenu(Border row, Button more, string id)
    {
        Func<TaskMenuOptions?> options = () => new TaskMenuOptions { Open = open => Shell.OpenTask?.Invoke(open), Keys = "card", Arrange = () => SubtaskStructureItems(id), Before = Flush };
        var task = Host.Find("tasks", id) ?? new JsonObject { ["id"] = id };
        var menu = TaskMenu.Attach(row, Host, task, options);
        // A ContextMenu can only be opened on the control it is attached to, so the "..." button carries its own copy.
        var moreMenu = TaskMenu.Attach(more, Host, task, options);
        menu.Closed += (_, _) => row.Classes.Remove("selected");
        moreMenu.Closed += (_, _) => row.Classes.Remove("selected");

        // Right-click selects the row first (it takes the selection fill), then the menu opens on release.
        row.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.IsRightButtonPressed) { row.Classes.Add("selected"); row.Focus(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        // The "..." button fills the menu itself and then shows it (a menu filled while it opens can appear empty).
        more.Click += (_, _) =>
        {
            if (moreMenu.IsOpen) { moreMenu.Close(); return; }
            if (MenuToggle.Swallow(more)) return;
            row.Classes.Add("selected"); row.Focus();
            TaskMenu.Refresh(moreMenu);
            if (moreMenu.Items.Count > 0) MenuToggle.Open(more, moreMenu);
        };
        row.DoubleTapped += (_, e) =>
        {
            for (var v = e.Source as Avalonia.Visual; v is not null && v != row; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
                if (v is Button or CheckRing) return;
            Shell.OpenTask?.Invoke(id);
            e.Handled = true;
        };
        row.KeyDown += (_, e) =>
        {
            if (e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift) { e.Handled = true; row.Classes.Add("selected"); TaskMenu.Refresh(menu); menu.Open(row); return; }
            if (!ReferenceEquals(e.Source, row) || e.KeyModifiers != KeyModifiers.None) return;
            if (e.Key == Key.Enter) { e.Handled = true; Shell.OpenTask?.Invoke(id); }
            else if (e.Key == Key.Space) { e.Handled = true; if (Host.Find("tasks", id) is { } live) _ = Actions.ToggleAsync(live); }
        };
    }

    /// <summary>What the Mac's subtask menu adds: move up and down, indent, outdent and "Make it a task" (offered only where they apply).</summary>
    IEnumerable<object> SubtaskStructureItems(string id)
    {
        var tree = new TaskTree(Host.Rows("tasks"));
        var parent = tree.ParentId(id);
        var siblings = parent is null ? new List<string>() : tree.ChildIds(parent);
        var index = siblings.FindIndex(c => TaskTree.Key(c) == TaskTree.Key(id));
        MenuItem Entry(string header, Symbol symbol, Action run, bool enabled)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, Icon = new SymbolIcon { Symbol = symbol, FontSize = 14 } };
            item.Click += (_, _) => run();
            return item;
        }
        yield return new Separator();
        yield return Entry("Move up", Symbol.ArrowUp, () => Reorder(id, TreePosition.Before(siblings[index - 1])), index > 0);
        yield return Entry("Move down", Symbol.ArrowDown, () => Reorder(id, TreePosition.After(siblings[index + 1])), index >= 0 && index < siblings.Count - 1);
        var open = Host.Find("tasks", id) is { } task && !task.Bool("completed");
        yield return Entry("Indent", Symbol.TextIndentIncrease, () => _ = TreeAsync("Indented task", t => t.Indent(id, null)), open && index > 0);
        yield return Entry("Outdent", Symbol.TextIndentDecrease, () => _ = TreeAsync("Outdented task", t => t.Outdent(id)), parent is not null);
        yield return Entry("Make it a task", Symbol.ArrowUpRight, () => _ = TreeAsync("Made it a task", t => t.MakeTask(id)), parent is not null);
    }

    // Drag a subtask row to another place among its siblings (the arrows stay as the keyboard way).
    string? _subDrag; Point _subStart; bool _subMoving; Border? _subHover;

    void AttachSubtaskDrag(Border row, StackPanel list)
    {
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            for (var v = e.Source as Avalonia.Visual; v is not null && v != row; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
                if (v is Button or CheckRing) return;
            _subDrag = (string?)row.Tag; _subStart = e.GetPosition(list); _subMoving = false;
            e.Pointer.Capture(row);
        };
        row.PointerMoved += (_, e) =>
        {
            if (_subDrag is null) return;
            var p = e.GetPosition(list);
            if (!_subMoving && Math.Abs(p.Y - _subStart.Y) < 5) return;
            _subMoving = true;
            SubtaskHover(list, p.Y);
        };
        row.PointerReleased += async (_, e) =>
        {
            var id = _subDrag; var moving = _subMoving; var anchor = _subHover?.Tag as string;
            _subDrag = null; _subMoving = false;
            e.Pointer.Capture(null);
            SubtaskHover(list, null);
            if (id is not null && moving && anchor is not null) await Views.Drag.TaskDropActions.Current.ReorderChildAsync(id, anchor);
        };
    }

    void SubtaskHover(StackPanel list, double? y)
    {
        _subHover = null;
        foreach (var child in list.Children.OfType<Border>())
        {
            var hit = y is { } v && v >= child.Bounds.Top && v <= child.Bounds.Bottom && !Equals(child.Tag, _subDrag);
            child.BorderBrush = Brushes.Transparent; child.BorderThickness = new Thickness(0, 2, 0, 2);
            if (!hit) continue;
            _subHover = child;
            var dragIndex = list.Children.OfType<Border>().ToList().FindIndex(c => Equals(c.Tag, _subDrag));
            var up = list.Children.IndexOf(child) < dragIndex;
            child.BorderBrush = Views.Daily.Ui.Brush(child, "Crimson");
            child.BorderThickness = up ? new Thickness(0, 2, 0, 0) : new Thickness(0, 0, 0, 2);
        }
    }

    void Reorder(string id, TreePosition? position)
    {
        if (position is null) return;
        var all = Host.Rows("tasks");
        try
        {
            var edits = TaskTree.Edits(new TaskTree(all).Move(id, _id, position), all);
            _ = Actions.RunAsync(edits);
        }
        catch (TaskTreeException e) { Shell.Toast?.Invoke(e.Message); }
    }

    /// <summary>A text entry that reads as a row of the list (icon and placeholder) until it has the keyboard.</summary>
    static Control GhostEntry(TextBox box, Symbol icon)
    {
        box.Classes.Add("ghostfield");
        box.VerticalAlignment = VerticalAlignment.Center;
        var plus = new SymbolIcon { Symbol = icon, FontSize = 14, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("20,*"), ColumnSpacing = 8 };
        grid.Children.Add(plus);
        Grid.SetColumn(box, 1); grid.Children.Add(box);
        var row = new Border { Child = grid, Padding = new Thickness(4, 0), MinHeight = 32 };
        row.Classes.Add("hoverrow");
        row.PointerPressed += (_, e) => { if (e.Source is not TextBox) box.Focus(); };
        return row;
    }

    void FocusSubtaskField() { _subtaskBox.Focus(); }

    // ---- Dependencies ----

    string DependencySignature(JsonObject task)
    {
        var deps = Host.Rows(TaskDependencies.Table);
        var lines = TaskDependencies.BlockerLines(_id, deps, Host.Rows("tasks"));
        var blocking = deps.Where(d => string.Equals(d.StrOr("blocked_by_task_id"), _id, StringComparison.OrdinalIgnoreCase)).Select(d => d.StrOr("task_id"));
        return string.Join("|", lines.Select(l => l.BlockerId + l.Title + l.Completed)) + "#" + string.Join(",", blocking) + "#" + task.StrOr("waiting_on") + _dependenciesOpen + task.Bool("is_heading");
    }

    void BuildDependenciesSection()
    {
        var body = new StackPanel { Spacing = 6 };
        var host = new StackPanel { Spacing = 0 };
        host.Children.Add(body);
        var candidates = new StackPanel { Spacing = 0 };
        _blockerRow = GhostEntry(_blockerBox, Symbol.Add); _waitingRow = GhostEntry(_waitingBox, Symbol.Hourglass);
        _blockerBox.TextChanged += (_, _) => ShowCandidates(candidates);
        _waitingBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { SaveWaiting(); e.Handled = true; } };
        _waitingBox.LostFocus += (_, _) => SaveWaiting();

        AddSection(host, DependencySignature, task =>
        {
            var deps = Host.Rows(TaskDependencies.Table);
            var lines = TaskDependencies.BlockerLines(_id, deps, Host.Rows("tasks"));
            var blocking = deps.Where(d => string.Equals(d.StrOr("blocked_by_task_id"), _id, StringComparison.OrdinalIgnoreCase))
                .Select(d => Host.Find("tasks", d.StrOr("task_id"))).Where(t => t is not null).Select(t => t!).ToList();
            var waiting = task.StrOr("waiting_on");
            var show = !task.Bool("is_heading") && !Team.IsTeam && (lines.Count > 0 || waiting.Length > 0 || blocking.Count > 0 || _dependenciesOpen);
            body.Children.Clear();
            host.IsVisible = show; _depsShown = show;
            if (!show) return;
            var blockedHeader = SectionHeader("Blocked by", lines.Count == 0 ? null : lines.Count.ToString(CultureInfo.InvariantCulture));
            ToolTip.SetTip(blockedHeader, "Hidden from Today and Upcoming until every blocker is completed or deleted.");
            body.Children.Add(blockedHeader);
            foreach (var line in lines)
            {
                var captured = line;
                var text = K.Text(line.Title, line.Completed ? "tertiary" : null, wrap: false);
                if (line.Completed) text.TextDecorations = TextDecorations.Strikethrough;
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,Auto") };
                grid.Children.Add(new SymbolIcon { Symbol = Symbol.LockClosed, FontSize = 14, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
                Grid.SetColumn(text, 1); text.VerticalAlignment = VerticalAlignment.Center; grid.Children.Add(text);
                var remove = K.IconBtn(Symbol.Dismiss, "Remove blocker", () => _ = Actions.SendAsync([TaskDependencies.Remove(_id, captured.BlockerId)]), 12);
                Grid.SetColumn(remove, 2); grid.Children.Add(remove);
                body.Children.Add(grid);
            }
            body.Children.Add(_blockerRow); body.Children.Add(candidates);
            body.Children.Add(K.Text("Waiting on", "sectionHeader"));
            body.Children.Add(_waitingRow);
            if (!_waitingBox.IsFocused && _waitingBox.Text != waiting) _waitingBox.Text = waiting;
            if (blocking.Count > 0)
            {
                body.Children.Add(K.Text("Blocking", "sectionHeader"));
                foreach (var t in blocking) body.Children.Add(K.Text("• " + t.StrOr("title"), null, wrap: false));
            }
        }, hasContent: () => _depsShown);
    }

    void ShowCandidates(StackPanel panel)
    {
        panel.Children.Clear();
        var text = (_blockerBox.Text ?? "").Trim();
        if (text.Length == 0) return;
        var found = TaskDependencies.Candidates(_id, text, Host.Rows("tasks").ToList(), Host.Rows(TaskDependencies.Table), 6);
        if (found.Count == 0) { panel.Children.Add(K.Text("No matching open tasks.", "meta", "TextSecondary")); return; }
        foreach (var candidate in found)
        {
            var id = candidate.Id();
            var button = new Button { Content = K.Text(candidate.StrOr("title"), null, wrap: false) };
            button.Classes.Add("pick"); button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Click += (_, _) =>
            {
                var edges = TaskDependencies.Edges(Host.Rows(TaskDependencies.Table));
                if (TaskDependencies.Rejection(id, _id, edges) is { } rejection) { Shell.Toast?.Invoke(rejection.Message()); return; }
                _blockerBox.Text = "";
                _ = Actions.SendAsync([TaskDependencies.Add(_id, id, Host.UserId, DateTimeOffset.UtcNow)]);
            };
            panel.Children.Add(button);
        }
    }

    void SaveWaiting()
    {
        if (Task is not { } task) return;
        var value = TaskDependencies.NormalizedWaitingOn(_waitingBox.Text ?? "");
        if ((value ?? "") == task.StrOr("waiting_on")) return;
        _ = Actions.RunAsync([RowEdit.Patch(task, new JsonObject { ["waiting_on"] = value })]);
    }

    void FocusBlockerField() => _blockerBox.Focus();
    void FocusWaitingField() => _waitingBox.Focus();

    // ---- Attachments (a personal task keeps the file inside the task, like the Mac; a shared task uses the shared files panel) ----

    /// <summary>How "Attachment..." chooses files (tests replace it; a real window opens the file picker).</summary>
    internal static Func<Visual, System.Threading.Tasks.Task<IReadOnlyList<PickedFile>>> PickAttachments { get; set; } = DefaultPickAttachments;

    static async System.Threading.Tasks.Task<IReadOnlyList<PickedFile>> DefaultPickAttachments(Visual anchor)
    {
        if (TopLevel.GetTopLevel(anchor) is not { } top) return [];
        var files = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions { Title = "Attach a file", AllowMultiple = true });
        return files.Select(PickedFile.Of).ToList();
    }

    /// <summary>Whether files can be attached to this task here: a personal task, not a shared one (shared files have their own panel).</summary>
    bool CanAttachFiles => Task is { } t && !Team.IsTeam && TaskFilesView.TargetOf(t, Host) is null;

    /// <summary>"Attachment..." / "Attach file...": pick files and attach them.</summary>
    internal async System.Threading.Tasks.Task ChooseAttachmentAsync()
    {
        if (!CanAttachFiles) return;
        IReadOnlyList<PickedFile> files;
        try { files = await PickAttachments(this); }
        catch (Exception) { Shell.Toast?.Invoke("The file picker could not open."); return; }
        if (files.Count > 0) await AttachFilesAsync(files);
    }

    /// <summary>Stores each file inside the task (as a data URL, at most 5 MB), in one change.</summary>
    internal async System.Threading.Tasks.Task AttachFilesAsync(IReadOnlyList<PickedFile> files)
    {
        if (!CanAttachFiles) return;
        var added = new List<JsonObject>();
        string? problem = null;
        var total = Task is { } current ? TaskFileAttachments.TotalBytes(current["attachments"]) : 0;
        foreach (var file in files)
        {
            try
            {
                var attachment = TaskFileAttachments.Attachment(await file.Read(TaskFileAttachments.MaximumBytes + 1), file.Name);
                var size = TaskFileAttachments.TotalBytes(new JsonArray(attachment.DeepClone()));
                if (total + size > TaskFileAttachments.TotalMaximumBytes) { problem = TaskFileAttachments.TotalMessage(file.Name); continue; }
                total += size; added.Add(attachment);
            }
            catch (FeatureFailure failure) { problem = failure.Message; }
            catch (Exception) { problem = "This file could not be read."; }
        }
        if (problem is not null) Shell.Toast?.Invoke(problem);
        if (added.Count == 0 || Task is not { } live) return;
        await Actions.PatchAsync(live, new JsonObject { ["attachments"] = TaskFileAttachments.Appended(live["attachments"], added) }, added.Count == 1 ? "Attached file" : "Attached files");
    }

    static void OnAttachDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    async void OnAttachDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files is null || files.Length == 0 || !CanAttachFiles) return;
        e.Handled = true;
        try { await AttachFilesAsync(files.OfType<Avalonia.Platform.Storage.IStorageFile>().Select(PickedFile.Of).ToList()); }
        catch (Exception) { Shell.Toast?.Invoke("This file could not be read."); }
    }

    /// <summary>Dropping files anywhere on the task attaches them (a drop on the comment box still adds an image to a comment).</summary>
    void WireAttachmentDrop()
    {
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnAttachDragOver);
        AddHandler(DragDrop.DropEvent, OnAttachDrop);
    }

    string AttachmentsSignature(JsonObject t) => (t["attachments"]?.ToJsonString() ?? "") + (TaskFilesView.TargetOf(t, Host) is null ? "" : "|team");

    void BuildAttachments(StackPanel panel, JsonObject task)
    {
        var items = Row.ListOf(task["attachments"]).OfType<JsonObject>().ToList();
        var files = TaskFilesView.TargetOf(task, Host);
        if (items.Count == 0 && files is null) return;
        panel.Spacing = 4;
        panel.Children.Add(SectionHeader("Attachments"));
        if (files is not null && Host.Mode == AccountMode.Cloud && TaskAttachmentsPanel.Build(task, Host) is { } shared) { panel.Children.Add(shared); return; }
        foreach (var item in items) panel.Children.Add(AttachmentRow(task, item));
        if (!Team.IsTeam && files is null)
        {
            var attach = K.Btn("Attach file…", () => _ = ChooseAttachmentAsync(), "quiet small");
            attach.HorizontalAlignment = HorizontalAlignment.Left; attach.Tag = "attachFile";
            panel.Children.Add(attach);
        }
    }

    /// <summary>One attachment: click opens it (a pasted image as a preview), a button and the right-click menu remove it.</summary>
    Control AttachmentRow(JsonObject task, JsonObject item)
    {
        var id = item.StrOr("id");
        var index = Row.ListOf(task["attachments"]).FindIndex(n => ReferenceEquals(n, item));
        var fileName = item.StrOr("name", "Attachment");
        Control face;
        if (CommentImages.IsImage(item) && CommentImageSupport.Decode(item) is not null) face = CommentImageSupport.Thumbnail(item);
        else
        {
            var size = item.Long("size") is { } bytes ? Size(bytes) : "";
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,Auto") };
            grid.Children.Add(new SymbolIcon { Symbol = Symbol.Attach, FontSize = 14, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
            var name = K.Text(fileName, null, wrap: false); Grid.SetColumn(name, 1); grid.Children.Add(name);
            var meta = K.Text(size, "meta", "TextSecondary", wrap: false); Grid.SetColumn(meta, 2); grid.Children.Add(meta);
            var open = new Button { Content = grid, Tag = "attachmentOpen", Padding = new Thickness(0, 4), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = new Cursor(StandardCursorType.Hand) };
            ToolTip.SetTip(open, "Open attachment");
            Avalonia.Automation.AutomationProperties.SetName(open, "Open attachment " + fileName);
            open.Click += (_, _) => OpenAttachment(item);
            face = open;
        }
        var remove = K.IconBtn(Symbol.Dismiss, "Remove attachment", () => RemoveAttachment(id, index), 12);
        remove.Padding = new Thickness(4); remove.Tag = "attachmentRemove";
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Classes.Add("rowactions"); actions.Children.Add(remove);
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        layout.Children.Add(face);
        Grid.SetColumn(actions, 1); layout.Children.Add(actions);
        var row = new Border { Child = layout, Padding = new Thickness(8, 0, 4, 0), Margin = new Thickness(-8, 0), Tag = "attachmentRow" };
        row.Classes.Add("hoverrow");
        var menu = new ContextMenu();
        menu.Items.Add(MenuEntry("Open", Symbol.Open, () => OpenAttachment(item)));
        menu.Items.Add(MenuEntry("Remove", Symbol.Delete, () => RemoveAttachment(id, index)));
        row.ContextMenu = menu;
        return row;
    }

    static MenuItem MenuEntry(string header, Symbol symbol, Action run)
    {
        var item = new MenuItem { Header = header, Icon = new SymbolIcon { Symbol = symbol, FontSize = 14 } };
        item.Click += (_, _) => run();
        return item;
    }

    void OpenAttachment(JsonObject item)
    {
        try
        {
            if (CommentImages.IsImage(item) || item.StrOr("url").StartsWith("data:", StringComparison.OrdinalIgnoreCase)) { _ = CommentImageSupport.OpenAsync(item); return; }
            var path = item.StrOr("path");
            if (path.Length == 0 && item.StrOr("url") is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile) path = uri.LocalPath;
            if (path.Length > 0 && System.IO.File.Exists(path))
            {
                // Only documents, images and media open: a synced or imported attachment must never launch a program or script.
                AttachmentLaunch.OpenFile(path);
                return;
            }
            if (item.StrOr("url") is { Length: > 0 } web && (web.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || web.StartsWith("http://", StringComparison.OrdinalIgnoreCase))) { Taskfold.App.Platform.ExternalOpen.Open(web); return; }
            Shell.Toast?.Invoke("This attachment is not stored on this device, so it cannot be opened here.");
        }
        catch (Exception e) { Shell.Toast?.Invoke(e.Message); }
    }

    void RemoveAttachment(string id, int index)
    {
        if (Task is not { } task) return;
        var list = ItemList.Without(task["attachments"], id, index);
        _ = Actions.PatchAsync(task, new JsonObject { ["attachments"] = list }, "Removed attachment");
    }

    static string Size(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1024 * 1024 ? (bytes / 1024.0).ToString("0.#", CultureInfo.CurrentCulture) + " KB" : (bytes / 1048576.0).ToString("0.#", CultureInfo.CurrentCulture) + " MB";

    // ---- Comments (the task's inline comments, as the Mac writes them; hidden in local mode) ----

    // ---- The composer shared by the personal comments and the shared conversation: a box, a mic for an audio comment and a round send button ----

    readonly List<Button> _mics = new();
    Button _commentSend = null!;
    Button _convSend = null!;

    /// <summary>Wraps a comment box with its mic and send buttons. Enter sends, Shift+Enter starts a new line, Ctrl+Enter sends as well.</summary>
    Control Composer(TextBox box, Button send, Func<bool> mayAddMic)
    {
        box.Classes.Add("bare");
        box.Padding = new Thickness(0, 6);
        box.MaxHeight = 160;
        box.Margin = new Thickness(0);
        box.VerticalAlignment = VerticalAlignment.Center;
        box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || (e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Alt)) != 0) return;
            e.Handled = true;
            if (send.IsEnabled) send.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        send.Classes.Add("send");
        send.Content = new SymbolIcon { Symbol = Symbol.Send, FontSize = 16 };
        send.IsEnabled = false;
        ToolTip.SetTip(send, "Send (Enter)");
        Avalonia.Automation.AutomationProperties.SetName(send, "Send comment");
        var mic = new Button { Content = new SymbolIcon { Symbol = Symbol.Mic, FontSize = 16 }, IsVisible = false };
        mic.Classes.Add("mic");
        ToolTip.SetTip(mic, "Record an audio comment. Up to 2 minutes; your recording stays private until you publish it.");
        Avalonia.Automation.AutomationProperties.SetName(mic, "Record an audio comment");
        mic.Click += (_, _) => _ = StartAudioAsync();
        _mics.Add(mic);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Bottom };
        buttons.Children.Add(mic); buttons.Children.Add(send);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        grid.Children.Add(box);
        Grid.SetColumn(buttons, 1); grid.Children.Add(buttons);
        var border = new Border { Child = grid, Padding = new Thickness(12, 4, 4, 4), MinHeight = 44 };
        border.Classes.Add("composer");

        return border;
    }

    void BuildCommentsSection()
    {
        var body = new StackPanel { Spacing = 8 };
        var thread = new StackPanel { Spacing = 4 };
        _commentSend = new Button();
        _commentSend.Click += (_, _) => AddComment();
        _commentBox.Watermark = "Write a comment";
        _commentBox.AcceptsReturn = true; _commentBox.TextWrapping = TextWrapping.Wrap; _commentBox.MinHeight = 36;
        _commentBox.TextChanged += (_, _) => _commentSend.IsEnabled = !string.IsNullOrWhiteSpace(_commentBox.Text);
        // Pasting an image attaches it to a new comment (the Mac's CommentEditor); dropping an image file does the same.
        _commentBox.PastingFromClipboard += OnCommentPaste;
        _commentBox.TextChanged += (_, _) => { if (_imageStatus.IsVisible) _imageStatus.IsVisible = false; };
        _commentBox.Tag = "commentBox";
        ToolTip.SetTip(_commentBox, "Paste an image with Ctrl+V to attach it");
        DragDrop.SetAllowDrop(_commentBox, true);
        _commentBox.AddHandler(DragDrop.DragOverEvent, OnCommentDragOver, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _commentBox.AddHandler(DragDrop.DropEvent, OnCommentDrop, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var header = new ContentControl();
        body.Children.Add(header); body.Children.Add(thread); body.Children.Add(_audioSlotPersonal);
        body.Children.Add(Composer(_commentBox, _commentSend, () => true)); body.Children.Add(_imageStatus);

        AddSection(body, t => (CommentsAvailable ? "on" : "off") + (t["comments"]?.ToJsonString() ?? "") + _showAllComments + "|" + _editingComment, task =>
        {
            if (!CommentsAvailable) return;
            var allComments = Row.ListOf(task["comments"]);
            var comments = allComments.OfType<JsonObject>().ToList();
            header.Content = SectionHeader("Comments", comments.Count > 0 ? comments.Count.ToString(CultureInfo.InvariantCulture) : null);
            thread.Children.Clear();
            var visible = _showAllComments || comments.Count <= 2 ? comments : comments.Skip(comments.Count - 2).ToList();
            foreach (var comment in visible)
            {
                var id = ItemList.Key(comment.StrOr("id"), allComments.FindIndex(n => ReferenceEquals(n, comment)));
                var who = comment.StrOr("authorName").Length == 0 ? "Comment" : comment.StrOr("authorName");
                var when = Wire.ParseInstant(comment.Str("createdAt")) is { } at ? K.Stamp(at) : "";
                var own = IsOwnComment(comment);
                var more = new Button { Content = new SymbolIcon { Symbol = Symbol.MoreHorizontal, FontSize = 14 }, Padding = new Thickness(4), Tag = "commentMore" };
                more.Classes.Add("ghost");
                ToolTip.SetTip(more, "Comment actions");
                Avalonia.Automation.AutomationProperties.SetName(more, "Comment actions");
                ContextMenu CommentMenu()
                {
                    var m = new ContextMenu();
                    if (own) m.Items.Add(MenuEntry("Edit", Symbol.Edit, () => BeginEditComment(id)));
                    m.Items.Add(MenuEntry("Delete", Symbol.Delete, () => DeleteComment(id)));
                    return m;
                }
                var menu = CommentMenu();
                // A ContextMenu opens only on the control it is attached to: the "..." button gets its own copy.
                var moreMenu = CommentMenu();
                more.ContextMenu = moreMenu;
                more.Click += (_, _) => { if (moreMenu.IsOpen) moreMenu.Close(); else if (!MenuToggle.Swallow(more)) MenuToggle.Open(more, moreMenu); };
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
                actions.Classes.Add("rowactions"); actions.Children.Add(more);
                var byline = K.Wrap(6, K.Text(who, "chip", "TextPrimary", wrap: false), K.Text(when, "meta", "TextSecondary", wrap: false));
                byline.VerticalAlignment = VerticalAlignment.Center;
                if (comment["editedAt"] is not null) byline.Children.Add(K.Text("edited", "meta", "TextSecondary", wrap: false));
                var text = K.Text(comment.StrOr("text"), null);
                text.SetValue(SelectableTextBlock.SelectionBrushProperty, K.Brush("SelectionFill"));
                var entry = K.Stack(2, K.Split(byline, actions));
                if (_editingComment == id) entry.Children.Add(CommentEditor(comment, id));
                else if (comment.StrOr("text").Length > 0) entry.Children.Add(text);
                if (CommentImages.AttachmentOf(comment) is { } attachment) entry.Children.Add(CommentImageSupport.Thumbnail(attachment));
                var row = new Border { Child = entry, Padding = new Thickness(8, 4, 4, 6), Margin = new Thickness(-8, 0), Tag = "commentRow", ContextMenu = menu };
                row.Classes.Add("hoverrow");
                thread.Children.Add(row);
            }
            if (visible.Count < comments.Count) thread.Children.Add(K.Btn($"Show all {comments.Count}", () => { _showAllComments = true; Refresh(); }, "link"));
        }, show: () => CommentsAvailable);
    }


    string AuthorName()
    {
        var profile = Host.Rows("profiles").FirstOrDefault(p => string.Equals(p.Id(), Host.UserId, StringComparison.OrdinalIgnoreCase));
        if (profile?.StrOr("display_name") is { Length: > 0 } name) return name;
        return Host.Email ?? "You";
    }

    void AddComment()
    {
        var text = (_commentBox.Text ?? "").Trim();
        if (text.Length == 0 || Task is not { } task) return;
        var list = new JsonArray();
        foreach (var existing in Row.ListOf(task["comments"])) list.Add(existing?.DeepClone());
        list.Add(new JsonObject { ["id"] = Rec.NewId(), ["text"] = text, ["createdAt"] = Wire.Instant(DateTimeOffset.UtcNow), ["authorId"] = Host.UserId, ["authorName"] = AuthorName() });
        _commentBox.Text = "";
        _ = Actions.PatchAsync(task, new JsonObject { ["comments"] = list }, "Added comment");
    }

    string? _editingComment;

    /// <summary>A comment is the person's own when it carries their id, or (an older local one) their name or "You".</summary>
    bool IsOwnComment(JsonObject comment)
    {
        if (comment.StrOr("authorId") is { Length: > 0 } author) return string.Equals(author, Host.UserId, StringComparison.OrdinalIgnoreCase);
        var who = comment.StrOr("authorName");
        return who.Length == 0 || who == "You" || who == AuthorName();
    }

    void BeginEditComment(string id) { _editingComment = id; RefreshSections(); }

    /// <summary>The inline editor: Enter saves, Shift+Enter breaks a line, Esc cancels.</summary>
    Control CommentEditor(JsonObject comment, string id)
    {
        var box = new TextBox { Text = comment.StrOr("text"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 36, Tag = "commentEdit" };
        Avalonia.Automation.AutomationProperties.SetName(box, "Edit comment");
        void Save()
        {
            var text = (box.Text ?? "").Trim();
            if (text.Length == 0 || text == comment.StrOr("text")) { Cancel(); return; }
            SaveEditedComment(id, text);
        }
        void Cancel() { _editingComment = null; RefreshSections(); }
        box.AddHandler(InputElement.KeyDownEvent, (object? _, KeyEventArgs e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Cancel(); }
            else if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { e.Handled = true; Save(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        box.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => { box.Focus(); box.CaretIndex = (box.Text ?? "").Length; });
        var hint = K.Text("Enter to save, Esc to cancel", "meta", "TextSecondary");
        return K.Stack(4, box, hint);
    }

    /// <summary><paramref name="key"/> is <see cref="ItemList.Key"/>: the comment's id, or its position when it has none, so one id-less comment never stands for all of them.</summary>
    void SaveEditedComment(string key, string text)
    {
        _editingComment = null;
        if (Task is not { } task) { RefreshSections(); return; }
        var (id, index) = ItemList.Split(key);
        var list = ItemList.Edit(task["comments"], id, index, o => { o["text"] = text; o["editedAt"] = Wire.Instant(DateTimeOffset.UtcNow); });
        _ = Actions.PatchAsync(task, new JsonObject { ["comments"] = list }, "Edited comment");
        RefreshSections();
    }

    void DeleteComment(string key)
    {
        if (Task is not { } task) return;
        var (id, index) = ItemList.Split(key);
        var list = ItemList.Without(task["comments"], id, index);
        _ = Actions.PatchAsync(task, new JsonObject { ["comments"] = list }, "Deleted comment");
    }

    // ---- Images in comments (Mac: CommentEditor.pasteImage; the file drop is a Windows addition) ----

    /// <summary>Adds a comment carrying the image, as the Mac does on paste: the thread shows its thumbnail and a click opens the preview.</summary>
    internal bool AttachCommentImage(CommentImageData image)
    {
        if (Task is not { } task || !CommentsAvailable) return false;
        try
        {
            var attachment = CommentImages.Attachment(image.Data, image.Name, image.Type);
            var list = new JsonArray();
            foreach (var existing in Row.ListOf(task["comments"])) list.Add(existing?.DeepClone());
            list.Add(CommentImages.Comment("", Host.UserId, AuthorName(), attachment));
            _ = Actions.PatchAsync(task, new JsonObject { ["comments"] = list }, "Added image comment");
            _imageStatus.Text = "Attached " + image.Name;
            _imageStatus.IsVisible = true;
            return true;
        }
        catch (FeatureFailure failure) { Shell.Toast?.Invoke(failure.Message); return false; }
    }

    /// <summary>Ctrl+V in the comment box. Text pastes as usual; a clipboard holding only an image (or image files) attaches it.</summary>
    void OnCommentPaste(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (e is PastingFromClipboardEventArgs { Clipboard: { } clipboard }) _ = PasteImageAsync(clipboard);
    }

    async System.Threading.Tasks.Task PasteImageAsync(Avalonia.Input.Platform.IClipboard clipboard)
    {
        try
        {
            if (await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard) is { Length: > 0 }) return;
            if (await CommentImageSupport.ReadClipboardAsync(clipboard) is { } image) AttachCommentImage(image);
        }
        catch (FeatureFailure failure) { Shell.Toast?.Invoke(failure.Message); }
        catch (Exception) { Shell.Toast?.Invoke("This clipboard image could not be read."); }
    }

    static void OnCommentDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    async void OnCommentDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files is null || files.Length == 0) return;
        e.Handled = true;
        try
        {
            if (await CommentImageSupport.FirstImageFileAsync(files) is { } image) AttachCommentImage(image);
            else Shell.Toast?.Invoke("Drop a PNG, JPEG, GIF, BMP or WebP image to attach it.");
        }
        catch (FeatureFailure failure) { Shell.Toast?.Invoke(failure.Message); }
        catch (Exception) { Shell.Toast?.Invoke("This image could not be read."); }
    }

    void FocusCommentField() { if (SharedTask) FocusConversationField(); else _commentBox.Focus(); }
}
