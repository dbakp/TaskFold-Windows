using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Data;

/// <summary>
/// File ▸ Import from TickTick. Choose the CSV backup (TickTick ▸ Settings ▸ Account ▸ Generate Backup), preview through the shared import plan, confirm.
/// Runs entirely on this PC through <see cref="ImportWriter"/>: no server call, and tasks already imported are skipped on a second run.
/// </summary>
public sealed class TickTickImportView : UserControl
{
    readonly Func<Task<(string Name, string Text)?>> _pick;
    readonly Func<ImportWriter.Existing> _existing;
    readonly Func<IEnumerable<Mutation>, Task<bool>> _commit;
    readonly string _account;
    readonly StackPanel _body = new() { Spacing = 10 };
    string _fileName = "";
    string? _csv;
    bool _includeCompleted;
    ImportPlan? _plan;
    string? _error;
    string? _done;
    bool _busy;

    public TickTickImportView(string account, Func<Task<(string Name, string Text)?>> pick, Func<ImportWriter.Existing> existing, Func<IEnumerable<Mutation>, Task<bool>> commit)
    {
        _account = account; _pick = pick; _existing = existing; _commit = commit;
        Content = Ui.Page(_body);
        Refresh();
    }

    /// <summary>The view wired to the open workspace and a file picker.</summary>
    public static TickTickImportView ForCurrent(Visual? anchor)
    {
        var host = AppHost.Current;
        return new TickTickImportView(host.UserId,
            async () =>
            {
                if ((anchor is null ? null : TopLevel.GetTopLevel(anchor)) is not { } top) return null;
                var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Choose a TickTick backup", AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("TickTick backup (CSV)") { Patterns = ["*.csv"] }],
                });
                if (files.Count == 0) return null;
                await using var stream = await files[0].OpenReadAsync();
                using var reader = new StreamReader(stream);
                return (files[0].Name, await reader.ReadToEndAsync());
            },
            () => ImportWriter.Existing.Of(host.Snapshot), mutations => TaskActions.Current.SendAsync(mutations));
    }

    /// <summary>Previews and self tests: loads a backup without a picker.</summary>
    public void Load(string name, string csv) { _fileName = name; _csv = csv; Replan(); Refresh(); }

    async Task Choose()
    {
        var picked = await _pick();
        if (picked is null) return;
        Load(picked.Value.Name, picked.Value.Text);
    }

    void Replan()
    {
        _error = null; _done = null; _plan = null;
        if (_csv is null) return;
        try { _plan = TickTickBackupImport.Plan(_csv, new TickTickImportOptions { IncludeCompleted = _includeCompleted }); }
        catch (TickTickBackupException e) { _error = e.Line > 0 ? $"Line {e.Line}: {e.Message}" : e.Message; }
        catch (Exception) { _error = "This file could not be read as a TickTick backup."; }
    }

    async Task Import()
    {
        if (_plan is null || _busy) return;
        _busy = true; Refresh();
        try
        {
            var write = ImportWriter.Write(_plan, _account, _existing(), Wire.Day(DateOnly.FromDateTime(DateTime.Now)), DateTimeOffset.UtcNow);
            if (write.Mutations.Count == 0) _done = "Nothing new to import. Everything in this backup is already here.";
            else if (await _commit(write.Mutations)) _done = ImportWording.Added(write.TasksAdded, write.SubtasksAdded, write.ProjectsAdded, "TickTick") + " You can undo this with Edit ▸ Undo.";
            else _error = "Could not save the imported tasks. Nothing was changed.";
        }
        catch (Exception) { _error = "The import failed. Nothing was changed."; }
        _busy = false; Refresh();
    }

    void Refresh()
    {
        _body.Children.Clear();
        _body.Children.Add(Ui.Text("Import from TickTick", "screenTitle"));
        _body.Children.Add(Ui.Note("Bring your lists, folders, tags, tasks, checklists and repeats over from a TickTick backup file. Nothing changes in TickTick, and tasks you already imported are skipped. In TickTick, open Settings ▸ Account ▸ Generate Backup to get the CSV."));
        var pick = Ui.Action(_csv is null ? "Choose backup file" : "Choose another file", () => _ = Choose(), "quiet", !_busy);
        var include = Ui.Switch(_includeCompleted, v => { _includeCompleted = v; Replan(); Refresh(); }, !_busy);
        _body.Children.Add(Ui.Card(
            Ui.Row("Backup file", _csv is null ? "A .csv file from TickTick." : _fileName, pick),
            Ui.Row("Include completed tasks", "Off by default; completed tasks are counted but left out.", include)));
        if (_error is not null) { var t = Ui.Text(_error, "note"); t.Res(Avalonia.Controls.TextBlock.ForegroundProperty, "Danger"); _body.Children.Add(t); }
        if (_plan is { } plan && _done is null)
        {
            var p = plan.Preview(ImportWriter.AlreadyImported(plan, _existing()));
            _body.Children.Add(Ui.Heading("What will be imported"));
            _body.Children.Add(Ui.Card(Ui.Body(Ui.Text(p.Summary, "secondary"))));
            if (p.Rows.Count > 0)
                _body.Children.Add(Ui.Card(p.Rows.Select(r => (Control?)Ui.CountRow(r.From + "  →  " + r.To, r.Count.ToString())).ToArray()));
            if (p.AlreadyImportedLine is { } already) _body.Children.Add(Ui.Note(already + "; they are skipped."));
            if (p.Counts.CompletedSkipped > 0) _body.Children.Add(Ui.Note($"{p.Counts.CompletedSkipped} completed task{(p.Counts.CompletedSkipped == 1 ? "" : "s")} left out."));
            foreach (var n in p.Notes) _body.Children.Add(Ui.Note(n));
            if (p.Warnings.Count > 0)
            {
                _body.Children.Add(Ui.Heading($"{p.Warnings.Count} to look at"));
                _body.Children.Add(Ui.Card(p.Warnings.Take(12).Select(w => (Control?)Ui.Row(w.Text)).ToArray()));
                if (p.Warnings.Count > 12) _body.Children.Add(Ui.Note($"and {p.Warnings.Count - 12} more."));
            }
            if (_busy) { var working = new Avalonia.Controls.ProgressBar { IsIndeterminate = true, Height = 3 }; Avalonia.Automation.AutomationProperties.SetName(working, "Importing"); _body.Children.Add(working); }
            var go = Ui.Action(_busy ? "Importing…" : p.ImportTitle, () => _ = Import(), "primary", p.CanImport && !_busy);
            go.HorizontalAlignment = HorizontalAlignment.Right;
            _body.Children.Add(go);
        }
        if (_done is not null) { _body.Children.Add(Ui.Heading("Import finished")); _body.Children.Add(Ui.Card(Ui.Body(Ui.Text(_done, "secondary")))); }
    }
}
