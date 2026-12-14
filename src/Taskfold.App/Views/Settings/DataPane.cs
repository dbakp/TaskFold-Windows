using System;
using System.Collections.Generic;
using Avalonia.Controls;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings ▸ Data: where your tasks are stored and synced, importing from other apps, backups and export.</summary>
public static class DataPane
{
    public static Control Build(AccountInfo info, Action<string> toast)
    {
        var host = AppHost.Current;
        var cloud = info.Mode == AccountMode.Cloud;
        var local = info.Mode == AccountMode.Local;
        var page = new List<Control?>();

        // ---- Storage and sync ----
        var storage = new List<Control?>
        {
            Ui.Row("Storage", cloud ? "Your workspace is on your account and on this PC." : local ? "Your tasks are saved only on this PC." : "Open a workspace to see its data here.",
                Ui.Text(info.Mode == AccountMode.SignedOut ? "No workspace" : local ? "This PC" : "Account and this PC", "secondary", wrap: false)),
        };
        if (cloud)
        {
            storage.Add(Ui.Row("Pending changes", "Changes on this PC that have not reached your account yet.", Ui.Text(info.Pending.ToString(), "secondary meta", wrap: false)));
            storage.Add(Ui.Row("Last sync", info.Syncing ? "Syncing now" : info.LastSync is { } at ? at.ToLocalTime().ToString("g") : "Not yet",
                Ui.Action(info.Syncing ? "Syncing" : "Sync now", () => host.SyncNow(), "quiet", !info.Syncing)));
            if (info.Notice is { Length: > 0 } notice) storage.Add(Ui.Body(Ui.Note(notice)));
        }
        page.Add(Ui.Card(storage.ToArray()));

        // ---- Import ----
        page.Add(Ui.Heading("Import"));
        page.Add(Ui.Card(
            Ui.LinkRow("Todoist", () => Shell.Run("file.import"), "Bring over projects and tasks from Todoist.", Symbol.ArrowImport),
            Ui.LinkRow("TickTick", () => Shell.Run("file.import.ticktick"), "Bring over lists and tasks from a TickTick backup file.", Symbol.ArrowImport)));

        if (info.Mode != AccountMode.SignedOut)
        {
            var settings = host.Settings;
            page.Add(Ui.Heading("Back up and restore"));
            page.Add(Ui.Card(
                Ui.LinkRow("Back up now", () => Shell.Run("file.backup"), "Make an encrypted recovery copy on this PC.", Symbol.SaveArrowRight),
                Ui.LinkRow("Restore from file", () => Shell.Run("file.restore"), "Pick a backup file and review it before anything changes.", Symbol.ArrowReset),
                Ui.Row("Daily recovery copies", "Keeps up to 20 encrypted copies on this PC.", Ui.Switch(DailyBackup.Enabled(settings), v => { settings.Set(DailyBackup.SettingKey, v); if (v) _ = DailyBackup.RunIfDueAsync(host); }))));

            page.Add(Ui.Heading("Export"));
            page.Add(Ui.Card(
                Ui.LinkRow("Export workspace", () => Shell.Run("file.export"), "Save a portable JSON copy for another device.", Symbol.ArrowExport),
                Ui.Body(Ui.Note("Exported files contain your workspace data. Keep them somewhere private."))));
        }
        return Ui.TitledPage("Data", page.ToArray());
    }
}
