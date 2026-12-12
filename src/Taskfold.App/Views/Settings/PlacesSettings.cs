using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Places;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings ▸ Reminders ▸ Place reminders: the switch, the places saved on this device, and an honest note about how Windows checks them.</summary>
public static class PlacesSettings
{
    /// <summary>The controls to add to the Reminders page.</summary>
    public static IEnumerable<Control> Build(AppHost host, Action rebuild)
    {
        var settings = host.Settings;
        var enabled = settings.Bool(PlaceStore.EnabledKey, true);
        var book = PlaceStore.Load(settings);
        var account = PlaceStore.Account(host);
        var places = book.For(account);
        var usage = PlaceReminders.Usage(host.Rows("tasks").Where(t => !t.Bool("completed")));
        var status = AppLifecycle.Places?.Status ?? "";

        var rows = new List<Control?>
        {
            Ui.Row("Place reminders", enabled
                ? "Arrive or leave reminders for places you save here. Windows location is read about once a minute while a reminder is armed and Taskfold runs."
                : "Off. Place reminders stay on their tasks but nothing is checked or shown.",
                Ui.Switch(enabled, v => { settings.Set(PlaceStore.EnabledKey, v); rebuild(); }), icon: Symbol.Location),
        };
        foreach (var place in places)
        {
            var count = usage.GetValueOrDefault(place.Id);
            var note = place.RadiusM + " m radius" + (count == 0 ? "" : " \u00B7 used by " + count + (count == 1 ? " task" : " tasks"));
            rows.Add(Ui.LinkRow(place.Name, () => Edit(host, place, rebuild), note, Symbol.Edit));
        }
        if (places.Count == 0) rows.Add(Ui.Body(Ui.Note("No places yet. Add Home, Work or the gym, then add a place reminder to a task.")));
        rows.Add(Ui.LinkRow("Add place", () => Add(host, rebuild), icon: Symbol.Add, enabled: book.Places.Count < PlaceBook.Maximum));
        var note2 = Ui.Note((status.Length > 0 ? status + " " : "") + "Windows has no geofence for apps like this, so reminders are checked by reading your position now and then. They can\u2019t fire while Taskfold is closed, and a radius under a few hundred metres may be missed. Places stay on this device and are never synced.");
        return [Ui.Heading("Place reminders"), Ui.Card(rows.ToArray()), Pad(note2)];
    }

    static Control Pad(TextBlock note) { note.Margin = new Avalonia.Thickness(2, 0, 0, 0); return note; }

    static void Add(AppHost host, Action rebuild)
        => _ = PlaceEditorView.ShowAsync(null, fields =>
        {
            var place = PrivatePlace.Make(PlaceStore.Account(host), fields.Name, fields.Latitude, fields.Longitude, fields.Radius);
            if (place is null) return "These values can\u2019t be used for a place.";
            var book = PlaceStore.Load(host.Settings);
            if (book.Add(place) is { } refused) return refused;
            PlaceStore.Save(host.Settings, book);
            Avalonia.Threading.Dispatcher.UIThread.Post(rebuild);
            return null;
        });

    static void Edit(AppHost host, PrivatePlace place, Action rebuild)
        => _ = PlaceEditorView.ShowAsync(place, fields =>
        {
            var book = PlaceStore.Load(host.Settings);
            if (book.Find(place.Account, place.Id) is not { } current || current.Editing(fields.Name, fields.Latitude, fields.Longitude, fields.Radius) is not { } edited) return "This place can\u2019t be changed to these values.";
            if (book.Replace(edited) is { } refused) return refused;
            PlaceStore.Save(host.Settings, book);
            Avalonia.Threading.Dispatcher.UIThread.Post(rebuild);
            return null;
        }, () =>
        {
            var book = PlaceStore.Load(host.Settings);
            book.Remove(place.Account, place.Id);
            PlaceStore.Save(host.Settings, book);
            Avalonia.Threading.Dispatcher.UIThread.Post(rebuild);
        });
}
