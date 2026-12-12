using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings ▸ Reminders: the master switch, the automatic reminder and the snooze delay (the last two sync with the account).</summary>
public static class RemindersPane
{
    public static Control Build()
    {
        var host = AppHost.Current;
        var settings = host.Settings;
        var open = host.Mode != AccountMode.SignedOut;
        var enabled = settings.Bool(AppSettings.RemindersEnabled, true);

        var status = enabled ? "Shown as Windows notifications while Taskfold runs. Keep it in the tray to be reminded with the window closed."
            : "Off. Tasks keep their reminder times, but nothing is shown.";
        var page = new List<Control?>
        {
            Ui.Card(Ui.Row("Task reminders", status, Ui.Switch(enabled, v => settings.Set(AppSettings.RemindersEnabled, v)), icon: Symbol.Alert)),
        };

        if (!open)
        {
            { var hint = Ui.Note("Open a workspace to change reminder preferences."); hint.Margin = new Avalonia.Thickness(2, 0, 0, 0); page.Add(hint); }
            return Ui.TitledPage("Reminders", page.ToArray());
        }

        var row = ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId);
        var document = row?.Obj("settings");
        var snooze = ReminderSnooze.Minutes(document) ?? 60;
        var automatic = ReminderAutomatic.Minutes(document) ?? 0;
        var editable = document is null || ReminderSnooze.Version(document) == 1;
        var presets = ReminderSnooze.Presets.Contains(snooze) ? ReminderSnooze.Presets : ReminderSnooze.Presets.Append(snooze).OrderBy(m => m).ToArray();

        page.Add(Ui.Heading("Defaults"));
        page.Add(Ui.Card(
            Ui.Row("Automatic reminder", "Added when a task gets a time. Reminders you set yourself are never changed.",
                Ui.Combo(ReminderAutomatic.Presets.Select(m => (ReminderAutomatic.Label(m), m.ToString(CultureInfo.InvariantCulture))), automatic.ToString(CultureInfo.InvariantCulture), v =>
                {
                    var previous = ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId);
                    _ = TaskActions.Current.SendAsync([MutationCapture.ReminderAutomatic(host.UserId, int.Parse(v, CultureInfo.InvariantCulture), previous)]);
                }, 190, editable)),
            Ui.Row("Snooze for", "How long “Remind me later” waits.",
                Ui.Combo(presets.Select(m => (ReminderSnooze.Label(m), m.ToString(CultureInfo.InvariantCulture))), snooze.ToString(CultureInfo.InvariantCulture), v =>
                {
                    var previous = ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId);
                    _ = TaskActions.Current.SendAsync([MutationCapture.ReminderSnooze(host.UserId, int.Parse(v, CultureInfo.InvariantCulture), previous)]);
                }, 140, editable)),
            Ui.Body(Ui.Note(host.Mode == AccountMode.Local ? "Saved in this local workspace." : "Saved to your account and synced across devices."))));

        var places = Ui.Note("Place reminders live on your iPhone. Type “at Home” in Quick Add to be reminded there.");
        places.Margin = new Avalonia.Thickness(2, 0, 0, 0);
        page.Add(places);
        return Ui.TitledPage("Reminders", page.ToArray());
    }
}
