using System;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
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

        var status = enabled ? "Reminders appear as Windows notifications while Taskfold is running. Keep it in the tray to be reminded when the window is closed."
            : "Reminders are off. Tasks keep their reminder times, but nothing is shown.";
        var master = Ui.Card(
            Ui.Row("Task reminders", status, Ui.Switch(enabled, v => settings.Set(AppSettings.RemindersEnabled, v))));
        var page = new System.Collections.Generic.List<Control?> { master };

        if (!open) { page.Add(Ui.Note("Open a workspace to change reminder preferences.")); return Ui.Page(page.ToArray()); }

        var row = ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId);
        var document = row?.Obj("settings");
        var snooze = ReminderSnooze.Minutes(document) ?? 60;
        var automatic = ReminderAutomatic.Minutes(document) ?? 0;
        var editable = document is null || ReminderSnooze.Version(document) == 1;

        page.Add(Ui.Heading("Automatic reminders"));
        page.Add(Ui.Card(
            Ui.Row("When a task gets a time", "Taskfold adds this reminder for you. Reminders you set on a task are never changed.",
                Ui.Combo(ReminderAutomatic.Presets.Select(m => (ReminderAutomatic.Label(m), m.ToString(CultureInfo.InvariantCulture))), automatic.ToString(CultureInfo.InvariantCulture), v =>
                {
                    var previous = ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId);
                    _ = TaskActions.Current.SendAsync([MutationCapture.ReminderAutomatic(host.UserId, int.Parse(v, CultureInfo.InvariantCulture), previous)]);
                }, 190, editable))));
        page.Add(Ui.Heading("Snooze"));
        var presets = ReminderSnooze.Presets.Contains(snooze) ? ReminderSnooze.Presets : ReminderSnooze.Presets.Append(snooze).OrderBy(m => m).ToArray();
        page.Add(Ui.Card(
            Ui.Row("Snooze for", "How long “Remind me later” waits.",
                Ui.Combo(presets.Select(m => (ReminderSnooze.Label(m), m.ToString(CultureInfo.InvariantCulture))), snooze.ToString(CultureInfo.InvariantCulture), v =>
                {
                    var previous = ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId);
                    _ = TaskActions.Current.SendAsync([MutationCapture.ReminderSnooze(host.UserId, int.Parse(v, CultureInfo.InvariantCulture), previous)]);
                }, 140, editable))));
        page.Add(Ui.Note(host.Mode == AccountMode.Local ? "Saved in this local workspace." : "Saved to your account and synced across devices."));
        page.Add(Ui.Heading("Place reminders"));
        page.Add(Ui.Card(Ui.Body(Ui.Text("Places live on your iPhone. Type “at Home” in Quick Add; your iPhone reminds you at its place with that name.", "note"))));
        return Ui.Page(page.ToArray());
    }
}
