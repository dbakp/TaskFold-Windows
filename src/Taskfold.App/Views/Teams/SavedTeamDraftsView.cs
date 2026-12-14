using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>
/// What the saved team drafts screen needs from the app (the Mac's <c>Store</c> methods around <c>teamDraftVault</c>): the encrypted shelf,
/// the three copy steps, and names to show. <see cref="SavedTeamDraftsHost"/> is the working implementation; the engine only supplies hooks.
/// </summary>
public interface ISavedTeamDraftsHost
{
    /// <summary>The shelf of this account and server, or null when nobody is signed in to a cloud workspace.</summary>
    TeamCompletionDraftVault? Vault { get; }
    string ProjectName(string projectId);
    string? SectionName(string sectionId);
    string AssigneeName(JsonObject task);
    /// <summary>Freezes the copy request, then reads a read-only preview from the service.</summary>
    Task<TeamCompletionDraft.CopyReview> ReviewCopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyCommand command);
    /// <summary>Creates the task copy (after a recovery backup) and installs it locally when that is safe.</summary>
    Task<TeamCompletionDraft.CopyReview> CreateCopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyReview review);
    /// <summary>Asks the service to cancel a saved copy request so the choices can change.</summary>
    Task<TeamCompletionDraft.CopyReview> CancelCopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyCommand command);
}

/// <summary>The copy workflow over a shelf and a service, with hooks the sync engine fills in (all optional).</summary>
public sealed class SavedTeamDraftsHost(TeamCompletionDraftVault? vault, ITeamCompletionDraftService service) : ISavedTeamDraftsHost
{
    public const string ReopenMessage = "Reopen the original project to review a task copy. Your draft is kept.";

    public TeamCompletionDraftVault? Vault => vault;
    /// <summary>Whether the draft's project is in the current workspace (the Mac requires it before any copy).</summary>
    public Func<string, bool>? ProjectAvailable { get; init; }
    /// <summary>Saves a recovery copy of the workspace before a copy is created ("Before copying team draft").</summary>
    public Func<Task>? BackupFirst { get; init; }
    /// <summary>Installs a recorded copy into the local rows; false when that is not safe (a refresh will bring the task).</summary>
    public Func<TeamCompletionDraft.CopyReview, bool>? Install { get; init; }
    public Func<string, string?>? Projects { get; init; }
    public Func<string, string?>? Sections { get; init; }
    public Func<JsonObject, string?>? Assignees { get; init; }
    public Action<string>? Notice { get; init; }

    public string ProjectName(string projectId) => Projects?.Invoke(projectId) ?? "Original project";
    public string? SectionName(string sectionId) => Sections?.Invoke(sectionId);
    public string AssigneeName(JsonObject task) => Assignees?.Invoke(task) ?? (task.Str("assigned_to") is null ? "Unassigned" : "Team member");

    TeamCompletionDraftVault Shelf(TeamCompletionDraft draft)
        => vault is { } v && draft.Scope.Account == v.Account && draft.Scope.Origin == v.Origin ? v : throw TeamCompletionDraft.Invalid;

    void RequireProject(TeamCompletionDraft draft)
    {
        if (ProjectAvailable is { } available && !available(draft.Scope.Project)) throw new BackendException(BackendErrorKind.InvalidRequest, ReopenMessage);
    }

    public async Task<TeamCompletionDraft.CopyReview> ReviewCopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyCommand command)
    {
        var shelf = Shelf(draft); RequireProject(draft);
        var saved = await Task.Run(() => shelf.Load(draft.Id)).ConfigureAwait(false);
        if (!saved.SameWork(draft) || (saved.CopyAttempt is not null && saved.CopyAttempt != command)) throw TeamCompletionDraft.Invalid;
        var review = await service.CopyAsync(saved, command, commit: false).ConfigureAwait(false);
        if (review.Cancelled && saved.CopyAttempt == command) await Task.Run(() => shelf.ClearCopyAttempt(saved, review)).ConfigureAwait(false);
        return review;
    }

    public async Task<TeamCompletionDraft.CopyReview> CreateCopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyReview review)
    {
        var shelf = Shelf(draft); RequireProject(draft);
        if (!review.Matches(draft)) throw TeamCompletionDraft.Invalid;
        if (BackupFirst is { } backup) await backup().ConfigureAwait(false);
        var saved = await Task.Run(() => shelf.PrepareCopy(draft, review.Command)).ConfigureAwait(false);
        var result = await service.CopyAsync(saved, review.Command, commit: true).ConfigureAwait(false);
        if (result.Cancelled)
        {
            await Task.Run(() => shelf.ClearCopyAttempt(saved, result)).ConfigureAwait(false);
            return result;
        }
        Install?.Invoke(result);
        Notice?.Invoke(result.Task is null ? "This task copy is no longer available. Your saved draft is kept." : "Task copy saved. Your original draft is kept.");
        return result;
    }

    public async Task<TeamCompletionDraft.CopyReview> CancelCopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyCommand command)
    {
        var shelf = Shelf(draft);
        var saved = await Task.Run(() => shelf.Load(draft.Id)).ConfigureAwait(false);
        if (!saved.SameWork(draft) || saved.CopyAttempt != command) throw TeamCompletionDraft.Invalid;
        var result = await service.CopyAsync(saved, command, commit: false, cancel: true).ConfigureAwait(false);
        if (result.Cancelled) await Task.Run(() => shelf.ClearCopyAttempt(saved, result)).ConfigureAwait(false);
        return result;
    }
}

/// <summary>The seam previews and self tests use to swap the saved-draft shelf and the hosted copy service.</summary>
public static class SavedTeamDraftServices
{
    public static ISavedTeamDraftsHost? Override;
    public static ISavedTeamDraftsHost? Bound;
    public static ITeamCompletionDraftService? ServiceOverride;

    /// <summary>The engine's binding when it set one, else the default: a shelf in the secret vault for the signed-in cloud account.</summary>
    public static ISavedTeamDraftsHost Current => Override ?? Bound ?? Default();

    static ISavedTeamDraftsHost Default()
    {
        var backend = CloudServices.Backend;
        if (backend?.Session?.User.Id is not { } account || !TeamFeatureFlags.Current.TeamsEnabled) return new SavedTeamDraftsHost(null, ServiceOverride ?? new NoService());
        var vault = TeamCompletionDraftVault.Over(PlatformServices.CreateSecretVault(AppHost.Current.Paths), account, TeamRpc.Origin(backend));
        return new SavedTeamDraftsHost(vault, ServiceOverride ?? new TeamCompletionDraftClient(backend));
    }

    sealed class NoService : ITeamCompletionDraftService
    {
        public Task<TeamCompletionDraft.CopyReview> CopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyCommand command, bool commit, bool cancel = false, System.Threading.CancellationToken ct = default) => throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.");
        public Task<TeamCompletionDraft.Retirement> RetireAsync(TeamCompletion command, System.Threading.CancellationToken ct = default) => throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.");
    }

    /// <summary>Whether the entry point is offered: the Mac shows "Saved team drafts" whenever a shelf exists for the signed-in cloud account.</summary>
    public static bool Available => Override is not null || Bound is not null || (TeamFeatureFlags.Current.TeamsEnabled && CloudServices.Backend?.Session is not null);
}

/// <summary>
/// "Saved team drafts": the device-private shelf of edited provisional next tasks (recurring series) the sync review parked. Nothing here is
/// sent automatically: a draft can be read, copied as text, copied into a new independent task after an explicit review, or deleted.
/// Mirrors the Mac's <c>SavedTeamDraftsView</c> and <c>SavedTeamDraftCopyView</c> (reached from Backups and restore). Connected saved edits
/// and saved selections are not ported (see docs).
/// </summary>
public sealed class SavedTeamDraftsView : UserControl
{
    public const string Title = "Saved team drafts";

    enum Page { List, Detail, Copy }

    readonly ISavedTeamDraftsHost _host;
    readonly Action _close;
    Page _page = Page.List;
    IReadOnlyList<TeamCompletionDraft> _drafts = [];
    bool _loaded;
    string? _message;
    TeamCompletionDraft? _selected, _deleting;
    string? _copied;
    long _epoch;

    // copy page
    TeamCompletionDraft.CopyCommand? _command;
    TeamCompletionDraft.CopyReview? _review;
    bool _assignments, _reminders, _busy, _finished, _requestSaved;
    string? _copyMessage;

    public bool Working => _busy;
    public IReadOnlyList<TeamCompletionDraft> Drafts => _drafts;

    public static Control Build(ISavedTeamDraftsHost host, Action close) => new SavedTeamDraftsView(host, close);

    /// <summary>Opens the screen in a dialog (the Backup and restore entry point).</summary>
    public static void Open()
    {
        Control? view = null;
        view = Build(SavedTeamDraftServices.Current, () => { if (view is not null) Shell.CloseDialog(view); });
        _ = Shell.ShowDialogAsync(view, Title, 620, 700);
    }

    /// <summary>The "Saved team drafts" button for Backup and restore; null when the account has no shelf (not signed in or teams off).</summary>
    public static Control? EntryButton() => SavedTeamDraftServices.Available ? Ui.Action(Title, Open, "quiet", icon: Symbol.DocumentText) : null;

    /// <summary>The "Saved team drafts" row for a settings-style card (Backup and restore); null when there is no shelf to open.</summary>
    public static Control? EntryRow() => SavedTeamDraftServices.Available ? Ui.LinkRow(Title, Open, "Edits kept on this device from shared tasks. Never sent automatically.", Symbol.DocumentText) : null;

    public SavedTeamDraftsView(ISavedTeamDraftsHost host, Action close)
    {
        _host = host; _close = close;
        DetachedFromVisualTree += (_, _) => _epoch++;
        Reload();
    }

    // ------------------------------------------------------------------ data

    void Reload()
    {
        _drafts = []; _message = null; _loaded = false;
        if (_host.Vault is not { } vault) { _loaded = true; Rebuild(); return; }
        try { _drafts = vault.Entries(); _loaded = true; }
        catch (Exception) { _message = "Saved drafts could not be opened on this device. Your saved files are kept."; }
        Rebuild();
    }

    void Delete(TeamCompletionDraft draft)
    {
        try
        {
            _host.Vault?.Remove(draft.Id);
            _deleting = null; _selected = null; _page = Page.List; Reload();
        }
        catch (Exception) { _message = "This saved draft could not be removed. It is still kept on this device."; _deleting = null; Rebuild(); }
    }

    async void CopyToClipboard(string text, string key)
    {
        try { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text); } catch (Exception) { }
        _copied = key; Rebuild();
        var epoch = _epoch;
        await Task.Delay(3000);
        await Dispatcher.UIThread.InvokeAsync(() => { if (epoch == _epoch && _copied == key) { _copied = null; Rebuild(); } });
    }

    static string Preview(string text, int limit = 12000) => text.Length <= limit ? text : text[..limit];
    static string When(DateTimeOffset at) => TimeFormat.DayAndTime(at);
    static string Day(string text) => Civil.Parse(text) is { } d ? d.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : text;

    // ------------------------------------------------------------------ pages

    void Rebuild()
    {
        var page = new StackPanel { Spacing = 10, Margin = new Thickness(24, 20, 24, 24) };
        if (_deleting is { } doomed) BuildDelete(page, doomed);
        else if (_page == Page.Copy && _selected is { } copy) BuildCopy(page, copy);
        else if (_page == Page.Detail && _selected is { } detail) BuildDetail(page, detail);
        else BuildList(page);
        Content = new ScrollViewer { Content = page, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    Control Back(string label, Action go)
    {
        var button = Ui.Action(label, go, "quiet", icon: Symbol.ArrowLeft);
        button.HorizontalAlignment = HorizontalAlignment.Left;
        return button;
    }

    void BuildList(StackPanel page)
    {
        page.Children.Add(Ui.Text(Title, "inspectorTitle"));
        page.Children.Add(Ui.Text("These edits stay on this device and are never sent automatically. Open a draft to review its details, copy text or export saved work.", "secondary"));
        if (_host.Vault is null) { page.Children.Add(Ui.Text("Open the original signed-in workspace to view its saved team drafts.", "secondary")); AddDone(page); return; }
        if (_loaded && _drafts.Count == 0 && _message is null) page.Children.Add(Ui.Card(Ui.Body(Ui.Text("No saved team drafts.", "secondary"))));
        else if (_drafts.Count > 0)
        {
            page.Children.Add(Ui.Card(_drafts.Select(draft =>
            {
                var note = When(draft.CreatedAt) + " · " + (draft.ConnectedRecoveryIds?.Count > 0 ? "Task copy and connected saved edits" : $"{draft.Edits.Count} saved {(draft.Edits.Count == 1 ? "change" : "changes")} · {draft.Conversations.Count} comment {(draft.Conversations.Count == 1 ? "draft" : "drafts")}");
                var row = Ui.LinkRow(draft.Record.StrOr("title").Length > 0 ? draft.Record.StrOr("title") : "Untitled task", () => { _selected = draft; _page = Page.Detail; Rebuild(); }, note, Symbol.DocumentText);
                row.ContextMenu = new ContextMenu { Items = { new MenuItem { Header = "Delete saved draft", Command = new RelayCommand(() => { _deleting = draft; Rebuild(); }) } } };
                return (Control?)row;
            }).ToArray()));
        }
        if (_message is not null) page.Children.Add(Ui.Text(_message, "secondary"));
        AddDone(page);
    }

    void AddDone(StackPanel page)
    {
        var done = Ui.Action("Done", _close, "primary"); done.HorizontalAlignment = HorizontalAlignment.Right;
        page.Children.Add(done);
    }

    void BuildDelete(StackPanel page, TeamCompletionDraft draft)
    {
        page.Children.Add(Ui.Text("Delete saved draft?", "inspectorTitle"));
        page.Children.Add(Ui.Text(draft.CopyAttempt is null ? "This removes only the saved copy on this device. Shared tasks stay unchanged."
            : "A task copy may already exist. Deleting this draft removes its saved retry request and does not undo that task copy.", "secondary"));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        bar.Children.Add(Ui.Action("Cancel", () => { _deleting = null; Rebuild(); }, "quiet"));
        bar.Children.Add(Ui.Action("Delete saved draft", () => Delete(draft), "danger", icon: Symbol.Delete));
        page.Children.Add(bar);
    }

    static Control Details(params (string Label, string Value)[] rows) => Ui.Card(rows.Select(r => (Control?)Ui.CountRow(r.Label, r.Value)).ToArray());

    void BuildDetail(StackPanel page, TeamCompletionDraft draft)
    {
        var record = draft.Record;
        page.Children.Add(Back("Saved team drafts", () => { _page = Page.List; _selected = null; Rebuild(); }));
        page.Children.Add(Ui.Text(record.StrOr("title").Length > 0 ? record.StrOr("title") : "Untitled task", "inspectorTitle"));
        page.Children.Add(Ui.Text(When(draft.CreatedAt), "note"));
        page.Children.Add(Ui.Heading("Saved text preview"));
        var text = draft.Text;
        page.Children.Add(Ui.Card(Ui.Body(new SelectableTextBlock { Text = Preview(text), TextWrapping = Avalonia.Media.TextWrapping.Wrap }), text.Length > 12000 ? Ui.Body(Ui.Text("Preview shows the first 12,000 characters. Copy includes the full saved text.", "note")) : Ui.Body(Ui.Text("Copy includes the full saved text.", "note"))));
        if (draft.HistoryText is { Length: > 0 } history)
        {
            var expander = new Expander { Header = "Earlier saved text changes", HorizontalAlignment = HorizontalAlignment.Stretch };
            var body = new StackPanel { Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
            body.Children.Add(new SelectableTextBlock { Text = Preview(history), TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            var key = draft.Id + "history";
            var button = Ui.Action(_copied == key ? "Copied" : "Copy earlier text", () => CopyToClipboard(history, key), "quiet", icon: Symbol.Copy); button.HorizontalAlignment = HorizontalAlignment.Left;
            body.Children.Add(button);
            expander.Content = body;
            page.Children.Add(Ui.Card(Ui.Body(expander)));
        }
        page.Children.Add(Ui.Heading("Saved task details"));
        var rows = new List<(string, string)> { ("State", Row.Completed(record) ? "Completed" : "Open") };
        if (record.Long("priority") is >= 1 and <= 4 and var priority) rows.Add(("Priority", PriorityLabel.HasChip((int)priority) ? PriorityLabel.Short((int)priority) : "None"));
        if (record.StrOr("due_date").Length > 0) rows.Add(("Planned date", Day(record.StrOr("due_date"))));
        if (record.StrOr("due_time").Length > 0) rows.Add(("Planned time", record.StrOr("due_time")));
        if (record.StrOr("deadline_date").Length > 0) rows.Add(("Deadline", Day(record.StrOr("deadline_date"))));
        if (record.Long("duration_minutes") is > 0 and var minutes) rows.Add(("Estimate", TimeFormat.Duration((int)minutes)));
        rows.Add(("Attachments retained", (record.Arr("attachments")?.Count ?? 0).ToString(CultureInfo.InvariantCulture)));
        rows.Add(("Reminder choices retained", (record.Arr("reminder_specs")?.Count ?? 0).ToString(CultureInfo.InvariantCulture)));
        page.Children.Add(Details(rows.ToArray()));
        page.Children.Add(Ui.Text("The full task details and earlier edits remain in this encrypted draft. Copying text never changes a shared task.", "secondary"));
        if (draft.ConnectedRecoveryIds is { Count: > 0 })
        {
            page.Children.Add(Ui.Heading("Connected saved edits"));
            page.Children.Add(Ui.Text("A task copy includes this task only. Its connected list choices and discussion remain saved separately and are never replayed automatically.", "secondary"));
            page.Children.Add(Ui.Text("The linked saved edits are unavailable here. Your task draft is kept.", "secondary"));
        }
        page.Children.Add(Ui.Card(
            Ui.LinkRow("Review task copy", () => OpenCopy(draft), icon: Symbol.DocumentAdd),
            Ui.LinkRow(_copied == draft.Id ? "Copied" : "Copy saved text", () => CopyToClipboard(text, draft.Id), icon: Symbol.Copy),
            Ui.LinkRow("Delete saved draft", () => { _deleting = draft; Rebuild(); }, icon: Symbol.Delete, danger: true)));
    }

    // ------------------------------------------------------------------ copy

    void OpenCopy(TeamCompletionDraft draft)
    {
        _command = draft.CopyAttempt; _assignments = draft.CopyAttempt?.Assignments ?? false; _reminders = draft.CopyAttempt?.Reminders ?? false;
        _requestSaved = draft.CopyAttempt is not null; _review = null; _busy = false; _finished = false; _copyMessage = null;
        _page = Page.Copy; Rebuild();
    }

    void ResetCancelled()
    {
        _review = null; _command = null; _requestSaved = false; _finished = false;
        _copyMessage = "Saved copy request cancelled. Review your new choices before creating a task copy.";
    }

    /// <summary>A failure may follow a write that did persist: reload the exact saved request before allowing another choice.</summary>
    void AdoptSavedRequest(TeamCompletionDraft draft)
    {
        try
        {
            if (_host.Vault?.Load(draft.Id).CopyAttempt is { } saved) { _command = saved; _assignments = saved.Assignments; _reminders = saved.Reminders; _requestSaved = true; _selected = _host.Vault.Load(draft.Id); }
        }
        catch (Exception) { }
    }

    static string Failure(Exception e) => e is TeamWorkspaceUnavailable ? TeamMessages.Unavailable : e is BackendException { Kind: BackendErrorKind.AuthRequired } ? TeamMessages.SignInAgain : e.Message.Length > 0 ? e.Message : TeamCompletionDraft.InvalidMessage;

    async Task RunAsync(Func<Task> work, TeamCompletionDraft draft)
    {
        if (_busy) return;
        _busy = true; _copyMessage = null; Rebuild();
        var epoch = _epoch;
        try { await work().ConfigureAwait(false); }
        catch (OperationCanceledException) { _epoch++; return; }
        catch (Exception e) { await Dispatcher.UIThread.InvokeAsync(() => { _review = null; AdoptSavedRequest(draft); _copyMessage = Failure(e); }); }
        await Dispatcher.UIThread.InvokeAsync(() => { if (epoch == _epoch) { _busy = false; Rebuild(); } });
    }

    Task PreviewAsync(TeamCompletionDraft draft) => RunAsync(async () =>
    {
        var value = _command ?? TeamCompletionDraft.CopyCommand.Create(_assignments, _reminders);
        _command = value;
        var result = await _host.ReviewCopyAsync(draft, value).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() => { if (result.Cancelled) ResetCancelled(); else _review = result; });
    }, draft);

    Task CreateAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyReview expected) => RunAsync(async () =>
    {
        var result = await _host.CreateCopyAsync(draft, expected).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (result.Cancelled) { ResetCancelled(); return; }
            _review = result; _requestSaved = true; _finished = result.Task is not null;
            if (result.Task is null) _copyMessage = "The original copy is no longer available. Your draft remains saved.";
        });
    }, draft);

    Task ChangeChoicesAsync(TeamCompletionDraft draft) => RunAsync(async () =>
    {
        if (_command is not { } command) return;
        var result = await _host.CancelCopyAsync(draft, command).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (result.Cancelled) ResetCancelled();
            else { _review = result; _requestSaved = true; _finished = result.Task is not null; _copyMessage = "The copy was already created. Your original draft is kept."; }
        });
    }, draft);

    void BuildTaskDetails(List<Control?> rows, JsonObject task, TeamCompletionDraft draft)
    {
        void Add(string label, string value) => rows.Add(Ui.CountRow(label, value));
        if (task.StrOr("description").Length > 0)
        {
            var description = task.StrOr("description");
            rows.Add(Ui.Body(new SelectableTextBlock { Text = description.Length > 4000 ? description[..4000] : description, TextWrapping = Avalonia.Media.TextWrapping.Wrap }));
            if (description.Length > 4000) rows.Add(Ui.Body(Ui.Text("Preview shows the first 4,000 characters. The copy keeps the full notes.", "note")));
        }
        Add("State", Row.Completed(task) ? "Completed" : "Open");
        Add("Project", _host.ProjectName(draft.Scope.Project));
        if (task.Long("priority") is >= 1 and <= 4 and var priority) Add("Priority", PriorityLabel.HasChip((int)priority) ? PriorityLabel.Short((int)priority) : "None");
        if (task.StrOr("due_date").Length > 0) Add("Planned date", Day(task.StrOr("due_date")));
        if (task.StrOr("due_time").Length > 0) Add("Planned time", task.StrOr("due_time"));
        if (task.StrOr("time_zone").Length > 0) Add("Time zone", task.StrOr("time_zone"));
        if (task.StrOr("deadline_date").Length > 0) Add("Deadline", Day(task.StrOr("deadline_date")));
        if (task.Long("duration_minutes") is > 0 and var minutes) Add("Estimate", TimeFormat.Duration((int)minutes));
        if (task.StrOr("section_id").Length > 0) Add("Section", _host.SectionName(task.StrOr("section_id")) ?? "Saved section");
        var labels = task.Strings("labels");
        if (labels.Count > 0) Add("Labels", string.Join(", ", labels.Select(l => TeamTaskLabelsDraft.DisplayName(l) ?? "Unrecognized saved label")));
        if (Row.FlagOf(task["is_recurring"])) Add("Repeat", Recurrence.Summary(Recurrence.Effective(task)));
        Add("Assigned to", _host.AssigneeName(task));
        foreach (var value in Row.ListOf(task["reminder_specs"]))
        {
            if (ReminderSpec.FromRow(value) is { } spec) Add(spec.Enabled ? "Reminder" : "Reminder (off)", spec.Label);
            else rows.Add(Ui.Body(Ui.Text("Saved reminder choice", "secondary")));
        }
        if (task.Strings("reminders") is { Count: > 0 } other) Add("Other reminder choices", string.Join(", ", other));
    }

    void BuildCopy(StackPanel page, TeamCompletionDraft draft)
    {
        page.Children.Add(Back("Saved draft", () => { _page = Page.Detail; Rebuild(); }));
        page.Children.Add(Ui.Text("Review task copy", "inspectorTitle"));
        page.Children.Add(Ui.Card(Ui.Body(new StackPanel { Spacing = 6, Children =
        {
            Ui.Text("A separate task, with your details", "sectionHeader"),
            Ui.Text(draft.Record.StrOr("title").Length > 0 ? draft.Record.StrOr("title") : "Untitled task"),
            Ui.Text("Creates a new independent task in the original project. Your shared tasks and this encrypted draft are kept.", "secondary"),
            draft.MarkedForDeletion ? Ui.Text("You had marked this draft for deletion. Creating a copy brings its saved content back as a separate task.", "secondary") : new Border(),
        } })));
        var locked = _busy || _requestSaved || _finished;
        page.Children.Add(Ui.Heading("Copy choices"));
        page.Children.Add(Ui.Card(
            Ui.Row("Include assignments", trailing: Ui.Switch(_assignments, v => { _assignments = v; if (!_requestSaved) { _review = null; _command = null; } Rebuild(); }, !locked)),
            Ui.Row("Include reminders", trailing: Ui.Switch(_reminders, v => { _reminders = v; if (!_requestSaved) { _review = null; _command = null; } Rebuild(); }, !locked))));
        page.Children.Add(Ui.Text("Assignments must still belong to current project editors. Private or unsupported reminders need separate setup and cannot be activated by copying.", "secondary"));
        if (_requestSaved) page.Children.Add(Ui.Text("These choices belong to a saved copy request. Retrying checks the same task, so it cannot create a duplicate.", "secondary"));
        page.Children.Add(Ui.Heading("Details kept"));
        page.Children.Add(Ui.Card(Ui.Body(new StackPanel { Spacing = 6, Children =
        {
            Ui.Text("Task notes, checklist details and checked states, labels, planning, repeat settings, file references and supported extension data stay with the copy."),
            Ui.Text("The copy starts fresh completion history. Old discussion and saved comment drafts stay in this archive and are never published automatically.", "secondary"),
        } })));
        if (_review is { } review)
        {
            page.Children.Add(Ui.Heading(review.Recorded ? "Saved copy" : "New task preview"));
            var rows = new List<Control?>();
            if (review.Task is { } task)
            {
                rows.Add(Ui.Body(new TextBlock { Text = Row.Title(task), FontSize = 14, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "TextPrimary")));
                BuildTaskDetails(rows, task, draft);
                rows.Add(Ui.CountRow("Task attachments", (task.Arr("attachments")?.Count ?? 0).ToString(CultureInfo.InvariantCulture)));
            }
            else rows.Add(Ui.Body(Ui.Text(review.Cancelled ? "The saved copy request was cancelled. You can review new choices." : "This copy was created, but it is no longer available here. Retrying will not recreate it. Your full draft is kept.", "secondary")));
            page.Children.Add(Ui.Card(rows.ToArray()));
        }
        if (!string.IsNullOrEmpty(_copyMessage)) page.Children.Add(Ui.Text(_copyMessage, "secondary"));
        if (_finished) page.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
        {
            new FluentIcons.Avalonia.SymbolIcon { Symbol = Symbol.CheckmarkCircle, FontSize = 18 }.Res(TemplatedControl.ForegroundProperty, "Accent"),
            Ui.Text("Copy saved. Your draft is kept.", "sectionHeader"),
        } });
        else
        {
            var bar = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
            if (_requestSaved) bar.Children.Add(Ui.Action("Change copy choices", () => _ = ChangeChoicesAsync(draft), "quiet", !_busy));
            bar.Children.Add(Ui.Action(_requestSaved ? "Check saved copy" : "Review copy", () => _ = PreviewAsync(draft), _review?.Task is not null ? "quiet" : "primary", !_busy));
            if (_review is { Task: not null } ready) bar.Children.Add(Ui.Action(ready.Recorded ? "Finish saved copy" : "Create task copy", () => _ = CreateAsync(draft, ready), "primary", !_busy));
            page.Children.Add(bar);
        }
        if (_busy) page.Children.Add(Ui.Text("Checking saved task copy…", "secondary"));
    }

    sealed class RelayCommand(Action run) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => run();
    }
}
