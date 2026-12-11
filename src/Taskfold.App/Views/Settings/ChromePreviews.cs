using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>The preview screens of the chrome area (Settings, command bar, shortcuts, onboarding, import, backup, about). Fixture data only.</summary>
public static class ChromePreviews
{
    static AppHost Host()
    {
        var host = Preview.Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-chrome-" + Environment.ProcessId));
        FeatureRegistry.Register();
        return host;
    }

    static readonly AccountInfo SignedIn = new(AccountMode.Cloud, "sam@example.com", "Sam Rivera", "", 0, DateTimeOffset.Now.AddMinutes(-3), false, null);

    static Func<Window> Settings(SettingsTab tab, bool signedIn = false) => () =>
    {
        Host();
        return new Window { Width = 960, Height = 680, Title = "Settings", Content = new SettingsView(tab, signedIn ? SignedIn : null) };
    };

    static Func<Window> Dialog(Func<Control> make, double width, double height) => () => { Host(); return new Window { Width = width, Height = height, Content = make() }; };

    /// <summary>The command bar as it sits over the app: a dimmed backdrop and the card.</summary>
    static Func<Window> PaletteScreen(string query) => () =>
    {
        Host();
        var view = new Palette.PaletteView(Palette.PaletteView.CurrentCatalog, Palette.PaletteView.CurrentCommands, query) { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top, Margin = new Avalonia.Thickness(0, 90, 0, 0) };
        var back = new Grid { Children = { view } }.Res(Panel.BackgroundProperty, "Scrim");
        return new Window { Width = 900, Height = 640, Content = back };
    };

    static Func<Window> Import() => () =>
    {
        var host = Host();
        var view = new Data.ImportView(_ => throw new InvalidOperationException("Previews never call the service."), host.UserId, true, () => { });
        view.Prime(new System.Text.Json.Nodes.JsonObject
        {
            ["preview"] = true, ["sourceAccount"] = "todoist-sample-1", ["warnings"] = new System.Text.Json.Nodes.JsonArray("“Pay rent”: a recurring task whose pattern Taskfold simplifies.", "“Ship Q3 report”: a reminder in a location is not imported."),
            ["counts"] = new System.Text.Json.Nodes.JsonObject { ["projects"] = 6, ["sections"] = 11, ["labels"] = 9, ["tasks"] = 132, ["subtasks"] = 41, ["comments"] = 18 },
        });
        return new Window { Width = 560, Height = 760, Title = "Import from Todoist", Content = view };
    };

    static Func<Window> Backup() => () =>
    {
        var host = Host();
        Data.BackupView.Vault(host).Save(host.Snapshot, "Daily");
        var view = new Data.BackupView(host);
        var backup = Taskfold.Core.WorkspaceBackup.Make(host.Snapshot, host.UserId, DateTimeOffset.Now.AddDays(-2));
        var extra = backup.Tables["tasks"].Where(t => t.StrOr("parent_id").Length == 0).Take(3).Select((t, i) => { var c = t.Clone(); c["id"] = Guid.NewGuid().ToString(); c["parent_id"] = null; c["title"] = new[] { "Call the dentist", "Book the train to Porto", "Renew passport" }[i]; return c; }).ToList();
        foreach (var table in backup.Tables.Keys.Where(k => k is not ("projects" or "tasks" or "labels")).ToList()) backup.Tables.Remove(table);
        backup.Tables["tasks"].RemoveAll(t => t.StrOr("parent_id").Length > 0);
        backup.Tables["tasks"].AddRange(extra);
        view.Stage(backup, "Taskfold backup 2026-12-03.json");
        return new Window { Width = 560, Height = 860, Title = "Back Up and Restore", Content = view };
    };

    static Func<Window> Welcome() => () =>
    {
        Host();
        return new Window { Width = 460, Height = 560, Title = "Welcome", Content = new Onboarding.WelcomeView(true, () => { }, () => { }) };
    };

    static Func<Window> WelcomeProgress() => () =>
    {
        Host();
        var done = new HashSet<Taskfold.Core.Onboarding.Key> { Taskfold.Core.Onboarding.Key.AddTask, Taskfold.Core.Onboarding.Key.WorkingHours };
        return new Window { Width = 460, Height = 560, Title = "Welcome", Content = new Onboarding.WelcomeView(false, () => { }, () => { }, new Taskfold.Core.Onboarding.Progress(done)) };
    };

    public static IEnumerable<(string Name, Func<Window> Make)> All()
    {
        yield return ("settings-general", Settings(SettingsTab.General));
        yield return ("settings-reminders", Settings(SettingsTab.Reminders));
        yield return ("settings-appearance", Settings(SettingsTab.Appearance));
        yield return ("settings-agents", Settings(SettingsTab.Agents));
        yield return ("settings-account", Settings(SettingsTab.Account, signedIn: true));
        yield return ("settings-account-local", Settings(SettingsTab.Account));
        yield return ("settings-privacy", Settings(SettingsTab.Privacy));
        yield return ("settings-planning", Settings(SettingsTab.Planning));
        yield return ("settings-desktop", Settings(SettingsTab.Desktop));
        yield return ("settings-data", Settings(SettingsTab.Data, signedIn: true));
        yield return ("settings-data-local", Settings(SettingsTab.Data));
        yield return ("settings-about", Settings(SettingsTab.About));
        yield return ("palette", PaletteScreen(""));
        yield return ("palette-search", PaletteScreen("re"));
        yield return ("shortcuts", Dialog(() => new Palette.ShortcutsView(), 660, 700));
        yield return ("import", Import());
        yield return ("backup", Backup());
        yield return ("onboarding", Welcome());
        yield return ("onboarding-progress", WelcomeProgress());
        yield return ("about", Dialog(() => new AboutView(), 380, 360));
    }
}
