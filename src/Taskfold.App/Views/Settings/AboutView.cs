using System;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Taskfold.App.Views.Settings;

/// <summary>Help ▸ About Taskfold.</summary>
public sealed class AboutView : UserControl
{
    public const string HelpUrl = "https://github.com/dbakp/TasskFold-MacOS";
    public const string ReleasesUrl = "https://github.com/dbakp/TasskFold-MacOS/releases/latest";

    public static string Version
    {
        get
        {
            var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.1.0";
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
    }

    public AboutView(Action? close = null)
    {
        Control? mark = null;
        try { mark = new Image { Source = new Bitmap(AssetLoader.Open(new Uri("avares://Taskfold/Assets/Icon/taskfold-256.png"))), Width = 72, Height = 72, HorizontalAlignment = HorizontalAlignment.Center }; }
        catch { /* no icon in this build */ }
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(32, 28, 32, 24), HorizontalAlignment = HorizontalAlignment.Center };
        if (mark is not null) stack.Children.Add(mark);
        var name = Ui.Text("Taskfold", "displayTitle"); name.HorizontalAlignment = HorizontalAlignment.Center; name.Margin = new Thickness(0, 6, 0, 0);
        var tag = Ui.Text("A little clarity for your day.", "secondary"); tag.HorizontalAlignment = HorizontalAlignment.Center;
        var version = Ui.Text($"Version {Version} · Windows", "meta secondary"); version.HorizontalAlignment = HorizontalAlignment.Center;
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0),
            Children = { Ui.Action("Taskfold Help", () => Open(HelpUrl), "link"), Ui.Action("Release notes", () => Open(ReleasesUrl), "link"), Ui.Action("Privacy", () => { close?.Invoke(); SettingsWindow.Open(SettingsTab.Privacy); }, "link") } };
        var rights = Ui.Text("Your tasks stay on this PC unless you sign in to sync. Taskfold shares its account and data with the Mac and iPhone apps.", "note"); rights.TextAlignment = Avalonia.Media.TextAlignment.Center; rights.Margin = new Thickness(0, 14, 0, 0); rights.MaxWidth = 300;
        stack.Children.Add(name); stack.Children.Add(tag); stack.Children.Add(version); stack.Children.Add(links); stack.Children.Add(rights);
        Content = stack;
    }

    static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* no browser */ }
    }
}
