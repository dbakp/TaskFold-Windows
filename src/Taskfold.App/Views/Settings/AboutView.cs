using System;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FluentIcons.Common;

namespace Taskfold.App.Views.Settings;

/// <summary>
/// Help ▸ About Taskfold, and the About page of Settings. Left-aligned like the rest of Settings: the app identity in a card,
/// then its links. As a dialog it carries its own margin; inside the page (<c>embedded</c>) the page supplies it.
/// </summary>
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

    public AboutView(Action? close = null, bool embedded = false)
    {
        var identity = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        try
        {
            var mark = new Image { Source = new Bitmap(AssetLoader.Open(new Uri("avares://Taskfold/Assets/Icon/taskfold-256.png"))), Width = 56, Height = 56, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
            identity.Children.Add(mark);
        }
        catch { /* no icon in this build */ }
        var name = new TextBlock { Text = "Taskfold", FontSize = 20, FontWeight = FontWeight.SemiBold }.Res(TextBlock.ForegroundProperty, "TextPrimary");
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { name, Ui.Note("A little clarity for your day."), Ui.Note($"Version {Version} for Windows") } };
        Grid.SetColumn(text, 1);
        identity.Children.Add(text);

        var links = new System.Collections.Generic.List<Control?>
        {
            Ui.LinkRow("Taskfold help", () => Open(HelpUrl), icon: Symbol.QuestionCircle),
            Ui.LinkRow("Release notes", () => Open(ReleasesUrl), icon: Symbol.DocumentText),
        };
        if (!embedded) links.Add(Ui.LinkRow("Privacy", () => { close?.Invoke(); SettingsWindow.Open(SettingsTab.Privacy); }, icon: Symbol.ShieldLock));

        var stack = new StackPanel { Spacing = 12, Margin = embedded ? new Thickness(0) : new Thickness(24) };
        stack.Children.Add(Ui.Card(Ui.Body(identity)));
        stack.Children.Add(Ui.Card(links.ToArray()));
        var rights = Ui.Note("Your tasks stay on this PC unless you sign in to sync. Taskfold shares its account and data with the Mac and iPhone apps.");
        rights.Margin = new Thickness(2, 0);
        stack.Children.Add(rights);
        Content = stack;
    }

    static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* no browser */ }
    }
}
