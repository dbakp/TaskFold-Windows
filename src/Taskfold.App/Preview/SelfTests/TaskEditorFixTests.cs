using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The task editor: clock and duration wording, attachments that open and can be removed, comments that can be edited and deleted.</summary>
internal static class TaskEditorFixTests
{
    public static void Run() => Group("editorfix", Editor);

    static Button? Tagged(Control root, string tag) => First<Button>(root, b => b.Tag as string == tag);

    static void Editor()
    {
        // Wording.
        Check(K.Minutes(90) == "1h 30m" && K.Minutes(45) == "45m" && K.Minutes(120) == "2h", "an estimate reads 1h 30m, 45m, 2h");
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("da-DK");
            var at = new DateTimeOffset(2026, 12, 12, 14, 30, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 12)));
            var stamp = K.Stamp(at);
            Check(stamp.EndsWith("14.30") || stamp.EndsWith("14:30"), "a comment time follows a 24-hour culture: " + stamp);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Check(K.Stamp(at).EndsWith("2:30 PM") || K.Stamp(at).EndsWith("2:30 pm"), "and a 12-hour one: " + K.Stamp(at));
        }
        finally { CultureInfo.CurrentCulture = old; }

        var host = Filled(Fixtures.AddPlanning);
        var id = DetailFixtures.RichTask(host);
        var window = DetailFixtures.Preview(id, null, true, 1900);
        window.Show(); Pump(8);
        try
        {
            Check(All<TextBlock>(window).Any(t => t.Text == "Priority 2"), "the priority row says Priority 2");
            Check(All<TextBlock>(window).Any(t => t.Text == "1h 30m"), "the estimate row says 1h 30m");

            // Attachments: a file with a path opens through the system; one that is not on this device says so.
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-selftest-brief.txt");
            System.IO.File.WriteAllText(path, "brief");
            var task = host.Find("tasks", id)!;
            var list = new JsonArray(new JsonObject { ["id"] = Rec.NewId(), ["name"] = "brief.txt", ["size"] = 5, ["type"] = "text/plain", ["path"] = path },
                new JsonObject { ["id"] = Rec.NewId(), ["name"] = "gone.pdf", ["size"] = 9, ["type"] = "application/pdf" });
            Wait(TaskActions.Current.PatchAsync(task, new JsonObject { ["attachments"] = list })); Pump(8);
            Check(Until(() => All<Button>(window).Count(b => b.Tag as string == "attachmentOpen") == 2), "each attachment is a button that opens it");
            Taskfold.App.Platform.ExternalOpen.Requests.Clear();
            Tagged(window, "attachmentOpen")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
            Check(Taskfold.App.Platform.ExternalOpen.Requests.Contains(path), "clicking an attachment opens its file");
            Check(All<Border>(window).Count(b => b.Tag as string == "attachmentRow" && b.ContextMenu is { ItemCount: 2 }) == 2, "each row has a right-click menu with Open and Remove");
            Tagged(window, "attachmentRemove")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump(8);
            Check(Until(() => host.Find("tasks", id)!["attachments"]!.AsArray().Count == 1), "Remove takes the attachment off the task");
            Shell.Run("edit.undo"); Pump(8);
            Check(Until(() => host.Find("tasks", id)!["attachments"]!.AsArray().Count == 2), "and Undo puts it back");
            try { System.IO.File.Delete(path); } catch (Exception) { }

            // Comments: the menu button, edit in place, delete.
            var more = All<Button>(window).Where(b => b.Tag as string == "commentMore").ToList();
            Check(more.Count >= 1 && more.All(b => b.IsTabStop && b.Focusable), "every comment has a Tab-reachable actions button");
            var row = All<Border>(window).First(b => b.Tag as string == "commentRow" && b.ContextMenu is { } m && m.Items.OfType<MenuItem>().Any(i => (string?)i.Header == "Edit"));
            ((MenuItem)row.ContextMenu!.Items.OfType<MenuItem>().First(i => (string?)i.Header == "Edit")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(8);
            var edit = First<TextBox>(window, b => b.Tag as string == "commentEdit");
            Check(edit is not null, "Edit opens the comment in an inline box");
            edit!.Text = "I will start with the redirects and the cache purge.";
            edit.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape }); Pump(6);
            Check(First<TextBox>(window, b => b.Tag as string == "commentEdit") is null && !host.Find("tasks", id)!["comments"]!.ToJsonString().Contains("cache purge"), "Esc cancels without saving");
            row = All<Border>(window).First(b => b.Tag as string == "commentRow" && b.ContextMenu is { } m2 && m2.Items.OfType<MenuItem>().Any(i => (string?)i.Header == "Edit"));
            ((MenuItem)row.ContextMenu!.Items.OfType<MenuItem>().First(i => (string?)i.Header == "Edit")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(8);
            edit = First<TextBox>(window, b => b.Tag as string == "commentEdit")!;
            edit.Text = "I will start with the redirects and the cache purge.";
            edit.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter }); Pump(8);
            Check(Until(() => host.Find("tasks", id)!["comments"]!.ToJsonString().Contains("cache purge") && host.Find("tasks", id)!["comments"]!.ToJsonString().Contains("editedAt")), "Enter saves the edit and marks it edited");
            var others = All<Border>(window).Where(b => b.Tag as string == "commentRow").ToList();
            var maria = others.First(b => b.ContextMenu is { } m3 && !m3.Items.OfType<MenuItem>().Any(i => (string?)i.Header == "Edit"));
            Check(maria is not null, "someone else's comment offers Delete only");
            var count = host.Find("tasks", id)!["comments"]!.AsArray().Count;
            ((MenuItem)maria.ContextMenu!.Items.OfType<MenuItem>().First(i => (string?)i.Header == "Delete")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(8);
            Check(Until(() => host.Find("tasks", id)!["comments"]!.AsArray().Count == count - 1), "Delete removes the comment");
        }
        finally { Close(window); }
    }
}
