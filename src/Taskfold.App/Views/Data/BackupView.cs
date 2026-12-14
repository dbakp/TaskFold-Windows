using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Data;

/// <summary>File ▸ Back Up and Restore. Recovery copies (encrypted, kept on this PC), export to a file, and restore with a preview.</summary>
public sealed class BackupView : UserControl
{
    readonly AppHost _host;
    readonly RecoveryVault _vault;
    readonly StackPanel _body = new() { Spacing = 10 };
    WorkspaceBackup? _staged;
    string _stagedName = "";
    RestorePolicy _policy = RestorePolicy.KeepCurrent;
    string? _message;
    bool _messageIsError;

    public BackupView(AppHost host)
    {
        _host = host;
        _vault = Vault(host);
        Content = Ui.Page(_body);
        Refresh();
        void WarningChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(Refresh);
        AttachedToVisualTree += (_, _) => DailyBackup.WarningChanged += WarningChanged;
        DetachedFromVisualTree += (_, _) => DailyBackup.WarningChanged -= WarningChanged;
    }

    public static RecoveryVault Vault(AppHost host) => new(host.Paths.Backups, PlatformServices.CreateSecretVault(host.Paths), host.UserId);

    /// <summary>Backs up now when a copy is due (called at launch and after sign-in when daily copies are on).</summary>
    public static void RunDaily(AppHost host) => _ = DailyBackup.RunIfDueAsync(host);   // a failed copy never disturbs the app: it becomes DailyBackup.Warning

    /// <summary>Preview screens: shows a staged restore without a file picker.</summary>
    public void Stage(WorkspaceBackup backup, string name) { _staged = backup; _stagedName = name; Refresh(); }

    void Say(string text, bool error = false) { _message = text; _messageIsError = error; Refresh(); }

    TopLevel? Top => TopLevel.GetTopLevel(this) ?? (Dialogs.Owner is { } o ? TopLevel.GetTopLevel(o) : null);

    void BackUpNow()
    {
        try { var entry = _vault.Save(_host.Snapshot, "Manual"); Say($"Saved a recovery copy with {entry.Records} items."); }
        catch (Exception e) { Say(e.Message, true); }
    }

    public static async Task ExportAsync(AppHost host, TopLevel? top, Action<string, bool> say)
    {
        try
        {
            var backup = WorkspaceBackup.Make(host.Snapshot, host.UserId, DateTimeOffset.UtcNow, extraUnsynced: host.SyncState.PendingCount);
            await SaveToFileAsync(top, "Export workspace", $"Taskfold backup {DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}.json", "Taskfold backup", backup.Data(),
                "Exported your workspace. Keep the file somewhere safe: it is not encrypted.", say);
        }
        catch (Exception e) { say(e.Message, true); }
    }

    /// <summary>
    /// Asks where to save and writes the bytes there. Test seam: the self test sets <see cref="SavePicker"/> to answer for the dialog, because the
    /// real picker is an operating-system window.
    /// </summary>
    public static async Task SaveToFileAsync(TopLevel? top, string title, string suggestedName, string typeName, byte[] data, string done, Action<string, bool> say)
    {
        try
        {
            if (SavePicker is { } pick)
            {
                if (await pick(suggestedName, data) is { } path) say(done, false);
                return;
            }
            if (top is null) { say("Taskfold could not open the save dialog. Try again from the main window.", true); return; }
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = title, SuggestedFileName = suggestedName, DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType(typeName) { Patterns = ["*.json"] }],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(data);
            say(done, false);
        }
        catch (Exception e) { say(e.Message, true); }
    }

    /// <summary>Self tests answer the save dialog with this: given the suggested name and the bytes, returns where it saved (null = cancelled).</summary>
    public static Func<string, byte[], Task<string?>>? SavePicker { get; set; }

    static string Stamp(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HHmm", System.Globalization.CultureInfo.InvariantCulture);

    async Task ExportCopyAsync(RecoveryEntry entry)
    {
        byte[] data;
        try { data = _vault.ExportCopy(entry); }
        catch (Exception e) { Say(e.Message, true); return; }
        await SaveToFileAsync(Top, "Export recovery copy", $"Taskfold recovery copy {Stamp(entry.CreatedAt)}.json", "Taskfold backup", data,
            "Exported the recovery copy. Keep the file somewhere safe: it is not encrypted.", Say);
    }

    async Task ExportUnsentAsync(UnsentEdit edit)
        => await SaveToFileAsync(Top, "Export original edit", $"Taskfold unsent edit {Stamp(edit.SavedAt)}.json", "Taskfold unsent edit", edit.ExportData(),
            "Exported the original edit. It is not a workspace backup, and it is not encrypted.", Say);

    async Task ExportPreservedAsync(PreservedWorkspaceFile file)
    {
        byte[] data;
        try { data = await File.ReadAllBytesAsync(file.Path); }
        catch (Exception e) { Say("Taskfold could not read the preserved file. " + e.Message, true); return; }
        await SaveToFileAsync(Top, "Export original file", $"Taskfold preserved workspace {Stamp(file.PreservedAt)}.json", "Preserved workspace file", data,
            "Exported the original file. It may be damaged and is not a portable backup.", Say);
    }

    /// <summary>Adds the unsent edit to the Inbox as a new task (what was typed is kept whole), then drops the copy. A task is real data: the copy is only dropped once it is saved.</summary>
    public async Task AddUnsentToInboxAsync(UnsentEdit edit)
    {
        try
        {
            // The words are kept exactly as typed (no quick-entry reading): this is a copy of an edit, not a new capture.
            var row = MutationCapture.NewTask(_host.UserId);
            row["title"] = edit.InboxTitle;
            if (edit.InboxNotes.Length > 0) row["description"] = edit.InboxNotes;
            if (!await TaskActions.Current.RunAsync([RowEdit.Insert(row)])) { Say("Taskfold could not add the Inbox copy. The unsent edit is still kept here.", true); return; }
            _vault.DiscardUnsent(edit.TaskId);
            Say("Added an Inbox copy of the unsent edit.");
        }
        catch (Exception e) { Say(e.Message, true); }
    }

    void DiscardUnsent(UnsentEdit edit) { _vault.DiscardUnsent(edit.TaskId); Say("Discarded the unsent edit."); }

    public async Task PickRestoreAsync()
    {
        try
        {
            if (Top is not { } top) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Restore from a backup", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Taskfold backup") { Patterns = ["*.json"] }],
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            _staged = WorkspaceBackup.Read(memory.ToArray()); _stagedName = files[0].Name; _message = null;
            Refresh();
        }
        catch (BackupFailure e) { Say(e.Message, true); }
        catch (Exception e) { Say("Taskfold could not read that file. " + e.Message, true); }
    }

    async Task ConfirmRestore(RestorePlan plan)
    {
        try
        {
            try { _vault.Save(_host.Snapshot, "Before restore"); } catch { /* the restore itself matters more */ }
            if (!await _host.CommitAsync(plan.Changes)) { Say("Taskfold could not apply the backup. Open a workspace and try again.", true); return; }
            _staged = null;
            Say($"Restored {plan.Total} items. A copy of what you had before is in Recovery copies.");
        }
        catch (Exception e) { Say(e.Message, true); }
    }

    void Refresh()
    {
        _body.Children.Clear();
        _body.Children.Add(Ui.Text("Back up and restore", "screenTitle"));
        _body.Children.Add(Ui.Note("Recovery copies are encrypted and stay on this PC. An exported file is plain JSON you can keep anywhere."));
        if (_message is not null)
        {
            var text = Ui.Text(_message, "note");
            if (_messageIsError) text.Res(TextBlock.ForegroundProperty, "Danger");
            _body.Children.Add(text);
        }

        _body.Children.Add(Ui.Card(
            Ui.ActionRow("Back up now", BackUpNow, FluentIcons.Common.Symbol.ArrowDownload),
            Ui.ActionRow("Export to a file…", () => _ = ExportAsync(_host, Top, Say), FluentIcons.Common.Symbol.DocumentArrowRight),
            Ui.Row("Daily recovery copies", "Keep the 20 newest copies, one a day while Taskfold is open.", Ui.Switch(DailyBackup.Enabled(_host.Settings), v => { _host.Settings.Set(DailyBackup.SettingKey, v); if (v) _ = DailyBackup.RunIfDueAsync(_host); }))));
        if (DailyBackup.Warning is { } warning)
        {
            var failed = Ui.Text(warning, "note"); failed.Res(TextBlock.ForegroundProperty, "Danger");
            _body.Children.Add(failed);
        }

        _body.Children.Add(Ui.Heading("Restore"));
        if (_staged is null)
        {
            _body.Children.Add(Ui.Card(Ui.ActionRow("Restore from a file…", () => _ = PickRestoreAsync(), FluentIcons.Common.Symbol.DocumentArrowLeft)));
        }
        else
        {
            RestorePlan? plan = null; string? problem = null;
            try { plan = _staged.Plan(_host.Snapshot, _host.UserId, _policy, childRows: true); } catch (BackupFailure e) { problem = e.Message; }
            _body.Children.Add(StagedCard(plan, problem));
        }

        // Saved team drafts live on a device-private shelf; the row appears only for a signed-in cloud account with teams on.
        if (Taskfold.App.Views.Teams.SavedTeamDraftsView.EntryRow() is { } teamDrafts) _body.Children.Add(Ui.Card(teamDrafts));

        // What was typed into a task and never saved (a refused save, a quit, a crash): kept encrypted, apart from the daily copies.
        var unsent = UnsentList();
        if (unsent.Count > 0)
        {
            _body.Children.Add(Ui.Heading("Unsent task edits"));
            _body.Children.Add(Ui.Card(unsent.Select(u =>
            {
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                buttons.Children.Add(Ui.Action("Add to Inbox", () => _ = AddUnsentToInboxAsync(u)));
                buttons.Children.Add(Ui.Action("Export original…", () => _ = ExportUnsentAsync(u)));
                buttons.Children.Add(Ui.Action("Discard", () => DiscardUnsent(u)));
                return (Control?)Ui.Row(u.Summary, "Kept " + TimeFormat.DayAndTime(u.SavedAt.LocalDateTime), buttons);
            }).ToArray()));
            _body.Children.Add(Ui.Note("Full edits stay encrypted on this PC, apart from daily copies. Add a separate Inbox copy, or export the original privately for repair. An original-edit file is not a workspace backup."));
        }

        var preserved = PreservedFiles();
        if (preserved.Count > 0)
        {
            _body.Children.Add(Ui.Heading("Preserved workspace files"));
            _body.Children.Add(Ui.Card(preserved.Select(p => (Control?)Ui.Row("Original file · " + TimeFormat.DayAndTime(p.PreservedAt.LocalDateTime), "Taskfold could not read this file, so it was set aside untouched.",
                Ui.Action("Export original…", () => _ = ExportPreservedAsync(p)))).ToArray()));
            _body.Children.Add(Ui.Note("These files may be damaged and are not portable backups. Export one only to a private place, for repair. Restoring a recovery copy below brings your work back."));
        }

        _body.Children.Add(Ui.Heading("Recovery copies"));
        List<RecoveryEntry> entries;
        try { entries = _vault.Entries(); } catch { entries = []; }
        if (entries.Count == 0) _body.Children.Add(Ui.Card(Ui.Row("No copies yet", "Use Back up now, or turn on daily copies.")));
        else
        {
            _body.Children.Add(Ui.Card(entries.Select(e =>
            {
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                buttons.Children.Add(Ui.Action("Restore…", () => Open(e)));
                buttons.Children.Add(Ui.Action("Export copy…", () => _ = ExportCopyAsync(e)));
                return (Control?)Ui.Row(TimeFormat.DayAndTime(e.CreatedAt.LocalDateTime), $"{e.Kind} · {e.Records} items", buttons);
            }).ToArray()));
        }
    }

    /// <summary>The unsent edits worth showing: a copy whose task already holds everything in it (the save landed after all) is dropped.</summary>
    List<UnsentEdit> UnsentList()
    {
        try
        {
            var all = _vault.UnsentEdits();
            var shown = new List<UnsentEdit>();
            foreach (var edit in all)
            {
                if (UnsentKeeper.IsStale(_host, edit)) _vault.DiscardUnsent(edit.TaskId); else shown.Add(edit);
            }
            return shown;
        }
        catch (Exception) { return []; }
    }

    /// <summary>The files the workspace loaders set aside because they could not read them (this account's cache, and the on-device workspace).</summary>
    List<PreservedWorkspaceFile> PreservedFiles()
    {
        try { return PreservedWorkspaceFile.Find(_host.Paths.Cache, Path.Combine(_host.Paths.Cache, _host.UserId)); }
        catch (Exception) { return []; }
    }

    void Open(RecoveryEntry entry)
    {
        try { _staged = _vault.Open(entry); _stagedName = "Recovery copy from " + TimeFormat.DayAndTime(entry.CreatedAt.LocalDateTime); _message = null; Refresh(); }
        catch (Exception e) { Say(e.Message, true); }
    }

    Control StagedCard(RestorePlan? plan, string? problem)
    {
        var stack = new StackPanel { Spacing = 10 };
        var rows = new List<Control?> { Ui.Row(_stagedName, plan is null ? null : $"Backup made {(Wire.ParseInstant(_staged!.CreatedAt) is { } at ? TimeFormat.DayAndTime(at.LocalDateTime) : _staged.CreatedAt)}") };
        if (problem is not null)
        {
            var text = Ui.Text(problem, "note"); text.Res(TextBlock.ForegroundProperty, "Danger");
            stack.Children.Add(Ui.Card(rows.ToArray())); stack.Children.Add(text);
            stack.Children.Add(Ui.Action("Choose another file", () => { _staged = null; Refresh(); }));
            return stack;
        }
        rows.Add(Ui.Row("If there is a clash", null, Ui.Segmented([(RestorePolicy.KeepCurrent.Title(), "keep"), (RestorePolicy.BackupValues.Title(), "backup")], _policy == RestorePolicy.KeepCurrent ? "keep" : "backup",
            v => { _policy = v == "keep" ? RestorePolicy.KeepCurrent : RestorePolicy.BackupValues; Refresh(); }, 120)));
        rows.Add(Ui.CountRow("Adds", plan!.Added.ToString()));
        rows.Add(Ui.CountRow("Updates", plan.Updated.ToString()));
        rows.Add(Ui.CountRow("Already here, left alone", plan.Kept.ToString()));
        foreach (var (table, count) in plan.Counts.OrderByDescending(c => c.Value).Take(6))
            rows.Add(Ui.CountRow(Pretty(table), count.ToString()));
        stack.Children.Add(Ui.Card(rows.ToArray()));
        foreach (var warning in plan.Warnings.Take(6)) stack.Children.Add(Ui.Note(warning));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Ui.Action("Cancel", () => { _staged = null; Refresh(); }));
        buttons.Children.Add(Ui.Action(plan.Total == 0 ? "Nothing to restore" : $"Restore {plan.Total} items", () => _ = ConfirmRestore(plan), "primary", plan.Total > 0));
        stack.Children.Add(buttons);
        return stack;
    }

    static string Pretty(string table) => char.ToUpperInvariant(table[0]) + table[1..].Replace('_', ' ');
}
