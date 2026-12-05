using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// Audio comments in the task detail: one section holding <see cref="AudioCommentsPanel"/> (see there for the behaviour). On a shared task the
/// conversation timeline already lists the published comments, so the section only offers recording; elsewhere it lists them too.
/// </summary>
public sealed partial class TaskDetailView
{
    string? _audioKey, _audioPanelKey; bool _audioOffered;

    bool AudioOffered(JsonObject task)
    {
        var key = task.Id() + "|" + task.StrOr("task_generation") + "|" + task.StrOr("project_id") + "|" + (Host.Engine?.Boundary is null) + "|" + CloudServices.Available;
        if (key != _audioKey) { _audioKey = key; _audioOffered = AudioAccess.For(task, Host) is not null; }
        return _audioOffered;
    }

    void BuildAudioComments()
    {
        var body = new StackPanel { Spacing = 6 };
        var holder = new ContentControl();
        body.Children.Add(SectionHeader("Audio comments")); body.Children.Add(holder);
        AudioCommentsService.Shared.Changed += () => Dispatcher.UIThread.Post(() => { if (SharedTask) RefreshSections(); });
        AddSection(body, t => AudioOffered(t) ? "on|" + t.Id() + "|" + t.StrOr("task_generation") + "|" + t.StrOr("project_id") + "|" + SharedTask : "off", task =>
        {
            // The panel owns an in-progress recording, so it is only rebuilt when the task it belongs to changes.
            var key = task.Id() + "|" + task.StrOr("task_generation") + "|" + task.StrOr("project_id") + "|" + ConversationApplies(task);
            if (key == _audioPanelKey && holder.Content is not null) return;
            _audioPanelKey = key;
            holder.Content = AudioOffered(task)
                ? AudioCommentsPanel.Build(task, Host, new AudioPanelSeams
                {
                    ShowList = !ConversationApplies(task),
                    Who = (t, a) => a is null ? "Former member" : string.Equals(a, Host.UserId, StringComparison.OrdinalIgnoreCase) ? "You" : MemberDirectory.NameOf(t.StrOr("project_id"), a, Host) ?? "Someone",
                })
                : null;
        }, show: () => Task is { } t && AudioOffered(t));
    }
}
