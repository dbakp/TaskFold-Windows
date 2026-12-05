using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings ▸ Privacy: every statement comes from <see cref="PrivacyFacts"/>.</summary>
public static class PrivacyPane
{
    public static Control Build(System.Action<SettingsTab> goTo)
    {
        var host = AppHost.Current;
        var page = new List<Control?> { Ui.Text(PrivacyFacts.Intro) };
        foreach (var item in PrivacyFacts.Items)
        {
            var points = new StackPanel { Spacing = 4 };
            foreach (var point in item.Points)
            {
                var line = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                line.Children.Add(Ui.Text("•", "secondary"));
                var text = Ui.Text(point, "note"); text.Margin = new Thickness(8, 0, 0, 0); Grid.SetColumn(text, 1);
                line.Children.Add(text);
                points.Children.Add(line);
            }
            page.Add(Ui.Card(Ui.Body(new StackPanel
            {
                Spacing = 8,
                Children = { Ui.Text(item.Title, "sectionHeader"), Ui.Pill(PrivacyFacts.Label(item.Where)), Ui.Text(item.Summary), points },
            })));
        }
        page.Add(Ui.Heading("Your controls"));
        var signedIn = host.Mode != AccountMode.SignedOut;
        var rows = new List<Control?>();
        Control Control(PrivacyFacts.Control c) => Ui.Body(new StackPanel
        {
            Spacing = 2,
            Children = { Ui.Text(c.Title), Ui.Note(c.Detail), Ui.Action("Open Account", () => goTo(SettingsTab.Account), "link") },
        });
        if (signedIn) rows.Add(Control(PrivacyFacts.Controls[0]));
        if (host.Mode == AccountMode.Cloud) { rows.Add(Control(PrivacyFacts.Controls[1])); rows.Add(Control(PrivacyFacts.Controls[2])); }
        if (host.Mode != AccountMode.Cloud) rows.Add(Ui.Body(Ui.Text("You’re using Taskfold on this PC without a cloud account. Nothing syncs.", "note")));
        page.Add(Ui.Card(rows.ToArray()));
        page.Add(Ui.Text(PrivacyFacts.Footer, "meta secondary"));
        return Ui.Page(page.ToArray());
    }
}
