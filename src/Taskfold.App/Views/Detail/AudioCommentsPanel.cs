using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;
using Weight = Avalonia.Media.FontWeight;

namespace Taskfold.App.Views.Detail;

/// <summary>The ports of <see cref="AudioCommentsPanel"/>; previews and self tests replace them.</summary>
public sealed class AudioPanelSeams
{
    public AudioCommentsService Service { get; init; } = AudioCommentsService.Shared;
    public Func<IAudioRecorder> Recorder { get; init; } = AudioDevices.NewRecorder;
    public IAudioDecoder Decoder { get; init; } = IAudioDecoder.ContainerOnly;
    public Func<AudioCommentTarget, AudioCommentPublisher?> Publisher { get; init; } = AudioCommentsService.DefaultPublisher;
    /// <summary>The Mac's TaskfoldAudioPublishingEnabled switch.</summary>
    public Func<bool> PublishingEnabled { get; init; } = () => TeamFeatureFlags.Current.AudioPublishingEnabled;
    /// <summary>The signed-in account (lower-case).</summary>
    public Func<string> Account { get; init; } = () => CloudServices.Account;
    /// <summary>Names an author for a row.</summary>
    public Func<JsonObject, string?, string> Who { get; init; } = (_, author) => author is null ? "Former member" : "Someone";
    /// <summary>How often the elapsed time is checked while recording.</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>False when the shared conversation timeline already lists the comments.</summary>
    public bool ShowList { get; init; } = true;
    /// <summary>The task editor's form: no heading, no idle Record button (the composer's mic starts a recording) and nothing at all while there is nothing to show.</summary>
    public bool Compact { get; init; }
}

/// <summary>One published audio comment as a timeline or list row: who and when, duration, caption, Play or Stop, and Remove when allowed.</summary>
public static class AudioCommentRows
{
    public static string Clock(double seconds)
    {
        var whole = (int)Math.Round(seconds, MidpointRounding.AwayFromZero);
        return $"{whole / 60}:{whole % 60:00}";
    }

    public static Control Row(JsonObject task, AudioCommentRemote remote, AudioAccess access, string account, AudioPanelSeams seams, string who)
    {
        var service = seams.Service;
        var playing = service.Player().PlayingId == remote.Id;
        var when = Wire.ParseInstant(remote.PublishedAt) is { } at ? at.ToLocalTime().ToString("d MMM, h:mm tt", CultureInfo.CurrentCulture) : "";
        var top = K.Wrap(6, K.Text(who, "chip", "TextPrimary", wrap: false), K.Text(when, "meta", "TextSecondary", wrap: false));
        var play = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
            { new SymbolIcon { Symbol = playing ? Symbol.Stop : Symbol.Play, FontSize = 14 }, new TextBlock { Text = playing ? "Stop" : "Play", VerticalAlignment = VerticalAlignment.Center } } } };
        play.Classes.Add("quiet"); play.Classes.Add("small"); play.MinWidth = 76;
        Avalonia.Automation.AutomationProperties.SetName(play, playing ? "Stop recording playback" : "Play recording");
        play.Click += (_, _) => _ = service.PlayAsync(remote);
        var actions = K.Wrap(4, play);
        if (AudioCommentReadAdmission.MayRemove(remote.Author, account, access.Target, [], access.Role, access.TeamWritable) || remote.Author == account && access.Target.Project is null)
        {
            var remove = K.IconBtn(Symbol.Delete, "Remove audio comment", () => _ = service.RemoveAsync(task, remote));
            Avalonia.Automation.AutomationProperties.SetName(remove, "Remove this audio comment");
            actions.Children.Add(remove);
        }
        else actions.Children.Add(new Border { Width = 26 }); // keeps Play on the same column in every row
        var stack = K.Stack(4, top);
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(new SymbolIcon { Symbol = Symbol.Mic, FontSize = 16, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(K.Text(Clock(remote.Publication.Descriptor.Milliseconds / 1000.0), "meta", "TextPrimary", wrap: false));
        stack.Children.Add(K.Split(line, actions));
        if (remote.Publication.Caption.Length > 0) stack.Children.Add(K.Text(remote.Publication.Caption, null));
        return stack;
    }
}

/// <summary>
/// The audio comments of a task as one self-contained control (the Mac's audio conversation, draft and publication screens, condensed): the
/// published comments with Play and Remove, and, where recording is offered, Record / Stop, review with playback and a caption, "Review who
/// can listen", publishing with a durable same-operation retry, and the status, check and close controls of an unconfirmed send. Recording and
/// playback go through <see cref="IAudioRecorder"/> and <see cref="IAudioPlayer"/>. Team-task recording stays hidden (the Mac's team switch is off).
/// </summary>
public sealed class AudioCommentsPanel : ContentControl
{
    readonly JsonObject _task;
    readonly AudioAccess _access;
    readonly AudioPanelSeams _seams;
    readonly AudioRecordingSession? _session;
    readonly IAudioRecorder? _recorder;
    readonly AudioCommentPublisher? _publisher;
    readonly TextBox _caption = new() { Watermark = "Caption (optional)", AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MinHeight = 56 };
    readonly DispatcherTimer _timer;
    AudioCommentJournal? _journal;
    string _note = "";
    bool _busy, _published;
    int _version;

    /// <summary>The panel for a task, or null when the task cannot carry audio comments.</summary>
    public static AudioCommentsPanel? Build(JsonObject task, AppHost host, AudioPanelSeams? seams = null)
        => AudioAccess.For(task, host) is { } access ? new AudioCommentsPanel(task, access, seams ?? new AudioPanelSeams { Who = (t, a) => a is null ? "Former member" : string.Equals(a, host.UserId, StringComparison.OrdinalIgnoreCase) ? "You" : MemberDirectory.NameOf(t.StrOr("project_id"), a, host) ?? "Someone" }) : null;

    public AudioCommentsPanel(JsonObject task, AudioAccess access, AudioPanelSeams seams)
    {
        _task = task; _access = access; _seams = seams;
        if (access.CanRecord)
        {
            _recorder = seams.Recorder();
            _session = new AudioRecordingSession(new AudioCommentDraft(Binding(), access.Target), _recorder, seams.Decoder, Binding, () => access.Target);
            _session.Changed += OnChanged;
            _publisher = seams.Publisher(access.Target);
            if (_publisher is not null) _publisher.Changed += OnChanged;
        }
        _timer = new DispatcherTimer { Interval = seams.Tick };
        _timer.Tick += (_, _) => Tick();
        _caption.TextChanged += (_, _) => { if (_session?.Draft.Phase == AudioDraftPhase.Review && _journal is null && (_caption.Text ?? "") != _session.Draft.Caption) { try { _session.Draft.EditCaption(_caption.Text ?? ""); _note = ""; } catch (AudioCommentException e) { _note = e.Message; Render(); } } };
        seams.Service.Changed += OnChanged;
        Render();
    }

    AudioWorkspaceBinding Binding() => new(_seams.Account(), 1);

    /// <summary>The recording session (null when recording is not offered).</summary>
    public AudioRecordingSession? Session => _session;
    public string Note => _note;
    public AudioCommentJournal? Journal => _journal;

    /// <summary>Raised after the panel has drawn itself again (a recording started or ended, a comment arrived).</summary>
    public event Action? Rendered;

    /// <summary>False when the compact panel has nothing to show (no published comments, nothing being recorded).</summary>
    public bool HasContent => !_seams.Compact || _hasContent;
    bool _hasContent;

    /// <summary>True when a new recording can start now (recording is offered and nothing else is being recorded, reviewed or sent).</summary>
    public bool CanRecordNow => _session is not null && !_busy && _journal is null && _publisher?.State != AudioPublicationState.Sending && _session.Draft.Phase is AudioDraftPhase.Ready or AudioDraftPhase.Published or AudioDraftPhase.Closed;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_seams.ShowList || _access.Target is not null) _ = LoadAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
        _seams.Service.Changed -= OnChanged;
        if (_session is not null) { _session.Changed -= OnChanged; if (_session.IsBusy) _ = _session.CancelAsync(); }
        if (_publisher is not null) _publisher.Changed -= OnChanged;
        _recorder?.Dispose();
    }

    void OnChanged() => Dispatcher.UIThread.Post(Render);

    /// <summary>Loads the published list and any publication still waiting for confirmation.</summary>
    public async Task LoadAsync()
    {
        if (_seams.ShowList && !_seams.Service.Loaded(_task)) await _seams.Service.RefreshAsync(_task, _access.Target);
        if (_publisher is not null && _journal is null)
        {
            try
            {
                var pending = _publisher.Journals().FirstOrDefault(j => j.IsPending && j.Publication.Target == _access.Target);
                if (pending is not null) { _journal = pending; _note = ""; }
            }
            catch (AudioCommentException e) { _note = e.Message; }
        }
        Render();
    }

    void Tick()
    {
        if (_session is null) return;
        if (_session.ReachedLimit) _ = StopAsync(); else Render();
    }

    public async Task RecordAsync()
    {
        if (_session is null || _busy) return;
        _published = false; _note = "";
        await _session.StartAsync();
        _timer.Start();
        Render();
    }

    public async Task StopAsync()
    {
        if (_session is null) return;
        _timer.Stop();
        await _session.StopAsync();
        if (_session.Draft.Clip is not null && _caption.Text is { Length: > 0 } text && _session.Draft.Caption.Length == 0) { try { _session.Draft.EditCaption(text); } catch (AudioCommentException) { } }
        Render();
    }

    /// <summary>Reads a reviewed recording back (previews and tests): plays the draft clip through the player.</summary>
    public Task PlayDraftAsync()
    {
        if (_session?.Draft.Clip is not { } clip) return Task.CompletedTask;
        var player = _seams.Service.Player();
        if (player.PlayingId == "draft") { player.Stop(); return Task.CompletedTask; }
        return player.IsAvailable ? player.PlayAsync("draft", clip) : Task.CompletedTask;
    }

    /// <summary>Freezes the reviewed recording as a pending journal and asks who can listen. Nothing is published yet.</summary>
    public async Task ReviewAudienceAsync()
    {
        if (_publisher is null || _busy || _session?.Draft.Clip is not { } clip && _journal is null) return;
        _busy = true; _note = ""; Render();
        try
        {
            _journal ??= _publisher.Prepare(_access.Target, _session!.Draft.Caption, _session.Draft.Clip!, _draftId, Guid.NewGuid().ToString());
            await _publisher.ReviewAudienceAsync(_journal);
        }
        catch (Exception e) when (e is BackendException or AudioCommentException) { _note = e.Message; }
        finally { _busy = false; Render(); }
    }

    readonly string _draftId = Guid.NewGuid().ToString();

    public async Task PublishAsync()
    {
        if (_publisher is null || _journal is null || _busy) return;
        _busy = true; _note = ""; Render();
        try
        {
            await _publisher.PublishAsync(_journal);
            await Settled();
        }
        catch (Exception e) when (e is BackendException or AudioCommentException) { _note = e.Message; if (_publisher.Journals().FirstOrDefault(j => j.Publication.OperationId == _journal.Publication.OperationId) is { } live) _journal = live; }
        finally { _busy = false; Render(); }
    }

    public async Task RetryAsync()
    {
        if (_publisher is null || _journal is null || _busy) return;
        _busy = true; _note = ""; Render();
        try { await _publisher.RetryAsync(_journal); await Settled(); }
        catch (Exception e) when (e is BackendException or AudioCommentException) { _note = e.Message; }
        finally { _busy = false; Render(); }
    }

    public async Task CheckAsync(bool closing)
    {
        if (_publisher is null || _journal is null || _busy) return;
        _busy = true; _note = ""; Render();
        try
        {
            await _publisher.CheckAsync(_journal, closing);
            await Settled();
        }
        catch (Exception e) when (e is BackendException or AudioCommentException) { _note = e.Message; }
        finally { _busy = false; Render(); }
    }

    async Task Settled()
    {
        if (_publisher?.Journal is not { } j) return;
        _journal = j;
        if (j.Receipt is { } receipt)
        {
            _published = true; _session?.Draft.Close(); _journal = null; _caption.Text = "";
            _seams.Service.Note(_task, _access.Target, receipt);
            await _seams.Service.RefreshAsync(_task, _access.Target);
            ResetDraft();
        }
        else if (j.ClosedProof is not null)
        {
            if (j.Clip is { } clip && _session is not null) { ResetDraft(); try { _session.Draft.Restore(clip, j.Publication.Caption, Binding(), _access.Target); _caption.Text = j.Publication.Caption; } catch (AudioCommentException) { } }
            _journal = null;
            // Last, so setting the caption (which clears the note on a change) cannot hide it.
            _note = new AudioCommentPublicationClosed(j.ClosedProof.Record, j.Publication).Message;
        }
    }

    void ResetDraft()
    {
        // A closed draft cannot begin again; the next Record starts a clean one over the same recorder.
        if (_session is null) return;
        _session.Replace(new AudioCommentDraft(Binding(), _access.Target));
    }

    /// <summary>Drops the reviewed recording (it was never published or saved).</summary>
    public void Discard()
    {
        if (_session is null || _busy || _journal is not null) return;
        _seams.Service.Player().Stop();
        ResetDraft(); _caption.Text = ""; _note = ""; Render();
    }

    /// <summary>Closes an unsent frozen publication (the server fences it) and reopens its recording for editing.</summary>
    public Task EditAsync() => CheckAsync(closing: true);

    // ---- rendering

    Button Action(string text, Action click, bool enabled = true, string cls = "quiet small", Symbol? icon = null)
    {
        var button = icon is null ? K.Btn(text, click, cls) : new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new SymbolIcon { Symbol = icon.Value, FontSize = 14 }, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } } } };
        if (icon is not null) { foreach (var c in cls.Split(' ')) button.Classes.Add(c); button.Click += (_, _) => click(); }
        button.IsEnabled = enabled && !_busy;
        return button;
    }

    void Render()
    {
        _version++;
        var stack = new StackPanel { Spacing = 8 };
        var service = _seams.Service;
        if (_seams.ShowList)
        {
            var items = service.Timeline(_task);
            if (items.Count == 0 && service.Loaded(_task) && !_seams.Compact) stack.Children.Add(K.Text("No audio comments", "meta", "TextSecondary"));
            if (service.HasEarlier(_task)) stack.Children.Add(K.Btn("Show earlier audio comments", () => _ = service.RefreshAsync(_task, _access.Target, earlier: true), "link"));
            var entries = new StackPanel { Spacing = 8 };
            foreach (var item in items)
                if (service.Find(_task, item.Id) is { } remote)
                {
                    if (entries.Children.Count > 0 && !_seams.Compact) entries.Children.Add(new Border { Height = 1, Background = K.Brush("Separator") });
                    entries.Children.Add(AudioCommentRows.Row(_task, remote, _access, _seams.Account(), _seams, _seams.Who(_task, remote.Author)));
                }
            if (entries.Children.Count > 0) stack.Children.Add(entries);
        }
        if (_session is not null && RecordingBlock(_session) is { } block) stack.Children.Add(block);
        if (service.Message.Length > 0) stack.Children.Add(K.Text(service.Message, "meta", "Crimson"));
        _hasContent = stack.Children.Count > 0;
        if (_seams.Compact) IsVisible = _hasContent;
        Content = stack;
        Rendered?.Invoke();
    }

    Control? RecordingBlock(AudioRecordingSession session)
    {
        var stack = new StackPanel { Spacing = 6 };
        var draft = session.Draft; var publishing = _seams.PublishingEnabled();
        if (_publisher?.State == AudioPublicationState.Sending || _busy && _journal is not null)
        {
            stack.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3 });
            stack.Children.Add(K.Text("Publishing recording…", "meta", "TextSecondary"));
        }
        else if (_journal is { } journal && journal.IsPending) stack.Children.Add(PendingBlock(journal, publishing));
        else if (_published && draft.Phase is AudioDraftPhase.Ready or AudioDraftPhase.Closed)
        {
            stack.Children.Add(K.Text("Published to this task.", "meta", "TextSecondary"));
            if (!_seams.Compact) stack.Children.Add(Action("Record another", () => _ = RecordAsync(), icon: Symbol.Mic, cls: "primary small"));
        }
        else
        {
            switch (draft.Phase)
            {
                case AudioDraftPhase.Authorizing:
                    stack.Children.Add(K.Text("Waiting for microphone access…", "meta", "TextSecondary"));
                    stack.Children.Add(Action("Cancel request", () => _ = StopAsync()));
                    break;
                case AudioDraftPhase.Recording:
                    var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    head.Children.Add(new SymbolIcon { Symbol = Symbol.Record, FontSize = 14, Foreground = K.Brush("Crimson"), VerticalAlignment = VerticalAlignment.Center });
                    var elapsed = K.Text(AudioCommentRows.Clock(session.Elapsed.TotalSeconds) + " / 2:00", null, weight: Weight.SemiBold, wrap: false);
                    elapsed.FontFeatures = Avalonia.Media.FontFeatureCollection.Parse("tnum");
                    head.Children.Add(elapsed);
                    stack.Children.Add(head);
                    stack.Children.Add(new ProgressBar { Minimum = 0, Maximum = 120, Value = Math.Min(120, session.Elapsed.TotalSeconds), Height = 3 });
                    stack.Children.Add(Action("Stop recording", () => _ = StopAsync(), icon: Symbol.Stop, cls: "primary small"));
                    break;
                case AudioDraftPhase.Finishing:
                    stack.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3 });
                    stack.Children.Add(K.Text("Checking recording…", "meta", "TextSecondary"));
                    break;
                case AudioDraftPhase.Review when draft.Clip is { } clip:
                    var playing = _seams.Service.Player().PlayingId == "draft";
                    stack.Children.Add(K.Text(AudioCommentRows.Clock(clip.Descriptor.Milliseconds / 1000.0) + " · AAC audio", null, weight: Weight.SemiBold));
                    stack.Children.Add(K.Wrap(6, Action(playing ? "Stop playback" : "Play recording", () => _ = PlayDraftAsync(), icon: playing ? Symbol.Stop : Symbol.Play),
                        Action("Replace recording", () => _ = RecordAsync(), icon: Symbol.Mic)));
                    (_caption.Parent as Panel)?.Children.Remove(_caption);
                    stack.Children.Add(_caption);
                    Avalonia.Automation.AutomationProperties.SetName(_caption, "Recording caption");
                    if (publishing) stack.Children.Add(K.Wrap(6, Action("Review who can listen", () => _ = ReviewAudienceAsync(), _session!.Draft.Phase == AudioDraftPhase.Review, "primary small"), Action("Discard", Discard)));
                    else stack.Children.Add(K.Text("Publishing is paused. Your recording stays on this screen until you leave the task.", "meta", "TextSecondary"));
                    stack.Children.Add(K.Text("Recordings aren’t saved on this device until you review who can listen.", "meta", "TextSecondary"));
                    break;
                default:
                    if (_seams.Compact) break; // the composer's mic starts a recording
                    var record = Action("Record", () => _ = RecordAsync(), icon: Symbol.Mic, cls: "primary small");
                    Avalonia.Automation.AutomationProperties.SetName(record, "Record an audio comment");
                    stack.Children.Add(record);
                    stack.Children.Add(K.Text("Up to 2 minutes. Your recording stays private until you publish it.", "meta", "TextSecondary"));
                    break;
            }
        }
        var message = session.Notice.Length > 0 ? session.Notice : _note;
        if (message.Length > 0) stack.Children.Add(K.Text(message, "meta", "Crimson"));
        return _seams.Compact && stack.Children.Count == 0 ? null : stack;
    }

    Control PendingBlock(AudioCommentJournal journal, bool publishing)
    {
        var stack = new StackPanel { Spacing = 6 };
        var attempted = journal.Approval is not null;
        var proof = _publisher?.ReviewedApproval is { } fresh && fresh.Permits(journal.Publication) ? fresh : journal.Approval;
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new SymbolIcon { Symbol = Symbol.Mic, FontSize = 16, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
        var text = new StackPanel { Spacing = 0 };
        text.Children.Add(K.Text(AudioCommentRows.Clock(journal.Publication.Descriptor.Milliseconds / 1000.0) + " · Audio comment", null, wrap: false));
        text.Children.Add(K.Text(attempted ? "Not confirmed yet. Your private recording is preserved." : proof is null ? "Review who can listen before publishing." : "Ready to publish.", "meta", "TextSecondary", wrap: false));
        head.Children.Add(text); stack.Children.Add(head);
        if (journal.Publication.Caption.Length > 0) stack.Children.Add(K.Text(journal.Publication.Caption, null));
        if (proof is not null)
        {
            stack.Children.Add(K.Text("Who can listen", weight: Weight.SemiBold));
            stack.Children.Add(K.Text(proof.AudienceDescription, "meta", "TextSecondary"));
            stack.Children.Add(K.Text("Downloaded copies cannot be recalled.", "meta", "TextSecondary"));
        }
        var buttons = K.Wrap(6);
        if (attempted)
        {
            buttons.Children.Add(Action("Try again", () => _ = RetryAsync(), publishing, "primary small"));
            buttons.Children.Add(Action("Check status", () => _ = CheckAsync(false)));
            buttons.Children.Add(Action("Close original publication", () => _ = CheckAsync(true)));
        }
        else
        {
            if (_publisher?.ReviewedApproval is { } reviewed && reviewed.Permits(journal.Publication))
                buttons.Children.Add(Action("Publish to task", () => _ = PublishAsync(), publishing, "primary small"));
            else buttons.Children.Add(Action("Review who can listen", () => _ = ReviewAudienceAsync(), publishing, "primary small"));
            buttons.Children.Add(Action("Edit recording", () => _ = EditAsync()));
        }
        stack.Children.Add(buttons);
        return stack;
    }
}
