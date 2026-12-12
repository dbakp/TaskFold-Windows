using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Places;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Places and place reminders: the editor, the reminder sheet, the Settings list, and the monitor with a fixed location source (no real location is read).</summary>
internal static class PlaceTests
{
    public static void Run() { Group("places", Editor); Group("places", Sheet); Group("places", Settings); Group("places", Monitor); }

    sealed class Spy : INotifier
    {
        public readonly List<ToastRequest> Shown = [];
        public event Action<NotificationAction>? Activated { add { } remove { } }
        public void Show(ToastRequest request) => Shown.Add(request);
        public void Schedule(ToastRequest request, DateTimeOffset at) { }
        public void Cancel(string tag) { }
        public void CancelTask(string taskId) { }
        public void CancelAll() { }
    }

    static void Editor()
    {
        var host = Filled();
        var source = new FixedLocationSource { Fix = new PlaceFix(55.6761, 12.5683, 40) };
        LocationSources.Current = source;
        PlaceFields? saved = null;
        var view = new PlaceEditorView(null, f => { saved = f; return null; });
        var window = Show(view, 480, 760);

        view.Fill("Gym", "95", "12", "250");
        Check(!view.Save() && view.CurrentMessage is { } m && m.Contains("Latitude"), "a latitude out of range is explained and not saved");
        view.Fill("", "55", "12", "250");
        Check(!view.Save() && view.CurrentMessage!.Contains("name"), "an empty name is explained");
        view.Fill("Gym", "55", "12", "50");
        Check(!view.Save() && view.CurrentMessage!.Contains("Radius"), "a radius under 100 m is explained");

        _ = view.UseCurrentAsync();
        Check(Until(() => view.Coordinates.Latitude == "55.6761"), "Use current location fills the coordinates from the location source");
        Check(view.Coordinates.Longitude == "12.5683", "both coordinates are filled");

        source.Access = LocationAccess.Denied;
        view.Fill("Gym", "", "", "250");
        _ = view.UseCurrentAsync();
        Check(Until(() => view.CurrentMessage?.Contains("location is off") == true), "a denied location says where to turn it on");
        Check(view.Coordinates.Latitude == "", "and fills nothing");

        source.Access = LocationAccess.Allowed;
        view.Fill("Gym", "55.6761", "12.5683", "250 m");
        Check(view.Save() && saved is { Name: "Gym", Radius: 250 }, "valid values are handed to the save callback");
        Close(window);
        LocationSources.Current = new NoLocationSource();
    }

    static void Sheet()
    {
        var host = Filled();
        var book = Views.Places.PlaceFixtures.Places(host);
        var taskId = Views.Places.PlaceFixtures.Task(host, book);
        var task = host.Find("tasks", taskId)!;
        JsonObject? row = null;
        var sheet = new PlaceReminderSheet(host, task, null, r => { row = r; return System.Threading.Tasks.Task.FromResult<string?>(null); });
        var window = Show(sheet, 480, 720);
        Check(sheet.ChosenPlaceId == book.Places[0].Id, "a new place reminder starts on the first saved place");
        sheet.Choose(book.Places[1].Id, PlaceTransition.Arrive, true);
        _ = sheet.DoneAsync();
        Check(Until(() => row is not null), "Done builds the row");
        var info = PlaceReminders.Parse(row)!;
        Check(info.PlaceId == book.Places[1].Id && info.Repeats && info.Transition == PlaceTransition.Arrive && info.Device == book.Device, "the row carries the place, the choices and this device");
        Check(info.PlaceRevision == book.Places[1].Revision, "and the place's boundary revision");
        Close(window);

        var none = Filled();
        var empty = new PlaceReminderSheet(none, none.Rows("tasks").First(), null, _ => System.Threading.Tasks.Task.FromResult<string?>(null));
        var w2 = Show(empty, 480, 720);
        _ = empty.DoneAsync();
        Check(Until(() => empty.CurrentMessage is not null), "without a place the sheet asks for one");
        Close(w2);
    }

    static void Settings()
    {
        var host = Filled();
        var book = Views.Places.PlaceFixtures.Places(host);
        Views.Places.PlaceFixtures.Task(host, book);
        var view = new SettingsView(SettingsTab.Reminders);
        var window = Show(view, 700, 900);
        Pump(4);
        var texts = view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
        Check(texts.Contains("Home") && texts.Contains("Studio"), "Settings lists the saved places");
        Check(texts.Any(t => t.Contains("250 m radius") && t.Contains("used by 1 task")), "each place says how many tasks use it");
        var toggle = view.GetVisualDescendants().OfType<Grid>().Where(g => g.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Place reminders") && g.GetVisualDescendants().OfType<ToggleSwitch>().Any())
            .OrderBy(g => g.GetVisualDescendants().Count()).Select(g => g.GetVisualDescendants().OfType<ToggleSwitch>().First()).First();
        toggle.IsChecked = false; Pump();
        Check(!host.Settings.Bool(PlaceStore.EnabledKey, true), "the switch is stored on this device");
        Close(window);
    }

    static void Monitor()
    {
        var host = Filled();
        var book = Views.Places.PlaceFixtures.Places(host);
        var spy = new Spy(); var source = new FixedLocationSource();
        var monitor = new PlaceMonitor(host, spy, () => source);

        // Nothing armed: the position is not read at all.
        _ = monitor.PollAsync();
        Check(Until(() => monitor.Status.Contains("No place reminders")) && source.Reads == 0, "with nothing armed, no position is read");

        var taskId = Views.Places.PlaceFixtures.Task(host, book);
        Check(monitor.Armed().Count == 2, "two reminders of the task are armed here (the waiting request is not)");
        var home = book.Places[0];
        source.Fix = new PlaceFix(home.Latitude + 0.02, home.Longitude, 30); // about 2 km away
        _ = monitor.PollAsync();
        Check(Until(() => source.Reads == 1 && monitor.Status.StartsWith("Position checked")), "an armed reminder reads the position");
        Check(spy.Shown.Count == 0, "the first reading only sets the starting state");
        source.Fix = new PlaceFix(home.Latitude, home.Longitude, 30);
        _ = monitor.PollAsync();
        Check(Until(() => spy.Shown.Count == 1), "arriving at Home shows a toast");
        Check(spy.Shown[0].Title == "Pick up the parcel" && spy.Shown[0].Body == "Arrived at Home" && spy.Shown[0].TaskId == taskId, "with the task and the place name");
        _ = monitor.PollAsync();
        _ = monitor.PollAsync();
        Pump(2);
        Check(spy.Shown.Count == 1, "staying there does not repeat it");
        Check(PlaceStore.LoadFired(host.Settings).Count == 1, "the once reminder is remembered as fired");

        source.Access = LocationAccess.Denied;
        _ = monitor.PollAsync();
        Check(Until(() => monitor.Status.Contains("location is off")), "a denied location is reported");
        host.Settings.Set(PlaceStore.EnabledKey, false);
        var reads = source.Reads;
        _ = monitor.PollAsync();
        Check(Until(() => monitor.Status.Contains("off")) && source.Reads == reads, "switched off, nothing is read");

        // A waiting request becomes a reminder once its place is saved here.
        host.Settings.Set(PlaceStore.EnabledKey, true);
        var gym = PrivatePlace.Make(PlaceStore.Account(host), "Gym", 55.7, 12.6, 200)!;
        var b2 = PlaceStore.Load(host.Settings); b2.Add(gym); PlaceStore.Save(host.Settings, b2);
        monitor.Resolve();
        Check(Until(() => monitor.Armed().Count == 3), "saving the place turns the waiting request into an armed reminder");
        monitor.Dispose();
    }
}
