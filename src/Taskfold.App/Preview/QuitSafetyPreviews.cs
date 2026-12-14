using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Data;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Data-safety screens: Back up and restore with an unsent edit and a preserved file, and the saved filter that cannot be read.</summary>
public static class QuitSafetyPreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("backup-recovery", () =>
        {
            var host = Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-recovery-" + Environment.ProcessId));
            FeatureRegistry.Register();
            var vault = BackupView.Vault(host);
            vault.Save(host.Snapshot, "Daily");
            vault.Save(host.Snapshot, "Manual");
            var task = host.Rows("tasks").First(t => !t.Bool("completed") && t.Str("parent_id") is null);
            vault.SaveUnsent(new UnsentEdit(task.Id(), task.StrOr("title"), task.StrOr("title") + " (new wording)", "Notes typed just before the app closed.", null, DateTimeOffset.UtcNow.AddMinutes(-4)));
            var second = host.Rows("tasks").First(t => t.Id() != task.Id() && !t.Bool("completed") && t.Str("parent_id") is null);
            vault.SaveUnsent(new UnsentEdit(second.Id(), second.StrOr("title"), null, null, "A comment that was never sent.", DateTimeOffset.UtcNow.AddHours(-2)));
            var set = PreservedWorkspaceFile.AsideName(Path.Combine(host.Paths.Cache, "signed-out.json"), DateTimeOffset.UtcNow.AddDays(-1));
            File.WriteAllText(set, "{ unreadable");
            var window = new Window { Width = 760, Height = 1100, Content = new BackupView(host) };
            window.Show();
            Pump();
            return window;
        });
        yield return ("filter-unavailable", () =>
        {
            var host = Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-filter-" + Environment.ProcessId));
            FeatureRegistry.Register();
            var broken = new JsonObject { ["id"] = Rec.NewId(), ["user_id"] = host.UserId, ["name"] = "Old filter", ["order_index"] = 9, ["query_ast"] = new JsonObject { ["op"] = "nonsense" } };
            TaskActions.Current.SaveRowAsync("saved_views", broken).GetAwaiter().GetResult();
            host.Settings.Set(AppSettings.Section, TaskScope.Saved(broken.Id()).PreferenceKey);
            var window = new MainWindow { Width = 1380, Height = 840 };
            window.Show();
            Pump();
            return window;
        });
    }

    static void Pump() { for (var i = 0; i < 8; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
}
