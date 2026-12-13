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
    }

    public static RecoveryVault Vault(AppHost host) => new(host.Paths.Backups, PlatformServices.CreateSecretVault(host.Paths), host.UserId);

    /// <summary>Backs up now when a copy is due (called at launch and after sign-in when daily copies are on).</summary>
    public static void RunDaily(AppHost host)
    {
        try
        {
            if (!host.Settings.Bool("dailyBackups.enabled", false) || host.Mode == AccountMode.SignedOut) return;
            if (host.Snapshot.RowsOf("tasks").Count == 0) return;
            var vault = Vault(host);
            if (vault.DailyDue()) vault.Save(host.Snapshot, "Daily");
        }
        catch { /* a failed daily copy must never disturb the app */ }
    }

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
            if (top is null) { say("Taskfold could not open the save dialog. Try again from the main window.", true); return; }
            var backup = WorkspaceBackup.Make(host.Snapshot, host.UserId, DateTimeOffset.UtcNow, extraUnsynced: host.SyncState.PendingCount);
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export workspace", SuggestedFileName = $"Taskfold backup {DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}.json", DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("Taskfold backup") { Patterns = ["*.json"] }],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(backup.Data());
            say("Exported your workspace. Keep the file somewhere safe: it is not encrypted.", false);
        }
        catch (Exception e) { say(e.Message, true); }
    }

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
            Ui.Row("Daily recovery copies", "Keep the 20 newest copies, one a day while Taskfold is open.", Ui.Switch(_host.Settings.Bool("dailyBackups.enabled", false), v => _host.Settings.Set("dailyBackups.enabled", v)))));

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

        _body.Children.Add(Ui.Heading("Recovery copies"));
        List<RecoveryEntry> entries;
        try { entries = _vault.Entries(); } catch { entries = []; }
        if (entries.Count == 0) _body.Children.Add(Ui.Card(Ui.Row("No copies yet", "Use Back up now, or turn on daily copies.")));
        else
        {
            _body.Children.Add(Ui.Card(entries.Select(e => (Control?)Ui.Row(
                e.CreatedAt.LocalDateTime.ToString("d MMM yyyy, HH:mm"), $"{e.Kind} · {e.Records} items",
                Ui.Action("Restore…", () => Open(e)))).ToArray()));
        }
    }

    void Open(RecoveryEntry entry)
    {
        try { _staged = _vault.Open(entry); _stagedName = "Recovery copy from " + entry.CreatedAt.LocalDateTime.ToString("d MMM yyyy, HH:mm"); _message = null; Refresh(); }
        catch (Exception e) { Say(e.Message, true); }
    }

    Control StagedCard(RestorePlan? plan, string? problem)
    {
        var stack = new StackPanel { Spacing = 10 };
        var rows = new List<Control?> { Ui.Row(_stagedName, plan is null ? null : $"Backup made {(Wire.ParseInstant(_staged!.CreatedAt) is { } at ? at.LocalDateTime.ToString("d MMM yyyy, HH:mm") : _staged.CreatedAt)}") };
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
