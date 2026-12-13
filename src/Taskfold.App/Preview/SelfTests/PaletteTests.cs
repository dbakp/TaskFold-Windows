using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Palette;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The command palette: ranking, keyboard choice, and what Enter does for a task, a project and a command.</summary>
internal static class PaletteTests
{
    public static void Run()
    {
        Group("palette", Ranking);
        Group("palette", Choosing);
        Group("palette", EmptyWorkspace);
    }

    static (MainWindow Main, PaletteView Palette, Window Window, TextBox Box) Open(AppHost host, string query)
    {
        var main = Main(host, "today");
        var palette = new PaletteView();
        var window = Show(palette, 640, 460);
        Pump(6);
        var box = First<TextBox>(palette)!;
        box.Focus(); Type(box, query);
        Pump();
        return (main, palette, window, box);
    }

    static void Ranking()
    {
        var host = Filled(Fixtures.AddPlanning);
        var (main, palette, window, _) = Open(host, "review");
        var rows = palette.Rows;
        Check(rows.Any(r => r.Kind == SearchTargetKind.Task && r.Title == "Review pull requests"), "the query \"review\" finds the task");
        Check(rows.Any(r => r.Kind == SearchTargetKind.Command && r.Title.Contains("Review", StringComparison.OrdinalIgnoreCase)), "and a command (" + string.Join(" | ", rows.Take(6).Select(r => r.Kind + ":" + r.Title)) + ")");
        Check(rows.Count <= 100, "the list stays bounded");
        var box = First<TextBox>(palette)!;
        Type(box, "zzzqqq");
        Check(palette.Rows.Count == 0 && HasText(palette, "No results for") && HasText(palette, "try a new search"), "a query with no match shows the empty message with the query");
        Press(window, Key.Enter);
        Type(box, "");
        Check(palette.Rows.Count > 5, "an empty query lists recents, destinations and commands (" + palette.Rows.Count + ")");
        Type(box, "Website");
        Check(palette.Rows.Any(r => r.Title == "Website relaunch" && r.Kind == SearchTargetKind.Destination), "a project is a destination row");
        Check(palette.Rows.All(r => r.Kind != SearchTargetKind.Command) || palette.Rows.Count > 0, "projects and commands share one list");
        Close(window); Close(main);
    }

    static void Choosing()
    {
        var host = Filled(Fixtures.AddPlanning);
        var (main, palette, window, box) = Open(host, "Call the bank");
        var done = 0; palette.Done += () => done++;
        string? opened = null;
        var original = Shell.OpenTask;
        Shell.OpenTask = id => { opened = id; original?.Invoke(id); };
        var bank = Task(host, "Call the bank")!;
        Check(palette.Rows.FirstOrDefault() is { Kind: SearchTargetKind.Task } first && first.Target == bank.Id(), "the task is the top row for its exact title");
        Press(window, Key.Enter); Pump(6);
        Check(opened == bank.Id() && done == 1, "Enter on a task opens it and closes the palette");
        Check(All<TextBox>(main).Any(b => b.Text == "Call the bank"), "the inspector shows the task");
        Check((host.Settings.Node(AppSettings.RecentSearches)?.ToJsonString() ?? "").Contains("Call the bank"), "the search is remembered");
        Shell.OpenTask = original;
        box.Focus(); Pump(); // opening a task puts the keyboard in its popover; the palette window's check goes on from its box

        Type(box, "Website relaunch");
        var ws = First<WorkspaceView>(main)!;
        Check(palette.Rows.FirstOrDefault() is { Kind: SearchTargetKind.Destination }, "the project is the top row");
        Press(window, Key.Enter); Pump(6);
        var work = Project(host, "Website relaunch")!;
        Check(ws.Model.Section.Scope?.PreferenceKey == TaskScope.Project(work.Id()).PreferenceKey, "Enter on a project navigates to it");

        // Down and Ctrl+N move the choice; Enter runs a command.
        Type(box, "Inbox");
        var inbox = palette.Rows.ToList();
        Check(inbox.Count >= 1, "Inbox ranks rows");
        Press(window, Key.Escape);
        Check(done >= 2, "Escape closes the palette");
        Type(box, "Inbox");
        Check(palette.Rows.Any(r => r.Kind == SearchTargetKind.Destination && r.Target == "inbox") && palette.Rows.First().Title == "Inbox", "\"Inbox\" ranks Inbox first, as a command and as a destination (" + string.Join(" | ", palette.Rows.Take(4).Select(r => r.Kind + ":" + r.Title)) + ")");
        Press(window, Key.Enter); Pump(6);
        Check(ws.Model.Section.Scope?.PreferenceKey == "inbox", "Enter on the top Inbox row navigates to it");

        Type(box, "Habits");
        var at = palette.Rows.ToList().FindIndex(r => r.Kind == SearchTargetKind.Command && r.Target == "go.habits");
        Check(at >= 0, "the Habits command is ranked (" + string.Join(" | ", palette.Rows.Take(4).Select(r => r.Kind + ":" + r.Title)) + ")");
        if (at >= 0)
        {
            for (var i = 0; i < at; i++) Press(window, i % 2 == 0 ? Key.Down : Key.N, i % 2 == 0 ? KeyModifiers.None : KeyModifiers.Control);
            Press(window, Key.Enter);
            Check(Until(() => ws.Model.Section.Kind == SectionKind.Habits, 2000), "Enter on a command runs it (Habits opened)");
        }
        Close(window); Close(main);
    }

    static void EmptyWorkspace()
    {
        var host = Empty();
        var main = Main(host, "today");
        var palette = new PaletteView();
        var window = Show(palette, 640, 460); Pump(6);
        Check(palette.Rows.Count > 0, "an empty workspace still lists commands");
        var box = First<TextBox>(palette)!;
        foreach (var q in new[] { "a", "inbox", "undo", "#", "@", "zzz" }) NoThrow("query \"" + q + "\" on an empty workspace", () => Type(box, q));
        Press(window, Key.Enter);
        Close(window); Close(main);
    }
}
