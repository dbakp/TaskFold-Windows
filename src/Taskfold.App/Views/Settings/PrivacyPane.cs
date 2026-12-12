using System.Collections.Generic;
using Taskfold.App.Services;
using Avalonia.Controls;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings ▸ Privacy: every statement comes from <see cref="PrivacyFacts"/>; here each topic is one row with where its data lives.</summary>
public static class PrivacyPane
{
    static string Where(PrivacyFacts.Location l, bool cloud) => l switch
    {
        PrivacyFacts.Location.OnDevice => "On this PC",
        PrivacyFacts.Location.Syncs => cloud ? "Synced" : "Not syncing",
        PrivacyFacts.Location.OtherServices => "Other service",
        _ => "Not collected",
    };

    public static Control Build(System.Action<SettingsTab> goTo)
    {
        var host = AppHost.Current;
        var page = new List<Control?>();

        var topics = new List<Control?>();
        foreach (var item in PrivacyFacts.Items)
            {
                var value = Ui.Text(Where(item.Where, host.Mode == AccountMode.Cloud), null, wrap: false);
                value.FontWeight = Avalonia.Media.FontWeight.Medium; value.Res(Avalonia.Controls.TextBlock.ForegroundProperty, "TextPrimary");
                topics.Add(Ui.Row(item.Title, item.Summary, value));
            }
        topics.Add(Ui.Body(Ui.Note(PrivacyFacts.Intro)));
        page.Add(Ui.Card(topics.ToArray()));
        page.Add(Ui.Note(PrivacyFacts.Footer));

        page.Add(Ui.Heading("Your controls"));
        var rows = new List<Control?>();
        Control Link(PrivacyFacts.Control c, SettingsTab tab) => Ui.LinkRow(c.Title, () => goTo(tab), c.Detail);
        var signedIn = host.Mode != AccountMode.SignedOut;
        if (signedIn) rows.Add(Link(PrivacyFacts.Controls[0], SettingsTab.Data));
        if (host.Mode == AccountMode.Cloud) { rows.Add(Link(PrivacyFacts.Controls[1], SettingsTab.Account)); rows.Add(Link(PrivacyFacts.Controls[2], SettingsTab.Account)); }
        if (host.Mode != AccountMode.Cloud) rows.Add(Ui.Body(Ui.Note("You are using Taskfold on this PC without a cloud account. Nothing syncs.")));
        page.Add(Ui.Card(rows.ToArray()));
        return Ui.TitledPage("Privacy", page.ToArray());
    }
}
