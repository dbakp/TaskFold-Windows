using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>What the move screen needs from the app: the live task, the access boundary, the queue and names. Faked by previews and self tests.</summary>
public sealed class TeamTaskMoveContext
{
    public required string Account { get; init; }
    public required string Origin { get; init; }
    /// <summary>The live row of the task being moved (null when it is gone).</summary>
    public required Func<JsonObject?> Task { get; init; }
    public required Func<TeamWorkspaceAccess?> Access { get; init; }
    /// <summary>Writes still waiting to be sent: a move is only offered when nothing is queued.</summary>
    public required Func<int> PendingWrites { get; init; }
    public required Func<string, string> ProjectName { get; init; }
    /// <summary>The title of a task a history entry refers to, or null when it is not visible any more.</summary>
    public Func<string, string, string?> TaskTitle { get; init; } = (_, _) => null;
    /// <summary>Reloads the workspace after a confirmed move; true when it was refreshed.</summary>
    public required Func<TeamTaskMoveReceipt, Task<bool>> RefreshAfterMove { get; init; }
    public Func<bool> Current { get; init; } = () => true;
}

/// <summary>The seam previews and self tests use to swap the hosted service, the vault and the app context.</summary>
public static class TeamTaskMoveServices
{
    public static ITeamTaskMoveService? Override;
    public static TeamTaskMoveVault? VaultOverride;
    public static Func<string, TeamTaskMoveContext?>? ContextOverride;
    static TeamTaskMoveVault? _vault;

    public static ITeamTaskMoveService Current => Override ?? new TeamTaskMoveClient(CloudServices.Backend ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks."));

    public static TeamTaskMoveVault Vault => VaultOverride ?? (_vault ??= new TeamTaskMoveVault(PlatformServices.CreateSecretVault(AppHost.Current.Paths)));

    /// <summary>The app context of a task, or null when there is no signed-in cloud account.</summary>
    public static TeamTaskMoveContext? ContextOf(string taskId)
    {
        if (ContextOverride is { } over) return over(taskId);
        var host = AppHost.Current;
        if (host is null || host.Mode != AccountMode.Cloud || CloudServices.Backend is not { Session: not null } backend) return null;
        return new TeamTaskMoveContext
        {
            Account = host.UserId.ToLowerInvariant(), Origin = TeamRpc.Origin(backend),
            Task = () => host.Find("tasks", taskId),
            Access = () => host.Engine?.Boundary is { } boundary ? new TeamWorkspaceAccess(boundary, TeamRpc.Origin(backend), host.Snapshot.Pending) : null,
            PendingWrites = () => host.Snapshot.Pending.Count,
            ProjectName = id => host.Find("projects", id)?.Str("name") ?? "Shared project",
            TaskTitle = (id, generation) => host.Find("tasks", id) is { } t && t.Str("task_generation") == generation ? t.Str("title") : null,
            RefreshAfterMove = _ => { host.SyncNow(); return Task.FromResult(true); },
            Current = () => host.Mode == AccountMode.Cloud && host.UserId.Equals(host.Backend.Session?.User.Id, StringComparison.OrdinalIgnoreCase),
        };
    }
}

/// <summary>
/// "Move shared task…": choose a destination project in the same team, review what moves (the service's review), confirm, and keep Undo and Redo for
/// the last moves on this device. Mirrors the Mac's <c>TeamTaskMoveView</c>. A lost reply keeps the saved request for a safe retry.
/// </summary>
public sealed class TeamTaskMoveView : UserControl
{
    public const string ClosedNotice = "Move unavailable";

    /// <summary>The entry point: <paramref name="taskId"/> is the shared task to move; <paramref name="close"/> closes the dialog.</summary>
    public static Control Build(string taskId, Action close) => new TeamTaskMoveView(taskId, close, null);

    /// <summary>"Recent Shared Task Moves" (the list's menu): no task, only the moves kept on this device with their reviewed Undo and Redo.</summary>
    public static Control BuildRecent(Action close) => new TeamTaskMoveView("", close, null, recent: true);

    readonly string _taskId;
    readonly Action _close;
    readonly TeamTaskMoveContext? _ctx;
    readonly ITeamTaskMoveService? _service;
    readonly TeamTaskMoveModel? _model;
    TeamTaskMoveAdmission? _admission;
    TeamTaskMoveReview? _review;
    TeamTaskMoveCommand? _command;
    string _actionTitle = "Move task";
    bool _preparing, _needsRefresh, _accepted, _clearing, _loaded;
    readonly bool _recentOnly;
    string? _message, _success;
    long _epoch;

    /// <summary>True while a request, review or load is running (self tests wait for it).</summary>
    public bool Working => _preparing || _model?.Busy == true || !_loaded;

    internal TeamTaskMoveView(string taskId, Action close, TeamTaskMoveContext? context, bool recent = false)
    {
        _taskId = taskId; _close = close; _recentOnly = recent;
        _ctx = context ?? TeamTaskMoveServices.ContextOf(taskId);
        if (TeamFeatureFlags.Current.TeamsEnabled && _ctx is not null)
        {
            try
            {
                _service = TeamTaskMoveServices.Current;
                _model = new TeamTaskMoveModel(_ctx.Account, _ctx.Origin, TeamTaskMoveServices.Vault, _service, () => _ctx.Current());
            }
            catch (Exception e) when (e is BackendException or InvalidOperationException) { _model = null; }
        }
        Rebuild();
        if (_model is not null) _ = SetupAsync();
        DetachedFromVisualTree += (_, _) => { _epoch++; _model?.Close(); };
    }

    void Ui_(Action a) { if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a); }

    async Task SetupAsync()
    {
        await _model!.LoadAsync();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            try { _admission = _ctx!.Task() is { } t && _ctx.Access() is { } a ? new TeamTaskMoveAdmission(t, a) : null; }
            catch (BackendException) { _admission = null; }
            _loaded = true; Rebuild();
        });
    }

    IReadOnlyList<string> Choices()
    {
        if (_admission is null || _ctx is null || !_ctx.Current() || _ctx.Access() is not { } access) return [];
        try { return _admission.Destinations(_ctx.Task(), access, _ctx.PendingWrites()); } catch (BackendException) { return []; }
    }

    TeamTaskMoveScope? CurrentScope(string destination)
    {
        if (_admission is null || _ctx is null || _ctx.Access() is not { } access) return null;
        try { return _admission.Scope(destination, _ctx.Task(), access, _ctx.PendingWrites(), _ctx.Account, _ctx.Origin); } catch (BackendException) { return null; }
    }

    /// <summary>The review still describes the task the person sees: same task, generation, project and title, and the same destination as now allowed.</summary>
    bool ReviewCurrent()
    {
        if (_review is null || _ctx is null || !_ctx.Current()) return false;
        if (_review.Scope.Undoes is not null) return true;
        if (_admission is null || _ctx.Task() is not { } live) return false;
        var src = _admission.Source;
        return live.Id() == src.Id() && live.Str("task_generation") == src.Str("task_generation") && live.Str("project_id") == src.Str("project_id") && live.Str("title") == src.Str("title")
            && _review.Task.Id() == src.Id() && _review.Task.Str("task_generation") == src.Str("task_generation") && _review.Task.Str("project_id") == src.Str("project_id")
            && CurrentScope(_review.Scope.Destination) == _review.Scope;
    }

    // ------------------------------------------------------------------ actions

    async Task PrepareAsync(TeamTaskMoveScope scope, string title)
    {
        if (_preparing || _model is null || _model.Busy || _model.Pending is not null || _service is null) return;
        _preparing = true; _message = null; _success = null; Rebuild();
        var epoch = _epoch;
        try
        {
            var value = await _service.ReviewAsync(scope).ConfigureAwait(false);
            var proposed = TeamTaskMoveCommand.FromReview(value);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (epoch != _epoch) return;
                _review = value; _command = proposed; _actionTitle = title;
                if (!ReviewCurrent()) { _review = null; _command = null; _message = "The task changed. Refresh your workspace and open a new move review."; }
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await Dispatcher.UIThread.InvokeAsync(() => _message = e is BackendException { Kind: BackendErrorKind.AuthRequired } ? TeamMessages.SignInAgain : e is TeamWorkspaceUnavailable ? TeamMessages.Unavailable : e is BackendException be && be.Message.Length > 0 && be.Kind == BackendErrorKind.InvalidRequest ? be.Message : TeamTaskMoveModel.NotPrepared);
        }
        finally { await Dispatcher.UIThread.InvokeAsync(() => { _preparing = false; Rebuild(); }); }
    }

    void Prepare(TeamTaskMoveScope? scope, string title)
    {
        if (scope is null) { _message = TeamTaskMoveCommand.Invalid.Message; Rebuild(); return; }
        _ = PrepareAsync(scope, title);
    }

    async Task ConfirmAsync()
    {
        if (!ReviewCurrent() || _command is null || _model is null) return;
        var command = _command;
        Rebuild();
        var send = _model.SendAsync(command);
        Rebuild();
        await send.ConfigureAwait(false);
        await ReceivedAsync();
    }

    async Task RetryAsync()
    {
        if (_model is null) return;
        var retry = _model.RetryAsync(); Ui_(Rebuild);
        await retry.ConfigureAwait(false);
        await ReceivedAsync();
    }

    async Task ReceivedAsync()
    {
        if (_model?.Receipt is not { } receipt || _ctx is null) { await Dispatcher.UIThread.InvokeAsync(Rebuild); return; }
        var refreshed = await _ctx.RefreshAfterMove(receipt).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _accepted = true;
            _success = _actionTitle == "Move task" ? "Task moved" : _actionTitle == "Undo move" ? "Move undone" : "Move redone";
            _review = null; _command = null; _message = null; _needsRefresh = !refreshed;
            Rebuild();
        });
    }

    async Task RefreshAsync()
    {
        if (_model?.Receipt is not { } receipt || _ctx is null) return;
        _preparing = true; Rebuild();
        var ok = await _ctx.RefreshAfterMove(receipt).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() => { _needsRefresh = !ok; _preparing = false; Rebuild(); });
    }

    async Task ClearAsync(TeamTaskMoveCommand pending)
    {
        if (_model is null) return;
        await _model.ClearReviewedRequestAsync(pending).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() => { _clearing = false; _review = null; _command = null; Rebuild(); });
    }

    void Finish() { _epoch++; _close(); }

    // ------------------------------------------------------------------ view

    static StackPanel Group(string? heading, params Control?[] content)
    {
        var s = new StackPanel { Spacing = 8 };
        if (heading is not null) s.Children.Add(Settings.Ui.Heading(heading));
        foreach (var c in content.OfType<Control>()) s.Children.Add(c);
        return s;
    }

    static Control Notice(string text, Symbol icon, string? classes = "secondary")
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = icon, FontSize = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) }.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "TextSecondary"));
        row.Children.Add(Settings.Ui.Text(text, classes));
        return row;
    }

    static Control Value(string text) => new TextBlock { Text = text, FontSize = 14, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 300 }.Res(TextBlock.ForegroundProperty, "TextPrimary");

    void Rebuild()
    {
        var content = new StackPanel { Spacing = 12, Margin = new Thickness(24) };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(Settings.Ui.Text("Shared task moves", "inspectorTitle"));
        var closeButton = Settings.Ui.Action(_accepted ? "Done" : _model?.Pending is not null ? "Close" : "Cancel", Finish, "quiet", !(_preparing || _model?.Busy == true));
        Grid.SetColumn(closeButton, 1);
        header.Children.Add(closeButton);
        content.Children.Add(header);

        if (_model is null || _ctx is null || !_model.Current)
        {
            content.Children.Add(Notice("Return to the original synced workspace to review this move.", Symbol.LockClosed));
            content.Children.Insert(1, Settings.Ui.Text(ClosedNotice, "sectionHeader"));
        }
        else Fill(content);
        Content = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    void Fill(StackPanel content)
    {
        var model = _model!;
        var busy = _preparing || model.Busy;
        if (_success is { } success) content.Children.Add(Notice(success, Symbol.CheckmarkCircle, "secondary"));
        if (_needsRefresh)
            content.Children.Add(Group(null, Settings.Ui.Text("The move is confirmed. Refresh your workspace to see its current contents.", "secondary"),
                Settings.Ui.Action("Refresh workspace", () => _ = RefreshAsync(), "quiet", !busy)));

        if (model.Pending is { } pending)
        {
            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(Notice("Waiting for confirmation", Symbol.ArrowSync, null));
            body.Children.Add(Settings.Ui.Text("Retry safely to check the result. Closing this screen keeps the saved request for later.", "secondary"));
            if (_clearing)
            {
                body.Children.Add(Settings.Ui.Text("Clear saved move request?", "sectionHeader"));
                body.Children.Add(Settings.Ui.Text("Check the latest task and project first. Clearing this device’s retry request does not undo a move the server may already have accepted. Confirmed move history is kept.", "secondary"));
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                buttons.Children.Add(Settings.Ui.Action("Keep request", () => { _clearing = false; Rebuild(); }, "quiet"));
                buttons.Children.Add(Settings.Ui.Action("Clear saved request", () => _ = ClearAsync(pending), "danger", !busy));
                body.Children.Add(buttons);
            }
            else
            {
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                buttons.Children.Add(Settings.Ui.Action("Retry saved move", () => _ = RetryAsync(), "primary", !busy));
                buttons.Children.Add(Settings.Ui.Action("Review clearing this request", () => { _clearing = true; Rebuild(); }, "quiet", !busy));
                body.Children.Add(buttons);
            }
            content.Children.Add(Group("Saved move request", Settings.Ui.Card(Settings.Ui.Body(body))));
        }
        else if (_review is { } review)
        {
            if (ReviewCurrent()) ReviewContent(content, review, busy);
            else
            {
                content.Children.Add(Group(null, Notice("Move paused", Symbol.ShieldLock, null), Settings.Ui.Text("The task, project access or local work changed. Close this review and refresh before trying again.", "secondary"),
                    Settings.Ui.Action("Close this review", () => { _review = null; _command = null; Rebuild(); }, "quiet")));
            }
        }
        else if (!_accepted && _admission is not null && !_recentOnly) DestinationContent(content, busy);
        else if (!_accepted && _loaded && !_recentOnly) content.Children.Add(NoDestination());

        if (!_loaded || _preparing || model.Busy)
            content.Children.Add(Settings.Ui.Text(!_loaded ? "Loading…" : _preparing ? "Preparing review…" : "Confirming move…", "secondary"));
        var shown = _message ?? model.Message;
        if (!string.IsNullOrEmpty(shown)) content.Children.Add(Settings.Ui.Text(shown, "secondary"));
        if (_review is null && model.Pending is null) HistoryContent(content, busy);
    }

    Control NoDestination() => Group(null, Notice("No destination available", Symbol.Folder, null),
        Settings.Ui.Text("Finish syncing and save or discard your edits. Moving requires editing access to another active project in this team.", "secondary"));

    void DestinationContent(StackPanel content, bool busy)
    {
        var choices = Choices();
        if (choices.Count == 0) { content.Children.Add(NoDestination()); return; }
        var rows = choices.Select(id => Settings.Ui.LinkRow(_ctx!.ProjectName(id), () => Prepare(CurrentScope(id), "Move task"), icon: Symbol.Folder, enabled: !busy)).ToArray();
        var title = Settings.Ui.Text(_admission!.Source.StrOr("title"), "sectionHeader");
        content.Children.Add(Group("Choose a destination", title,
            Settings.Ui.Text("Move this task to another project in the same team. You’ll review the changes before saving.", "secondary"), Settings.Ui.Card(rows)));
    }

    void ReviewContent(StackPanel content, TeamTaskMoveReview review, bool busy)
    {
        var visible = review.Visibility == TeamMoveVisibility.Team;
        var top = new StackPanel { Spacing = 8, Children = { Settings.Ui.Text(review.Task.StrOr("title"), "inspectorTitle") } };
        top.Children.Add(Notice(visible ? "Team-visible destination" : "Private destination", visible ? Symbol.People : Symbol.LockClosed));
        top.Children.Add(Settings.Ui.Note("People with access to the destination will be able to see the task and its discussion."));
        content.Children.Add(Settings.Ui.Card(Settings.Ui.Row("From", null, Value(review.SourceName)), Settings.Ui.Row("To", null, Value(review.DestinationName)), Settings.Ui.Body(top)));

        var more = new List<Control?> { Settings.Ui.Body(Settings.Ui.Text("Notes, checklist, dates, reminders and the saved discussion stay with the task.")) };
        more.Add(Settings.Ui.CountRow("Discussion comments", review.DiscussionCount.ToString()));
        if (review.SubtaskCount > 0) more.Add(Settings.Ui.CountRow("Subtasks that move with it", review.SubtaskCount.ToString()));
        if (review.TaskBoundFileCount is > 0 and var files)
        {
            more.Add(Settings.Ui.CountRow("Stored files", files.ToString()));
            more.Add(Settings.Ui.Body(Settings.Ui.Note("Stored files follow the task’s project access. Previously shared links and downloaded copies are not revoked.")));
        }
        if (review.TaskBoundAudioCount is > 0 and var audio)
        {
            more.Add(Settings.Ui.CountRow("Recordings", audio.ToString()));
            more.Add(Settings.Ui.Body(Settings.Ui.Note("People with access to the destination can play these recordings. Previously downloaded copies are not revoked.")));
        }
        if (review.KeepsSubtaskUndoPrivate && review.PrivateSubtaskUndoCount > 0)
            more.Add(Settings.Ui.Body(Settings.Ui.Note("Your saved copies of deleted subtasks stay private in their original projects.")));
        if (review.ClearedAssignments > 0)
            more.Add(Settings.Ui.Body(Settings.Ui.Text(review.ClearedAssignments + " assignments will be cleared. The task will have no section in the destination.", "secondary")));
        if (review.RestoredAssignments > 0)
            more.Add(Settings.Ui.Body(Settings.Ui.Text(review.RestoredAssignments + " original assignments will be restored.", "secondary")));
        if (review.Scope.Undoes is not null)
            more.Add(Settings.Ui.Body(Settings.Ui.Note("The previously reviewed placement is restored if the task and discussion have stayed unchanged.")));
        content.Children.Add(Group("What moves with it", Settings.Ui.Card(more.ToArray())));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Settings.Ui.Action("Back to destinations", () => { _review = null; _command = null; Rebuild(); }, "quiet", !busy));
        buttons.Children.Add(Settings.Ui.Action(_actionTitle, () => _ = ConfirmAsync(), "primary", !busy, Symbol.FolderArrowRight));
        content.Children.Add(buttons);
    }

    void HistoryContent(StackPanel content, bool busy)
    {
        var history = _model!.History.Reverse().ToList();
        var rows = new List<Control?>();
        if (history.Count == 0) rows.Add(Settings.Ui.Body(Settings.Ui.Text("Your confirmed moves appear here, with reviewed Undo and Redo.", "secondary")));
        foreach (var entry in history)
        {
            var scope = entry.Latest.Scope;
            var title = _ctx!.TaskTitle(scope.Task, scope.Generation) ?? "Shared task move";
            rows.Add(Settings.Ui.LinkRow(entry.IsUndone ? "Review redo" : "Review undo", () =>
            {
                try { Prepare(entry.InverseScope(), entry.IsUndone ? "Redo move" : "Undo move"); }
                catch (BackendException e) { _message = e.Message; Rebuild(); }
            }, title, entry.IsUndone ? Symbol.ArrowRedo : Symbol.ArrowUndo, !busy));
        }
        rows.Add(Settings.Ui.Body(Settings.Ui.Note("The 20 most recent moves are kept privately on this device. Undo needs current project access and an unchanged task and discussion. Recovery expires after 30 days.")));
        content.Children.Add(Group("Recent moves on this device", Settings.Ui.Card(rows.ToArray())));
    }
}
