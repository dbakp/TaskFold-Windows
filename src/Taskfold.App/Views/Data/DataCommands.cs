using System.Collections.Generic;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Data;

/// <summary>The File menu's data commands.</summary>
public static class DataCommands
{
    public static void Register()
    {
        Shell.Add("file.import", "Import from Todoist…", "File", null, OpenImport, separator: true);
        Shell.Add("file.import.ticktick", "Import from TickTick…", "File", null, OpenTickTick);
        Shell.Add("file.backup", "Back Up and Restore…", "File", null, () => OpenBackup(restore: false));
        Shell.Add("file.export", "Export Workspace…", "File", null, () => _ = BackupView.ExportAsync(AppHost.Current, Dialogs.Owner is { } o ? TopLevel.GetTopLevel(o) : null,
            (text, error) => { if (error) _ = Dialogs.MessageAsync("Export", text); else Shell.Toast?.Invoke(text); }));
        Shell.Add("file.restore", "Restore from Backup…", "File", null, () => OpenBackup(restore: true));
        Shell.Add("file.print", "Print or Export…", "File", "Ctrl+P", () => _ = PrintExport.PrintAsync(), separator: true);
        Shell.Add("file.exportcsv", "Export List as CSV…", "File", null, () => _ = PrintExport.ExportCsvAsync());
    }

    static void OpenImport()
    {
        var host = AppHost.Current;
        var view = new ImportView(request => host.Backend.ImportTodoistAsync(request), host.UserId, host.Mode == AccountMode.Cloud, () => host.SyncNow());
        _ = Dialogs.ShowAsync(Dialogs.Make("Import from Todoist", view, 560, 640));
    }

    static void OpenTickTick()
    {
        var window = Dialogs.Make("Import from TickTick", new Border(), 560, 640);
        window.Content = TickTickImportView.ForCurrent(window);
        _ = Dialogs.ShowAsync(window);
    }

    static void OpenBackup(bool restore)
    {
        var view = new BackupView(AppHost.Current);
        var window = Dialogs.Make("Back Up and Restore", view, 560, 680);
        if (restore) window.Opened += async (_, _) => await view.PickRestoreAsync();
        _ = Dialogs.ShowAsync(window);
    }
}
