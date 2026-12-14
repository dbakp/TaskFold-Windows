using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Taskfold.App.Views.Palette;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Features;

/// <summary>Registers the AppChrome screens and commands with the shell: Settings, command bar, shortcuts, onboarding, data, about.</summary>
public static class AppChromeFeature
{
    public static void Register()
    {
        Shell.Add("app.palette", "Find commands…", "Edit", "Ctrl+K", () => PaletteWindow.Open(), separator: true);
        Shell.Add("app.search", "Search", "Edit", "Ctrl+F", () => { if (Shell.FocusSearch?.Invoke() != true) PaletteWindow.Open(); });
        Shell.Add("help.shortcuts", "Keyboard shortcuts", "Help", "Ctrl+OemQuestion", () => _ = Shell.ShowDialogAsync(new ShortcutsView(), "Keyboard shortcuts", 680, 760), separator: true);
        Shell.Add("help.help", "Taskfold help", "Help", "F1", () => AboutView.Open(AboutView.HelpUrl));
        Shell.Add("help.about", "About Taskfold", "Help", null, () => { var about = new AboutView(); _ = Dialogs.ShowAsync(Dialogs.Make("About Taskfold", about, 380)); });
        Taskfold.App.Views.Data.DataCommands.Register();
        Shell.Add("help.starter", "Show starter project", "Help", null, () => _ = Views.Onboarding.OnboardingController.SeedAsync(AppHost.Current), () => AppHost.Current.Mode != AccountMode.SignedOut, separator: true);
        Shell.SectionHeader = Views.Daily.ProjectWeekHeader.Compose(Views.Onboarding.StarterHeader.For);
        Views.Onboarding.OnboardingController.Attach();
        Shell.Add("app.settings", "Settings…", "File", "Ctrl+OemComma", () => SettingsWindow.Open(), separator: true);
    }

    /// <summary>The preview screens of this area (see <c>Preview/PreviewScreens.cs</c>).</summary>
    public static IEnumerable<(string Name, Func<Window> Make)> Previews() => ChromePreviews.All();
}
