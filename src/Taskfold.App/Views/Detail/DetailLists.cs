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
    bool _dependenciesOpen;
    bool _showAllComments;
    readonly bool _forceComments;
    readonly TextBox _subtaskBox = new() { Watermark = "Add subtask" };
    readonly TextBox _blockerBox = new() { Watermark = "Add a blocker: search your tasks" };
    readonly TextBox _waitingBox = new() { Watermark = "Waiting on someone or something" };
    readonly TextBox _commentBox = new() { Watermark = "Write a comment", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 56 };

    readonly TextBlock _imageStatus = new() { IsVisible = false, Classes = { "meta", "secondary" } };

    public TaskDetailView(string id, bool forceComments) : this(id) { _forceComments = forceComments; Refresh(); }

    bool CommentsAvailable => (_forceComments || Host.Mode == AccountMode.Cloud) && !SharedTask && !Team.IsTeam;

    void RefreshSections() { foreach (var s in _sections) s.Last = "\u0000"; Refresh(); }

    static Control SectionHeader(string title, string? trailing = null)
    {
        var left = K.Text(title, "sectionHeader", wrap: false);
        if (trailing is null) { left.Margin = new Thickness(0, 8, 0, 0); return left; }
        // The plain count style (as on the Mac): regular weight, tabular digits, tertiary, right after the title.
        var summary = K.Text(trailing, "meta", "TextSecondary", Weight.Normal, wrap: false);
        summary.FontFeatures = Avalonia.Media.FontFeatureCollection.Parse("tnum");
        left.VerticalAlignment = VerticalAlignment.Center;
        summary.VerticalAlignment = VerticalAlignment.Center;
        var row = K.Wrap(6, left, summary);
        row.Margin = new Thickness(0, 8, 0, 0);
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
        _subtaskBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            var text = (_subtaskBox.Text ?? "").Trim();
            if (text.Length == 0 || Task is not { } parent) return;
            var defaults = new JsonObject { ["parent_id"] = _id };
            if (parent.StrOr("project_id").Length > 0) defaults["project_id"] = parent.StrOr("project_id");
            if (parent.StrOr("section_id").Length > 0) defaults["section_id"] = parent.StrOr("section_id");
            _subtaskBox.Text = "";
            _ = Actions.AddAsync(text, defaults);
        };
        var host = K.Stack(6, header, list, _subtaskBox);
        AddSection(host,
            t => string.Join("|", new TaskTree(Host.Rows("tasks")).Children(_id).Select(c => string.Join(",", c.Id(), c.StrOr("title"), c.Bool("completed"), c.Int("priority", 4), c.Double("child_order")))),
            task =>
            {
                var tree = new TaskTree(Host.Rows("tasks"));
                var kids = tree.Children(_id);
                var (done, total) = tree.DirectChildProgress(_id);
                header.Content = SectionHeader("Subtasks", total == 0 ? null : $"{done} of {total}");
                _subtaskBox.IsVisible = tree.Depth(_id) < TaskTree.MaximumAncestors - 1;
                list.Children.Clear();
                for (var i = 0; i < kids.Count; i++)
                {
                    var kid = kids[i];
                    var id = kid.Id();
                    var previous = i > 0 ? kids[i - 1].Id() : null;
                    var next = i < kids.Count - 1 ? kids[i + 1].Id() : null;
                    var ring = new CheckRing { Diameter = 16, Priority = kid.Int("priority", 4), IsChecked = kid.Bool("completed"), IsHeading = kid.Bool("is_heading"), VerticalAlignment = VerticalAlignment.Center };
                    ring.Toggled += (_, _) => { if (Host.Find("tasks", id) is { } live) _ = Actions.ToggleAsync(live); };
                    var title = new Button { Content = K.Text(kid.StrOr("title").Length == 0 ? "Untitled task" : kid.StrOr("title"), null, wrap: false) };
                    title.Classes.Add("pick"); title.HorizontalContentAlignment = HorizontalAlignment.Left;
                    if (kid.Bool("completed")) { ((TextBlock)title.Content).TextDecorations = TextDecorations.Strikethrough; ((TextBlock)title.Content).Opacity = 0.5; }
                    ToolTip.SetTip(title, "Open subtask");
                    title.Click += (_, _) => Shell.OpenTask?.Invoke(id);
                    var up = K.IconBtn(Symbol.ChevronUp, "Move up", () => Reorder(id, previous is null ? null : TreePosition.Before(previous)), 12); if (previous is null) { up.Opacity = 0; up.IsHitTestVisible = false; up.Focusable = false; }
                    var down = K.IconBtn(Symbol.ChevronDown, "Move down", () => Reorder(id, TreePosition.After(next!)), 12); if (next is null) { down.Opacity = 0; down.IsHitTestVisible = false; down.Focusable = false; }
                    var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 4 };
                    grid.Children.Add(ring);
                    Grid.SetColumn(title, 1); grid.Children.Add(title);
                    Grid.SetColumn(up, 2); grid.Children.Add(up);
                    Grid.SetColumn(down, 3); grid.Children.Add(down);
                    var row = new Border { Child = grid, Tag = id, BorderThickness = new Thickness(0, 2, 0, 2), BorderBrush = Brushes.Transparent, Background = Brushes.Transparent };
                    AttachSubtaskDrag(row, list);
                    list.Children.Add(row);
                }
            });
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
            host.IsVisible = show;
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
            if (candidates.Parent is null) { body.Children.Add(_blockerBox); body.Children.Add(candidates); }
            else { body.Children.Add(_blockerBox); body.Children.Add(candidates); }
            body.Children.Add(K.Text("Waiting on", "sectionHeader"));
            body.Children.Add(_waitingBox);
            if (!_waitingBox.IsFocused && _waitingBox.Text != waiting) _waitingBox.Text = waiting;
            if (blocking.Count > 0)
            {
                body.Children.Add(K.Text("Blocking", "sectionHeader"));
                foreach (var t in blocking) body.Children.Add(K.Text("• " + t.StrOr("title"), null, wrap: false));
            }
        });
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

    // ---- Attachments (read only: there is no upload path yet) ----

    string AttachmentsSignature(JsonObject t) => (t["attachments"]?.ToJsonString() ?? "") + (TaskFilesView.TargetOf(t, Host) is null ? "" : "|team");

    void BuildAttachments(StackPanel panel, JsonObject task)
    {
        var items = Row.ListOf(task["attachments"]).OfType<JsonObject>().ToList();
        var files = TaskFilesView.TargetOf(task, Host);
        if (items.Count == 0 && files is null) return;
        panel.Spacing = 4;
        panel.Children.Add(SectionHeader("Attachments"));
        if (files is not null && Host.Mode == AccountMode.Cloud && TaskAttachmentsPanel.Build(task, Host) is { } shared) { panel.Children.Add(shared); return; }
        foreach (var item in items)
        {
            var size = item.Long("size") is { } bytes ? Size(bytes) : "";
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,Auto") };
            grid.Children.Add(new SymbolIcon { Symbol = Symbol.Attach, FontSize = 14, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
            var name = K.Text(item.StrOr("name", "Attachment"), null, wrap: false); Grid.SetColumn(name, 1); grid.Children.Add(name);
            var meta = K.Text(size, "meta", "TextSecondary", wrap: false); Grid.SetColumn(meta, 2); grid.Children.Add(meta);
            panel.Children.Add(grid);
        }
    }

    static string Size(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1024 * 1024 ? (bytes / 1024.0).ToString("0.#", CultureInfo.CurrentCulture) + " KB" : (bytes / 1048576.0).ToString("0.#", CultureInfo.CurrentCulture) + " MB";

    // ---- Comments (the task's inline comments, as the Mac writes them; hidden in local mode) ----

    void BuildCommentsSection()
    {
        var body = new StackPanel { Spacing = 6 };
        var thread = new StackPanel { Spacing = 12 };
        var post = K.Btn("Add comment", AddComment);
        post.HorizontalAlignment = HorizontalAlignment.Right;
        post.IsEnabled = false;
        _commentBox.TextChanged += (_, _) => post.IsEnabled = !string.IsNullOrWhiteSpace(_commentBox.Text);
        _commentBox.KeyDown += (_, e) => { if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control) { AddComment(); e.Handled = true; } };
        // Pasting an image attaches it to a new comment (the Mac's CommentEditor); dropping an image file does the same.
        _commentBox.PastingFromClipboard += OnCommentPaste;
        _commentBox.TextChanged += (_, _) => { if (_imageStatus.IsVisible) _imageStatus.IsVisible = false; };
        _commentBox.Tag = "commentBox";
        ToolTip.SetTip(_commentBox, "Paste an image with Ctrl+V to attach it");
        DragDrop.SetAllowDrop(_commentBox, true);
        _commentBox.AddHandler(DragDrop.DragOverEvent, OnCommentDragOver, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _commentBox.AddHandler(DragDrop.DropEvent, OnCommentDrop, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var header = new ContentControl();
        body.Children.Add(header); body.Children.Add(thread); body.Children.Add(_commentBox); body.Children.Add(_imageStatus); body.Children.Add(post);

        AddSection(body, t => (CommentsAvailable ? "on" : "off") + (t["comments"]?.ToJsonString() ?? "") + _showAllComments, task =>
        {
            if (!CommentsAvailable) return;
            var comments = Row.ListOf(task["comments"]).OfType<JsonObject>().ToList();
            header.Content = SectionHeader("Comments", comments.Count > 0 ? comments.Count.ToString(CultureInfo.InvariantCulture) : null);
            thread.Children.Clear();
            var visible = _showAllComments || comments.Count <= 2 ? comments : comments.Skip(comments.Count - 2).ToList();
            foreach (var comment in visible)
            {
                var id = comment.StrOr("id");
                var who = comment.StrOr("authorName").Length == 0 ? "Comment" : comment.StrOr("authorName");
                var when = Wire.ParseInstant(comment.Str("createdAt")) is { } at ? "  ·  " + at.ToLocalTime().ToString("d MMM, h:mm tt", CultureInfo.CurrentCulture) : "";
                var top = K.Split(K.Text(who + when, "meta", "TextSecondary", wrap: false), K.IconBtn(Symbol.Dismiss, "Delete comment", () => DeleteComment(id)));
                var text = K.Text(comment.StrOr("text"), null);
                text.SetValue(SelectableTextBlock.SelectionBrushProperty, K.Brush("SelectionFill"));
                var entry = K.Stack(2, top);
                if (comment.StrOr("text").Length > 0) entry.Children.Add(text);
                if (CommentImages.AttachmentOf(comment) is { } attachment) entry.Children.Add(CommentImageSupport.Thumbnail(attachment));
                thread.Children.Add(entry);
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

    void DeleteComment(string id)
    {
        if (Task is not { } task) return;
        var list = new JsonArray();
        foreach (var existing in Row.ListOf(task["comments"])) if (existing is JsonObject o && o.StrOr("id") == id) continue; else list.Add(existing?.DeepClone());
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
