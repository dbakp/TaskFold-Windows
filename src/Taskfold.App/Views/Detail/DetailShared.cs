using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;
using Weight = Avalonia.Media.FontWeight;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// The parts of the detail editor that only exist for shared projects: the assignee row (members of the project) and the shared conversation
/// (comments with authors and mentions, over the Core conversation client). Tasks of private projects keep the inline comments.
/// </summary>
public sealed partial class TaskDetailView
{
    readonly TextBox _convBox = new() { Watermark = "Write a comment", AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MinHeight = 56 };
    readonly HashSet<string> _convMentions = new();
    readonly Dictionary<string, DateTimeOffset> _convLoaded = new();
    SharedComment? _convEditing;
    string _convMessage = "";
    bool _convBusy;
    int _convVersion;

    // ---- Which tasks are shared ----

    bool SharedProject(JsonObject task) => task.StrOr("project_id") is { Length: > 0 } pid && Host.Find("projects", pid) is { } p && MemberDirectory.IsShared(p, Host.Snapshot, Host.UserId);

    bool AssigneeAvailable(JsonObject task) => !task.Bool("is_heading") && SharedProject(task);

    bool ConversationApplies(JsonObject task) => CloudServices.Available && !task.Bool("is_heading") && ConversationService.CanDiscuss(task) && SharedProject(task);

    bool SharedTask => Task is { } t && ConversationApplies(t);

    string SharedSignature(JsonObject task)
        => (AssigneeAvailable(task) ? "a" + string.Join(",", MemberDirectory.Members(task.StrOr("project_id"), Host).Select(m => m.Id() + m.StrOr("display_name"))) : "-")
         + "|" + task.StrOr("assigned_to");

    // ---- Assignee ----

    string AssigneeName(JsonObject task)
    {
        var person = task.StrOr("assigned_to");
        if (person.Length == 0) return "";
        if (string.Equals(person, Host.UserId, StringComparison.OrdinalIgnoreCase)) return "You";
        return MemberDirectory.NameOf(task.StrOr("project_id"), person, Host) ?? ProjectCollaboration.UnknownAssignee;
    }

    void AddAssigneeRow(StackPanel panel, JsonObject task)
    {
        if (Team.IsTeam) { TeamAssigneeRow(panel, task); return; }
        if (!AssigneeAvailable(task)) return;
        var assigned = task.StrOr("assigned_to").Length > 0;
        if (!assigned && !_revealed.Contains("assignee")) return;
        panel.Children.Add(PropRow("assignee", "Assignee", assigned ? Value(AssigneeName(task)) : Value("Unassigned", true), _open == "assignee" ? AssigneeEditor(task) : null));
    }

    void AddAssigneeMenuItem(MenuFlyout menu, Func<string, Symbol, Action, MenuItem> item)
    {
        if (Team.IsTeam)
        {
            if (Task is { } shared && !shared.Bool("is_heading") && shared.StrOr("assigned_to").Length == 0 && !_revealed.Contains("assignee")) menu.Items.Add(item("Assignee", Symbol.PersonAdd, OpenTeamAssignee));
            return;
        }
        if (Task is { } task && AssigneeAvailable(task) && task.StrOr("assigned_to").Length == 0 && !_revealed.Contains("assignee"))
            menu.Items.Add(item("Assignee", Symbol.PersonAdd, () => { _revealed.Add("assignee"); _open = "assignee"; Refresh(); }));
    }

    Control AssigneeEditor(JsonObject task)
    {
        var panel = K.Stack(2);
        var current = task.StrOr("assigned_to");
        void Choice(string id, string name, string? detail = null)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*,Auto") };
            grid.Children.Add(new SymbolIcon { Symbol = id.Length == 0 ? Symbol.PersonProhibited : Symbol.Person, FontSize = 15, Foreground = K.Brush("TextSecondary") });
            var text = K.Text(name + (detail is null ? "" : "  ·  " + detail), null, wrap: false); Grid.SetColumn(text, 1); grid.Children.Add(text);
            if (string.Equals(current, id, StringComparison.OrdinalIgnoreCase)) { var tick = new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 14, Foreground = K.Brush("Accent") }; Grid.SetColumn(tick, 2); grid.Children.Add(tick); }
            var button = new Button { Content = grid }; button.Classes.Add("pick");
            button.Click += async (_, _) => { _open = null; await AssignAsync(task, id); };
            panel.Children.Add(button);
        }
        Choice("", "Unassigned");
        foreach (var m in MemberDirectory.Members(task.StrOr("project_id"), Host))
            Choice(m.Id(), string.Equals(m.Id(), Host.UserId, StringComparison.OrdinalIgnoreCase) ? "You" : m.StrOr("display_name"));
        panel.Children.Add(K.Text("Only people in this project appear here.", "meta", "TextSecondary"));
        if (_assignMessage.Length > 0) panel.Children.Add(K.Text(_assignMessage, "meta", "Crimson"));
        return panel;
    }

    string _assignMessage = "";

    /// <summary>Assigns (or clears) through the fenced edit: the server checks the task is still in the same project and generation.</summary>
    async Task AssignAsync(JsonObject task, string person)
    {
        _assignMessage = "";
        try
        {
            var change = new Mutation
            {
                Table = "tasks", RecordId = task.Id(), Method = Mutation.Patch,
                Fields = new JsonObject { ["assigned_to"] = person.Length == 0 ? null : person },
                Baseline = new JsonObject { ["assigned_to"] = task["assigned_to"]?.DeepClone() },
            };
            var writes = ProjectCollaboration.AssignmentMutations(change, task);
            if (!await Actions.SendAsync(writes)) _assignMessage = "Could not save the assignment.";
        }
        catch (InvalidOperationException e) { _assignMessage = e.Message; }
        Refresh();
    }

    // ---- Shared conversation ----

    void BuildSharedConversation()
    {
        var body = new StackPanel { Spacing = 6 };
        var header = new ContentControl();
        var thread = new StackPanel { Spacing = 8 };
        var chips = new WrapPanel { Orientation = Orientation.Horizontal };
        var status = K.Text("", "meta", "Crimson");
        var post = K.Btn("Add comment", () => _ = PostConversation());
        var cancel = K.Btn("Cancel edit", () => { _convEditing = null; _convBox.Text = ""; _convMentions.Clear(); RefreshSections(); });
        post.HorizontalAlignment = HorizontalAlignment.Right; cancel.HorizontalAlignment = HorizontalAlignment.Right;
        _convBox.TextChanged += (_, _) => post.IsEnabled = !_convBusy && !string.IsNullOrWhiteSpace(_convBox.Text);
        _convBox.KeyDown += (_, e) => { if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control) { _ = PostConversation(); e.Handled = true; } };
        post.IsEnabled = false;
        var buttons = K.Wrap(6, cancel, post); buttons.HorizontalAlignment = HorizontalAlignment.Right;
        body.Children.Add(header); body.Children.Add(thread); body.Children.Add(_convBox); body.Children.Add(chips); body.Children.Add(status); body.Children.Add(buttons);

        AddSection(body, t => !ConversationApplies(t) ? "off" : "on|" + _convVersion + "|" + _convBusy + "|" + _convMessage + "|" + _convEditing?.Id + "|" + string.Join(",", _convMentions.Order())
            + "|" + string.Join(",", ConversationService.Shared.Comments(t).Select(c => c.Id + ":" + c.Revision + ":" + c.IsDeleted)) + "|" + ConversationService.Shared.HasEarlier(t) + "|" + SharedSignature(t) + "|" + AudioCommentsService.Shared.Version, task =>
        {
            if (!ConversationApplies(task)) return;
            EnsureConversation(task);
            var all = ConversationService.Shared.Comments(task);
            var entries = ConversationTimelineEntry.Merge(all, AudioCommentsService.Shared.Timeline(task), CloudServices.Account, task.Id(), task.StrOr("task_generation"), task.StrOr("project_id"));
            header.Content = SectionHeader("Comments", entries.Count > 0 ? entries.Count.ToString(CultureInfo.InvariantCulture) : null);
            thread.Children.Clear();
            if (ConversationService.Shared.HasEarlier(task)) thread.Children.Add(K.Btn("Show earlier comments", () => _ = LoadConversation(task, earlier: true), "link"));
            foreach (var entry in entries) thread.Children.Add(entry.Text is not null ? CommentRow(task, entry.Text) : AudioRow(task, entry.Audio!));
            status.Text = _convMessage; status.IsVisible = _convMessage.Length > 0;
            post.Content = _convEditing is null ? "Add comment" : "Save"; post.IsEnabled = !_convBusy && !string.IsNullOrWhiteSpace(_convBox.Text);
            cancel.IsVisible = _convEditing is not null;
            chips.Children.Clear();
            foreach (var m in MemberDirectory.Members(task.StrOr("project_id"), Host).Where(m => !string.Equals(m.Id(), Host.UserId, StringComparison.OrdinalIgnoreCase)))
            {
                var id = m.Id().ToLowerInvariant();
                var chip = new Avalonia.Controls.Primitives.ToggleButton { Content = "@" + m.StrOr("display_name"), IsChecked = _convMentions.Contains(id), Margin = new Thickness(0, 0, 4, 4) };
                chip.Classes.Add("quiet"); chip.Classes.Add("small");
                chip.IsCheckedChanged += (_, _) => { if (chip.IsChecked == true) _convMentions.Add(id); else _convMentions.Remove(id); };
                chips.Children.Add(chip);
            }
            if (chips.Children.Count > 0) chips.Children.Insert(0, new TextBlock { Text = "Mention: ", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 4, 4), Foreground = K.Brush("TextSecondary") });
        }, show: () => SharedTask);
    }

    Control AudioRow(JsonObject task, TimelineAudio audio)
    {
        if (AudioAccess.For(task, Host) is not { } access || AudioCommentsService.Shared.Find(task, audio.Id) is not { } remote) return new Border();
        var who = remote.Author is null ? "Former member" : string.Equals(remote.Author, Host.UserId, StringComparison.OrdinalIgnoreCase) ? "You" : MemberDirectory.NameOf(task.StrOr("project_id"), remote.Author, Host) ?? "Someone";
        return AudioCommentRows.Row(task, remote, access, CloudServices.Account, new AudioPanelSeams(), who);
    }

    Control CommentRow(JsonObject task, SharedComment comment)
    {
        var mine = string.Equals(comment.AuthorId, Host.UserId, StringComparison.OrdinalIgnoreCase);
        var who = comment.AuthorId is null ? "Former member" : mine ? "You" : MemberDirectory.NameOf(task.StrOr("project_id"), comment.AuthorId, Host) ?? "Someone";
        var when = Wire.ParseInstant(comment.Row.Str("created_at")) is { } at ? "  ·  " + at.ToLocalTime().ToString("d MMM, h:mm tt", CultureInfo.CurrentCulture) : "";
        var edited = comment.Revision > 1 ? "  ·  edited" : "";
        var actions = K.Wrap(0);
        if (mine)
        {
            actions.Children.Add(K.IconBtn(Symbol.Edit, "Edit comment", () => { _convEditing = comment; _convBox.Text = comment.Body; _convMentions.Clear(); foreach (var m in comment.MentionIds) _convMentions.Add(m); RefreshSections(); _convBox.Focus(); }, 11));
            actions.Children.Add(K.IconBtn(Symbol.Dismiss, "Delete comment", () => _ = DeleteConversation(task, comment)));
        }
        var top = K.Split(K.Text(who + when + edited, "chip", "TextSecondary", wrap: false), actions);
        var text = K.Text(comment.Body, null);
        return K.Stack(0, top, text);
    }

    void EnsureConversation(JsonObject task)
    {
        var key = task.Id().ToLowerInvariant() + task.StrOr("task_generation");
        if (_convLoaded.TryGetValue(key, out var at) && DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(45)) return;
        _convLoaded[key] = DateTimeOffset.UtcNow;
        _ = LoadConversation(task, earlier: false);
        if (AudioAccess.For(task, Host) is { } audio) _ = AudioCommentsService.Shared.RefreshAsync(task, audio.Target);
    }

    async Task LoadConversation(JsonObject task, bool earlier)
    {
        try { await ConversationService.Shared.RefreshAsync(task, earlier); _convMessage = ""; }
        catch (Exception e) { _convMessage = CloudServices.Say(e); }
        _convVersion++;
        Dispatcher.UIThread.Post(RefreshSections);
    }

    async Task PostConversation()
    {
        if (Task is not { } task || _convBusy) return;
        var text = (_convBox.Text ?? "").Trim();
        if (text.Length == 0) return;
        _convBusy = true; _convMessage = ""; RefreshSections();
        try
        {
            var reply = await ConversationService.Shared.WriteAsync(task, text, _convMentions.ToList(), _convEditing);
            if (reply.Status == SharedCommentStatus.Saved) { _convBox.Text = ""; _convMentions.Clear(); _convEditing = null; }
            else _convMessage = ConversationWording.For(reply.Status);
        }
        catch (Exception e) { _convMessage = CloudServices.Say(e); }
        _convBusy = false; _convVersion++;
        Dispatcher.UIThread.Post(RefreshSections);
    }

    async Task DeleteConversation(JsonObject task, SharedComment comment)
    {
        _convMessage = "";
        try
        {
            var reply = await ConversationService.Shared.RemoveAsync(task, comment);
            if (reply.Status != SharedCommentStatus.Saved) _convMessage = ConversationWording.For(reply.Status);
        }
        catch (Exception e) { _convMessage = CloudServices.Say(e); }
        _convVersion++;
        Dispatcher.UIThread.Post(RefreshSections);
    }

    void FocusConversationField() => _convBox.Focus();
}
