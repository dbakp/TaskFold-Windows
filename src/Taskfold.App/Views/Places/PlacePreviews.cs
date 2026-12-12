using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Models;
using Taskfold.App.Platform;
using Taskfold.App.Preview;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Places;

/// <summary>Fictional places and a task with place reminders, for previews and the self test.</summary>
public static class PlaceFixtures
{
    /// <summary>Saves two places in the host's settings and returns the book.</summary>
    public static PlaceBook Places(AppHost host)
    {
        var account = PlaceStore.Account(host);
        var book = PlaceStore.Load(host.Settings);
        book.Add(PrivatePlace.Make(account, "Home", 55.6761, 12.5683, 250)!);
        book.Add(PrivatePlace.Make(account, "Studio", 55.6867, 12.5701, 150)!);
        PlaceStore.Save(host.Settings, book);
        return book;
    }

    /// <summary>A task with a once reminder on arriving at Home, an every-visit reminder on leaving the studio, and a waiting "at Gym" request.</summary>
    public static string Task(AppHost host, PlaceBook book, string title = "Pick up the parcel")
    {
        var row = MutationCapture.NewTask(AppHost.LocalUserId, null, host.Today.AddDays(1));
        row["title"] = title; row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddDays(-1));
        var account = PlaceStore.Account(host);
        PlaceReminders.Apply(PlaceReminders.Make(book.Device, row, book.Match(account, "Home")!, PlaceTransition.Arrive, false)!, row, null);
        PlaceReminders.Apply(PlaceReminders.Make(book.Device, row, book.Match(account, "Studio")!, PlaceTransition.Leave, true)!, row, null);
        PlaceReminders.Apply(PlaceReminders.Request("the gym", PlaceTransition.Arrive, false)!, row, null);
        host.CommitAsync([new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row }]).GetAwaiter().GetResult();
        return row.Id();
    }

    static AppHost NewHost(string tag) => Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-places-" + tag + Environment.ProcessId));

    static Window Frame(Control content, double w, double h)
        => new() { Width = w, Height = h, Content = new Border { Background = K.Brush("Surface"), Child = content } };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("places-settings", () =>
        {
            var host = NewHost("s"); FeatureRegistry.Register();
            var book = Places(host); Task(host, book);
            return new Window { Width = 700, Height = 900, Content = new SettingsView(SettingsTab.Reminders) };
        });
        yield return ("place-editor", () =>
        {
            var host = NewHost("e"); FeatureRegistry.Register();
            var view = new PlaceEditorView(PrivatePlace.Make(PlaceStore.Account(host), "Studio", 55.6867, 12.5701, 150), _ => null, () => { });
            return Frame(view, 480, 760);
        });
        yield return ("place-reminder-sheet", () =>
        {
            var host = NewHost("r"); FeatureRegistry.Register();
            var book = Places(host);
            var task = host.Find("tasks", Task(host, book))!;
            var info = PlaceReminders.Parse(ReminderSpec.Rows(task)[2]);
            var sheet = new PlaceReminderSheet(host, task, null, _ => System.Threading.Tasks.Task.FromResult<string?>(null));
            sheet.Choose(book.Places[1].Id, PlaceTransition.Leave, true);
            return Frame(sheet, 480, 720);
        });
        yield return ("detail-place-reminders", () =>
        {
            var host = NewHost("d"); FeatureRegistry.Register();
            var book = Places(host);
            return DetailFixtures.Preview(Task(host, book), "reminders", false, 1100);
        });
    }
}
