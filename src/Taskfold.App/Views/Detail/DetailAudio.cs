using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// Audio comments in the task detail: the mic in the comment composer starts a recording, and <see cref="AudioCommentsPanel"/> (see there for the
/// behaviour, here in its compact form) shows the published comments and the recording as it goes, right above the composer. On a shared task the
/// conversation timeline already lists the published comments, so the panel only offers recording; elsewhere it lists them too.
/// </summary>
public sealed partial class TaskDetailView
{
    string? _audioKey, _audioPanelKey; bool _audioOffered;
    readonly ContentControl _audioSlotPersonal = new(), _audioSlotShared = new(), _audioSlotAlone = new();
    AudioCommentsPanel? _audioPanel;

    /// <summary>The audio panel that is on screen (null when the task cannot carry audio comments); the self test drives it.</summary>
    internal AudioCommentsPanel? AudioPanel => _audioPanel;

    /// <summary>Previews and self tests supply the panel (over scripted devices) instead of the account's own.</summary>
    internal static Func<JsonObject, AudioCommentsPanel?>? AudioPanelFactory;

    bool AudioOffered(JsonObject task)
    {
        if (AudioPanelFactory is not null) return true;
        var key = task.Id() + "|" + task.StrOr("task_generation") + "|" + task.StrOr("project_id") + "|" + (Host.Engine?.Boundary is null) + "|" + CloudServices.Available;
        if (key != _audioKey) { _audioKey = key; _audioOffered = AudioAccess.For(task, Host) is not null; }
        return _audioOffered;
    }

    /// <summary>The mic buttons of the composers: shown when the task can carry audio, ready when nothing else is being recorded or sent.</summary>
    void RefreshMics()
    {
        var ready = _audioPanel is { CanRecordNow: true };
        var shown = _audioPanel is { Session: not null };
        foreach (var mic in _mics) { mic.IsVisible = shown; mic.IsEnabled = ready; }
        // A slot with nothing to show takes no room (no gap above the composer).
        foreach (var slot in new[] { _audioSlotPersonal, _audioSlotShared, _audioSlotAlone })
            slot.IsVisible = slot.Content is AudioCommentsPanel { HasContent: true };
    }

    System.Threading.Tasks.Task StartAudioAsync() => _audioPanel is { CanRecordNow: true } panel ? panel.RecordAsync() : System.Threading.Tasks.Task.CompletedTask;

    void BuildAudioComments()
    {
        AudioCommentsService.Shared.Changed += () => Dispatcher.UIThread.Post(() => { if (SharedTask) RefreshSections(); });
        // The panel lives inside whichever comment section is showing; with neither, it stands alone (published comments only).
        AddSection(_audioSlotAlone, t => AudioOffered(t) ? "on|" + t.Id() + "|" + t.StrOr("task_generation") + "|" + t.StrOr("project_id") + "|" + SharedTask + "|" + CommentsAvailable : "off", task =>
        {
            // The panel owns an in-progress recording, so it is only rebuilt when the task it belongs to changes.
            var key = task.Id() + "|" + task.StrOr("task_generation") + "|" + task.StrOr("project_id") + "|" + ConversationApplies(task);
            if (key != _audioPanelKey || _audioPanel is null)
            {
                _audioPanelKey = key;
                _audioPanel = AudioPanelFactory is { } make ? make(task) : AudioOffered(task)
                    ? AudioCommentsPanel.Build(task, Host, new AudioPanelSeams
                    {
                        ShowList = !ConversationApplies(task), Compact = true,
                        Who = (t, a) => a is null ? "Former member" : string.Equals(a, Host.UserId, StringComparison.OrdinalIgnoreCase) ? "You" : MemberDirectory.NameOf(t.StrOr("project_id"), a, Host) ?? "Someone",
                    })
                    : null;
                if (_audioPanel is not null) _audioPanel.Rendered += () => Dispatcher.UIThread.Post(RefreshMics);
            }
            var home = !AudioOffered(task) ? null : SharedTask ? _audioSlotShared : CommentsAvailable ? _audioSlotPersonal : _audioSlotAlone;
            foreach (var slot in new[] { _audioSlotPersonal, _audioSlotShared, _audioSlotAlone })
            {
                if (ReferenceEquals(slot, home)) { if (!ReferenceEquals(slot.Content, _audioPanel)) { DetachAudio(); slot.Content = _audioPanel; } }
                else if (slot.Content is not null && ReferenceEquals(slot.Content, _audioPanel)) slot.Content = null;
            }
            RefreshMics();
        }, show: () => ReferenceEquals(_audioSlotAlone.Content, _audioPanel) && _audioPanel is not null && _audioPanel.HasContent, gap: 20);
        Dispatcher.UIThread.Post(RefreshMics);
    }

    void DetachAudio()
    {
        foreach (var slot in new[] { _audioSlotPersonal, _audioSlotShared, _audioSlotAlone }) if (ReferenceEquals(slot.Content, _audioPanel)) slot.Content = null;
    }
}
