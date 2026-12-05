using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Data;

/// <summary>File ▸ Print List / Export List as CSV: the list on screen becomes a printable page (opened in the browser) or a CSV file.</summary>
public static class PrintExport
{
    /// <summary>The visible list as a print document. Falls back to every open task when there is no list on screen.</summary>
    public static PrintDocument Capture()
    {
        var host = AppHost.Current;
        var groups = new List<(string Title, IReadOnlyList<JsonObject> Tasks)>();
        string title, subtitle;
        if (Shell.Model is { IsListSection: true } model && model.Rows.Count > 0)
        {
            title = model.Title; subtitle = model.Subtitle;
            string? header = null; var current = new List<JsonObject>();
            void Flush() { if (current.Count > 0) groups.Add((header ?? "", current)); current = new List<JsonObject>(); }
            foreach (var row in model.Rows)
            {
                if (row is Models.HeaderRow h) { Flush(); header = h.Title; }
                else if (row is Models.TaskLine t) current.Add(t.Record);
            }
            Flush();
        }
        else
        {
            title = "All open tasks"; subtitle = "";
            groups.Add(("", host.Rows("tasks").Where(t => !t.Bool("completed") && t.StrOr("parent_id").Length == 0).ToList()));
        }
        if (subtitle.Length == 0) subtitle = DateTime.Now.ToString("dddd, d MMMM yyyy");
        var byParent = host.Rows("tasks").Where(t => t.StrOr("parent_id").Length > 0).GroupBy(t => t.StrOr("parent_id")).ToDictionary(g => g.Key, g => (IReadOnlyList<JsonObject>)g.ToList());
        var options = new PrintOptions { Children = id => byParent.TryGetValue(id, out var kids) ? kids : [] };
        return PrintDocument.Capture(title, subtitle, groups, host.Rows("projects").ToList(), host.Rows("labels").ToList(), options: options);
    }

    /// <summary>Writes the printable page to a temporary file and opens it in the default browser, where Ctrl+P prints it.</summary>
    public static async Task PrintAsync()
    {
        try
        {
            var html = PrintHtml.Render(Capture());
            var path = Path.Combine(Path.GetTempPath(), $"taskfold-print-{Guid.NewGuid():N}.html");
            await File.WriteAllTextAsync(path, html);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Shell.Toast?.Invoke("Opened in your browser. Press Ctrl+P there to print.");
        }
        catch (FeatureFailure failure) { await Dialogs.MessageAsync("Can’t print this list", failure.Message); }
        catch (Exception e) { await Dialogs.MessageAsync("Can’t print this list", e.Message); }
    }

    /// <summary>Saves the list as a CSV file.</summary>
    public static async Task ExportCsvAsync()
    {
        try
        {
            var document = Capture();
            var output = TaskRowCsv.Make(document);
            var top = Dialogs.Owner is { } owner ? TopLevel.GetTopLevel(owner) : null;
            if (top is null) return;
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export list as CSV", SuggestedFileName = Safe(document.Title) + ".csv", DefaultExtension = "csv",
                FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(output.Data);
            Shell.Toast?.Invoke($"Exported {output.Rows.Count - 1} rows.");
        }
        catch (Exception e) { await Dialogs.MessageAsync("Can’t export this list", e.Message); }
    }

    static string Safe(string name)
    {
        var clean = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)).Trim();
        return clean.Length == 0 ? "Taskfold list" : clean;
    }
}
