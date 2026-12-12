using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Mentions;

/// <summary>
/// The Mentions section: comments in shared projects that mention you, unread first, with read/unread marks. Reads through the Core conversation
/// client; shown in the sidebar only while something is unread, as on the Mac.
/// </summary>
public sealed class MentionsView : UserControl
{
    readonly StackPanel _body = new() { Spacing = 12, Margin = new Thickness(28, 20), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Center };
    bool _unreadOnly = true;
    bool _loading;
    string _message = "";

    public MentionsView()
    {
        Content = new ScrollViewer { Content = _body };
        AttachedToVisualTree += (_, _) => { MentionState.Changed += OnChanged; _ = Load(false); };
        DetachedFromVisualTree += (_, _) => MentionState.Changed -= OnChanged;
        Render();
    }

    void OnChanged() => Dispatcher.UIThread.Post(Render);

    async Task Load(bool earlier)
    {
        if (!CloudServices.Available) { Render(); return; }
        _loading = true; _message = ""; Render();
        try { await ConversationService.Shared.RefreshInboxAsync(_unreadOnly, earlier); await MentionState.RefreshAsync(AppHost.Current, force: true); }
        catch (Exception e) { _message = CloudServices.Say(e); }
        _loading = false;
        Dispatcher.UIThread.Post(Render);
    }

    async Task Mark(Taskfold.Core.SharedMention mention, bool read)
    {
        try
        {
            var reply = await ConversationService.Shared.MarkAsync(mention, read);
            _message = reply.Status == SharedCommentStatus.Saved ? "" : reply.Status == SharedCommentStatus.Conflict ? "This mention changed elsewhere. It was refreshed." : "This mention is no longer available.";
            await MentionState.RefreshAsync(AppHost.Current, force: true);
        }
        catch (Exception e) { _message = CloudServices.Say(e); }
        Dispatcher.UIThread.Post(Render);
    }

    void Render()
    {
        _body.Children.Clear();
        _body.Children.Add(Ui.Text("Mentions", "screenTitle"));
        if (!CloudServices.Available)
        {
            _body.Children.Add(Ui.Card(Ui.Row("Mention people in your projects", "Sign in to use shared conversations and Mentions. Comments on private tasks stay on the task.")));
            return;
        }
        var unread = MentionState.Unread;
        var tabs = Ui.Segmented([("Unread", "unread"), ("All", "all")], _unreadOnly ? "unread" : "all", v => { _unreadOnly = v == "unread"; _ = Load(false); });
        var refresh = Ui.Action(_loading ? "Checking…" : "Refresh", () => _ = Load(false), "ghost", !_loading, FluentIcons.Common.Symbol.ArrowClockwise);
        ToolTip.SetTip(refresh, "Check for new mentions");
        var count = Ui.Text(unread > 0 ? unread + " unread" : "No unread mentions", "secondary", false);
        count.FontSize = 12; count.VerticalAlignment = VerticalAlignment.Center;
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 8 };
        bar.Children.Add(tabs);
        Grid.SetColumn(refresh, 1); bar.Children.Add(refresh);
        Grid.SetColumn(count, 3); bar.Children.Add(count);
        _body.Children.Add(bar);
        if (_message.Length > 0) { var m = Ui.Note(_message); m.Res(TextBlock.ForegroundProperty, "Danger"); _body.Children.Add(m); }
        var items = ConversationService.Shared.Inbox(_unreadOnly);
        if (items.Count == 0 && !_loading)
        {
            _body.Children.Add(Ui.Card(Ui.Row(_unreadOnly ? "No unread mentions here" : "No mentions here yet", "Mentions from your project teammates appear here. Refresh to check for new ones.")));
            return;
        }
        foreach (var (mention, comment) in items) _body.Children.Add(Card(mention, comment));
        if (ConversationService.Shared.InboxHasMore(_unreadOnly)) _body.Children.Add(Ui.Action("Load earlier mentions", () => _ = Load(true)));
    }

    Control Card(Taskfold.Core.SharedMention mention, SharedComment? comment)
    {
        var stack = new StackPanel { Spacing = 4 };
        if (comment is null)
        {
            stack.Children.Add(Ui.Text("This mention is no longer available.", "secondary"));
            return Ui.Card(Ui.Body(stack));
        }
        var host = AppHost.Current;
        var who = comment.AuthorId is null ? "Former member" : MemberDirectory.NameOf(comment.ProjectId, comment.AuthorId, host) ?? "Someone";
        var when = Wire.ParseInstant(comment.Row.Str("created_at")) is { } at ? "  ·  " + at.ToLocalTime().ToString("d MMM, h:mm tt", CultureInfo.CurrentCulture) : "";
        var task = host.Find("tasks", comment.TaskId);
        var author = Ui.Text(who + when, "sectionHeader");
        author.FontWeight = mention.IsRead ? FontWeight.Normal : FontWeight.SemiBold;
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (!mention.IsRead) head.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center }.Res(Avalonia.Controls.Shapes.Shape.FillProperty, "Crimson"));
        head.Children.Add(author);
        stack.Children.Add(head);
        if (task is not null) stack.Children.Add(Ui.Note("On “" + task.StrOr("title") + "”"));
        stack.Children.Add(Ui.Text(comment.Body, null));
        var open = Ui.Action("Open task", () => Shell.OpenTask?.Invoke(comment.TaskId), "primary", task is not null);
        var toggle = Ui.Action(mention.IsRead ? "Mark unread" : "Mark read", () => _ = Mark(mention, !mention.IsRead));
        stack.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0), Children = { open, toggle } });
        return Ui.Card(Ui.Body(stack));
    }
}
