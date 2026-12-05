using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Controls;
using Taskfold.App.Services;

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
        return new Window { Width = 660, Height = 760, Title = "Settings", Content = new SettingsView(tab, signedIn ? SignedIn : null) };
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

    public static IEnumerable<(string Name, Func<Window> Make)> All()
    {
        yield return ("settings-general", Settings(SettingsTab.General));
        yield return ("settings-reminders", Settings(SettingsTab.Reminders));
        yield return ("settings-appearance", Settings(SettingsTab.Appearance));
        yield return ("settings-agents", Settings(SettingsTab.Agents));
        yield return ("settings-account", Settings(SettingsTab.Account, signedIn: true));
        yield return ("settings-account-local", Settings(SettingsTab.Account));
        yield return ("settings-privacy", Settings(SettingsTab.Privacy));
        yield return ("palette", PaletteScreen(""));
        yield return ("palette-search", PaletteScreen("re"));
        yield return ("shortcuts", Dialog(() => new Palette.ShortcutsView(), 660, 700));
        yield return ("about", Dialog(() => new AboutView(), 380, 360));
    }
}
