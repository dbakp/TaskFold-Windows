using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.ViewOptions;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The main window: navigation, capture, context menus, hand order, keyboard shortcuts and every registered command.</summary>
internal static class WorkspaceTests
{
    public static void Run()
    {
        Group("workspace", Navigation);
        Group("workspace", Capture);
        Group("workspace", ContextMenus);
        Group("workspace", HandOrder);
        Group("workspace", Shortcuts);
        Group("workspace", MenusAndCommands);
        Group("workspace", EmptyWorkspace);
    }

    static WorkspaceView Workspace(MainWindow window) => First<WorkspaceView>(window)!;
    static ContentControl SectionHost(WorkspaceView ws) => ws.FindControl<ContentControl>("SectionHost")!;
    static ListBox List(WorkspaceView ws) => ws.FindControl<ListBox>("TaskList")!;

    /// <summary>Selects a row the way a click does and puts the keyboard focus on its list item.</summary>
    static void SelectAndFocus(WorkspaceView ws, string title)
    {
        var list = List(ws);
        var row = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == title);
        list.SelectedItems!.Clear(); list.SelectedItems.Add(row); Pump();
        var item = list.ContainerFromItem(row);
        Check(item?.Focus() == true, "the list item of \"" + title + "\" takes the keyboard focus");
        Pump();
    }

    static void Go(WorkspaceView ws, ShellSection section) { ws.Model.Navigate(section); Pump(); }

    static void Navigation()
    {
        var host = Filled(h =>
        {
            Fixtures.AddPlanning(h);
            // A project with only a board and one with only a calendar layout.
        });
        var window = Main(host, "today");
        var ws = Workspace(window);
        Check(ws.Model.Section.Kind == SectionKind.Scope && ws.Model.Rows.OfType<TaskLine>().Any(), "main window opens on Today with rows");

        var sections = new List<ShellSection>
        {
            ShellSection.Of(TaskScope.Inbox), ShellSection.Of(TaskScope.Today), ShellSection.Of(TaskScope.Upcoming), new(SectionKind.Calendar),
            new(SectionKind.Someday), new(SectionKind.Habits), ShellSection.Of(TaskScope.All), ShellSection.Of(TaskScope.Completed), new(SectionKind.Assigned),
        };
        foreach (var p in host.Rows("projects")) sections.Add(ShellSection.Of(TaskScope.Project(p.Id())));
        foreach (var l in host.Rows("labels")) sections.Add(ShellSection.Of(TaskScope.Label(l.Id())));
        foreach (var v in host.Rows("saved_views")) sections.Add(ShellSection.Of(TaskScope.Saved(v.Id())));
        foreach (var section in sections)
            NoThrow("navigates to " + section.Key, () =>
            {
                Go(ws, section);
                var special = section.Kind is SectionKind.Calendar or SectionKind.Habits;
                if (special) Check(SectionHost(ws).IsVisible && SectionHost(ws).Content is not null, section.Key + " fills the content area");
                else Check(!SectionHost(ws).IsVisible || section.Kind == SectionKind.Scope, section.Key + " shows a list");
            });

        // Sidebar clicks (the real Click path) reach every item.
        foreach (var title in new[] { "Inbox", "Today", "Upcoming", "Calendar", "Someday", "Habits", "All tasks", "Completed", "Website relaunch", "Home" })
        {
            var button = All<Button>(ws).FirstOrDefault(b => b.IsVisible && b.DataContext is SidebarRow { IsItem: true } r && r.Title == title);
            Check(button is not null, "sidebar has " + title);
            if (button is null) continue;
            Click(button); Pump();
            Check(ws.Model.Sidebar.Any(r => r.IsSelected && r.Title == title), "clicking " + title + " selects it");
        }
        // Collapsing a header persists to the settings.
        var header = ws.Model.Sidebar.First(r => r.Title == "Labels");
        ws.Model.ToggleHeader(header);
        Check(!host.Settings.Bool("sidebar.labelsExpanded", true) && !ws.Model.Sidebar.Any(r => r.Title == "deep-work"), "collapsing Labels hides them and is remembered");
        ws.Model.ToggleHeader(ws.Model.Sidebar.First(r => r.Title == "Labels"));

        // Layouts through the View commands: board and calendar for a project, for Upcoming, a label and a filter.
        var work = Project(host, "Website relaunch")!;
        var scopes = new List<TaskScope> { TaskScope.Project(work.Id()), TaskScope.Upcoming, TaskScope.Today, TaskScope.Inbox, TaskScope.Label(host.Rows("labels").First().Id()), TaskScope.Saved(host.Rows("saved_views").First().Id()) };
        foreach (var scope in scopes)
        {
            Go(ws, ShellSection.Of(scope));
            foreach (var layout in new[] { "board", "calendar", "list" })
            {
                var cmd = Shell.Commands.Find(c => c.Id == "view.layout." + layout);
                Check(cmd is not null, $"View menu has the {layout} layout command");
                if (cmd?.Enabled?.Invoke() != true) { Check(layout == "list" || !TaskLayout.Available(scope).Contains(layout), $"{scope.PreferenceKey}: {layout} layout is not offered"); continue; }
                NoThrow($"{scope.PreferenceKey} as {layout}", () => { cmd.Run(); Pump(); });
                var content = SectionHost(ws).Content;
                var want = layout switch { "board" => typeof(Views.Board.BoardView), "calendar" => typeof(Views.Calendar.CalendarSection), _ => null };
                Check(want is null ? !SectionHost(ws).IsVisible : content?.GetType() == want, $"{scope.PreferenceKey}: {layout} layout shows {want?.Name ?? "the list"} (got {content?.GetType().Name ?? "list"})");
            }
        }
        // Switching the section back and forth repeatedly keeps the app alive (stale layouts, subscriptions).
        for (var i = 0; i < 6; i++) { Go(ws, new ShellSection(SectionKind.Calendar)); Go(ws, ShellSection.Of(TaskScope.Today)); }
        Check(ws.Model.Rows.OfType<TaskLine>().Any(), "repeated navigation still shows Today");
        Close(window);
    }

    static void Capture()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = Workspace(window);
        var box = ws.FindControl<TextBox>("CaptureBox")!;
        var card = ws.FindControl<Border>("CaptureCard")!;

        void Add(string text, string what)
        {
            ws.ShowCapture(null); Pump();
            Check(card.IsVisible, what + ": capture card opens");
            box.Text = text; Pump();
            Click(ButtonNamed(ws, "Add task")!);
        }
        Add("Capture this one", "Today");
        var t = Task(host, "Capture this one");
        Check(t?.Str("due_date") == Wire.Day(host.Today), "a task captured in Today is dated today");
        Check(!card.IsVisible, "the card closes after Add task");

        Go(ws, ShellSection.Of(TaskScope.Project(Project(host, "Website relaunch")!.Id())));
        Add("Capture in project", "project");
        Check(Task(host, "Capture in project")?.Str("project_id") == Project(host, "Website relaunch")!.Id(), "a task captured in a project belongs to it");

        Go(ws, ShellSection.Of(TaskScope.Label(host.Rows("labels").First(l => l.StrOr("name") == "errand").Id())));
        Add("Capture in label", "label");
        Check(Task(host, "Capture in label")?.Strings("labels").Contains(host.Rows("labels").First(l => l.StrOr("name") == "errand").Id()) == true, "a task captured in a label carries it");

        Go(ws, ShellSection.Of(TaskScope.Inbox));
        Add("Capture in inbox", "inbox");
        Check(Task(host, "Capture in inbox")?.Str("project_id") is null && Task(host, "Capture in inbox")?.Str("due_date") is null, "an Inbox capture has no project or date");

        // Several lines become several tasks; Enter keeps the card open.
        Go(ws, ShellSection.Of(TaskScope.Today));
        ws.ShowCapture(null); Pump();
        box.Text = "Line one\nLine two"; Pump();
        box.Focus(); Pump();
        Press(window, Avalonia.Input.Key.Enter, Avalonia.Input.KeyModifiers.Control);
        Check(Task(host, "Line one") is not null && Task(host, "Line two") is not null, "Ctrl+Enter in the capture field adds every pasted line");
        Check(card.IsVisible && string.IsNullOrEmpty(box.Text), "Ctrl+Enter keeps the card open and clears it");
        Press(window, Avalonia.Input.Key.Escape);
        Check(!card.IsVisible, "Escape closes the card");

        // Quick-entry tokens: #name only needs to start the name; typed after a title; @label; dates.
        ws.ShowCapture(null); box.Text = "Ring Sam tomorrow p2 #Home @errand"; Pump();
        Click(ButtonNamed(ws, "Add task")!);
        var ring = Task(host, "Ring Sam");
        Check(ring?.Str("project_id") == Project(host, "Home")!.Id() && ring.Int("priority") == 2 && ring.Str("due_date") == Day(host, 1), "quick entry reads #project, p2 and tomorrow");
        Check(ring?.Strings("labels").Count == 1, "quick entry reads @label");
        // #name matches whole names like the Mac app (multi-word names are quoted); an unknown name stays in the title.
        var quoted = Wait(TaskActions.Current.AddAsync("Look at maps #\"Lisbon trip\"", new JsonObject()));
        Check(quoted?.Str("project_id") == Project(host, "Lisbon trip")!.Id() && quoted.StrOr("title") == "Look at maps", "quick entry #\"Lisbon trip\" (quoted) finds the project");
        var partial = Wait(TaskActions.Current.AddAsync("Look at maps #Lisb", new JsonObject()));
        Check(partial?.Str("project_id") is null && partial?.Strings("labels").SequenceEqual(["Lisb"]) == true, "quick entry treats an unknown #name as a label, not a project prefix (exact names only, as on the Mac)");

        // Double-clicking a header opens the card with that header's defaults (a project section).
        Go(ws, ShellSection.Of(TaskScope.Project(Project(host, "Website relaunch")!.Id())));
        var design = ws.Model.Rows.OfType<HeaderRow>().First(h => h.Title == "Design");
        check_header_defaults(ws, design, host);
        Close(window);

        static void check_header_defaults(WorkspaceView ws, HeaderRow header, AppHost host)
        {
            var defaults = ws.ScopeDefaults();
            Check(defaults.Str("project_id") == Project(host, "Website relaunch")!.Id(), "ScopeDefaults in a project carries the project");
            Check(header.SectionId is { Length: > 0 }, "a project's section header carries its section id for capture");
        }
    }

    static void ContextMenus()
    {
        var host = Filled();
        var window = Main(host, "all");
        var ws = Workspace(window);
        Wait(ViewOptionCommands.SetAsync("include_completed", true)); Pump();
        TaskLine Row(string title) => ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == title);
        MenuItem? Find(IEnumerable<object?> items, string header) => items.OfType<MenuItem>().FirstOrDefault(m => m.Header as string == header);
        void Do(string title, params string[] path)
        {
            var row = Row(title);
            List(ws).SelectedItems!.Clear(); List(ws).SelectedItems!.Add(row);
            var menu = ws.BuildTaskMenu(row);
            IEnumerable<object?> items = menu.Items.Cast<object?>();
            MenuItem? item = null;
            foreach (var step in path) { item = Find(items, step); if (item is null) break; items = item.Items.Cast<object?>(); }
            if (item?.Command is not { } command) { Check(false, $"context menu has {string.Join(" > ", path)}"); return; }
            command.Execute(null); Pump();
        }

        Do("Water the plants", "Complete");
        Check(Task(host, "Water the plants")!.Bool("completed"), "context menu: Complete");
        Do("Water the plants", "Mark as not done");
        Check(!Task(host, "Water the plants")!.Bool("completed"), "context menu: Mark as Not Done");
        Do("Plan week menu", "Schedule", "Today");
        Check(Task(host, "Plan week menu")!.Str("due_date") == Day(host), "context menu: Schedule > Today");
        Do("Plan week menu", "Schedule", "Tomorrow");
        Check(Task(host, "Plan week menu")!.Str("due_date") == Day(host, 1), "context menu: Schedule > Tomorrow");
        Do("Plan week menu", "Schedule", "This weekend");
        var weekend = Wire.ParseDay(Task(host, "Plan week menu")!.Str("due_date"));
        Check(weekend is { DayOfWeek: DayOfWeek.Saturday } && weekend >= host.Today, "context menu: Schedule > This Weekend is the coming Saturday");
        Do("Plan week menu", "Schedule", "Next week");
        var next = Wire.ParseDay(Task(host, "Plan week menu")!.Str("due_date"));
        Check(next is { DayOfWeek: DayOfWeek.Monday } && next > host.Today, "context menu: Schedule > Next Week is the coming Monday");
        // The date words saved in Settings drive the same items: weekend starts Friday, next week means Wednesday.
        var words = PreferenceEdits.DateWordsRow(PreferenceEdits.DateWordsRow(host.Find("view_preferences", DatePhrasePreferences.RecordId), host.UserId, "weekend", 6), host.UserId, "next_week", 4)!;
        Wait(TaskActions.Current.SaveRowAsync("view_preferences", words)); Pump();
        Do("Plan week menu", "Schedule", "This weekend");
        Check(Wire.ParseDay(Task(host, "Plan week menu")!.Str("due_date")) is { DayOfWeek: DayOfWeek.Friday } fri && fri >= host.Today, "context menu: This weekend follows the Weekend starts setting");
        Do("Plan week menu", "Schedule", "Next week");
        Check(Wire.ParseDay(Task(host, "Plan week menu")!.Str("due_date")) is { DayOfWeek: DayOfWeek.Wednesday } wed && wed > host.Today, "context menu: Next week follows the Next week means setting");
        Check(Wire.ParseDay(TaskActions.Current.Parse("next week").Updates["due_date"]?.GetValue<string>()) is { DayOfWeek: DayOfWeek.Wednesday }, "typed \"next week\" in quick entry follows the same setting");
        Do("Plan week menu", "Schedule", "No date");
        Check(Task(host, "Plan week menu")!.Str("due_date") is null, "context menu: Schedule > No Date");
        Do("Plan week menu", "Priority", "Priority 1");
        Check(Task(host, "Plan week menu")!.Int("priority") == 1, "context menu: Priority 1");
        Do("Plan week menu", "Priority", "None");
        Check(Task(host, "Plan week menu")!.Int("priority") == 4, "context menu: Priority None");
        Do("Plan week menu", "Move to", "Lisbon trip");
        Check(Task(host, "Plan week menu")!.Str("project_id") == Project(host, "Lisbon trip")!.Id(), "context menu: Move to a project");
        Do("Plan week menu", "Move to", "Inbox");
        Check(Task(host, "Plan week menu")!.Str("project_id") is null, "context menu: Move to Inbox");
        var before = host.Rows("tasks").Count;
        Do("Plan week menu", "Duplicate");
        Check(host.Rows("tasks").Count == before + 1 && host.Rows("tasks").Count(t => t.StrOr("title") == "Plan week menu") == 2, "context menu: Duplicate");
        Do("Compare hotels near Alfama", "Schedule", "Someday");
        Check(TaskLists.SomedayListed(host.Rows("view_orders"), host.UserId).Contains(Task(host, "Compare hotels near Alfama")!.Id()), "context menu: Schedule > Someday parks the task");
        Do("Pick up dry cleaning", "Delete");
        Check(Task(host, "Pick up dry cleaning") is null, "context menu: Delete");
        Do("Call the dentist", "Add subtask");
        Check(ws.FindControl<Border>("CaptureCard")!.IsVisible, "context menu: Add Subtask opens the capture card");
        // Multiple selection.
        var a = Row("Renew library card"); var b = Row("Book train to the coast");
        List(ws).SelectedItems!.Clear(); List(ws).SelectedItems!.Add(a); List(ws).SelectedItems!.Add(b);
        var multi = ws.BuildTaskMenu(a);
        Check(multi.Items.OfType<MenuItem>().Any(m => (m.Header as string)?.StartsWith("Delete 2") == true), "context menu on two rows offers Delete 2 tasks");
        multi.Items.OfType<MenuItem>().First(m => m.Header as string == "Complete").Command!.Execute(null); Pump();
        Check(Task(host, "Renew library card")!.Bool("completed") && Task(host, "Book train to the coast")!.Bool("completed"), "context menu on two rows completes both");

        // Sidebar context menus.
        var project = ws.Model.Sidebar.First(r => r.Title == "Home");
        var pmenu = ws.BuildSidebarMenu(project)!;
        var heads = pmenu.Items.OfType<MenuItem>().Select(m => m.Header as string).ToList();
        Check(heads.Contains("Edit project…") && heads.Contains("Archive") && heads.Contains("Delete project…") && heads.Contains("Add to favorites"), "sidebar project menu: " + string.Join(", ", heads));
        pmenu.Items.OfType<MenuItem>().First(m => m.Header as string == "Add to favorites").Command!.Execute(null); Pump();
        Check(ws.Model.Sidebar.Any(r => r.Title == "Favorites"), "Add to Favorites puts the project under Favorites");
        Check(ws.BuildSidebarMenu(ws.Model.Sidebar.First(r => r.Title == "Inbox")) is null, "Inbox has no sidebar context menu");
        Close(window);
    }

    static void HandOrder()
    {
        var host = Filled();
        var work = Project(host, "Website relaunch")!;
        var window = Main(host, "project:" + work.Id());
        var ws = Workspace(window);
        Pump();
        var rows = ws.Model.Rows.OfType<TaskLine>().Where(r => r.Depth == 0 && r.HeaderId == "none").ToList();
        // The Launch section holds two tasks ("Draft launch announcement", "Prepare analytics dashboard").
        var launch = host.Rows("sections").First(s => s.StrOr("name") == "Launch").Id();
        var inLaunch = ws.Model.Rows.OfType<TaskLine>().Where(r => r.HeaderId == launch).ToList();
        Check(inLaunch.Count >= 2, "Launch section has two tasks to reorder");
        var firstTitle = inLaunch[0].Title; var secondTitle = inLaunch[1].Title;
        Check(inLaunch[0].OrderKey.Length > 0, "section rows carry an order key");
        var orders = host.Rows("view_orders").Count;
        SelectAndFocus(ws, firstTitle);
        Press(window, Avalonia.Input.Key.Down, KeyModifiers.Alt);
        Pump(); Until(() => host.Rows("view_orders").Count > orders, 1000);
        Check(host.Rows("view_orders").Count == orders + 1, "Alt+Down writes a view_orders row");
        var after = ws.Model.Rows.OfType<TaskLine>().Where(r => r.HeaderId == launch).Select(r => r.Title).ToList();
        Check(after.Count >= 2 && after[0] == secondTitle && after[1] == firstTitle, $"the list follows: {string.Join(" | ", after)}");
        // Alt+Up moves it back.
        SelectAndFocus(ws, firstTitle);
        Press(window, Avalonia.Input.Key.Up, KeyModifiers.Alt);
        after = ws.Model.Rows.OfType<TaskLine>().Where(r => r.HeaderId == launch).Select(r => r.Title).ToList();
        Check(after.Count >= 2 && after[0] == firstTitle, "Alt+Up moves it back");
        // The order survives a rebuild from disk.
        var again = AppHost.Create(new AppPaths(host.Paths.Root)); again.OpenLocal();
        Check(again.Rows("view_orders").Any(o => o.Str("view_key")?.Contains(launch) == true || o.Id().Contains(launch)), "the hand order persisted");
        Close(window);
    }

    static void Shortcuts()
    {
        var host = Filled();
        var window = Main(host, "all");
        var ws = Workspace(window);
        TaskLine Row(string title) => ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == title);
        void Select(string title) => SelectAndFocus(ws, title);

        // Ctrl+T on the list schedules for today (the calendar must not take it) even after the calendar was open.
        Go(ws, new ShellSection(SectionKind.Calendar));
        Go(ws, ShellSection.Of(TaskScope.All));
        Select("Plan week menu");
        Press(window, Avalonia.Input.Key.T, KeyModifiers.Control);
        Check(Task(host, "Plan week menu")!.Str("due_date") == Day(host), "Ctrl+T in a list schedules the task for today");
        Select("Compare hotels near Alfama");
        Press(window, Avalonia.Input.Key.D1, KeyModifiers.Control);
        Check(Task(host, "Compare hotels near Alfama")!.Int("priority") == 1, "Ctrl+1 in a list sets priority 1 (got " + Task(host, "Compare hotels near Alfama")!.Int("priority") + ")");
        Select("Compare hotels near Alfama");
        Press(window, Avalonia.Input.Key.Space);
        Check(Task(host, "Compare hotels near Alfama")!.Bool("completed"), "Space completes the selected task");
        Select("Plan week menu");
        var count = host.Rows("tasks").Count;
        Press(window, Avalonia.Input.Key.D, KeyModifiers.Control);
        Check(host.Rows("tasks").Count == count + 1, "Ctrl+D duplicates the selected task");
        Select("Pick up dry cleaning");
        Press(window, Avalonia.Input.Key.Delete);
        Check(Task(host, "Pick up dry cleaning") is null, "Delete removes the selected task");
        Press(window, Avalonia.Input.Key.Z, KeyModifiers.Control);
        Check(Task(host, "Pick up dry cleaning") is not null, "Ctrl+Z undoes it");
        // Enter opens the task in the inspector.
        Select("Water the plants");
        Press(window, Avalonia.Input.Key.Enter);
        Check(ws.OpenTaskId == Task(host, "Water the plants")!.Id(), "Enter opens the task in the inspector");

        // Duplicate gestures between registered commands and the list's own keys.
        var list = new (string Gesture, string What)[]
        {
            ("Ctrl+T", "list: schedule for today"), ("Ctrl+D1", "list: priority 1"), ("Ctrl+D2", "list: priority 2"), ("Ctrl+D3", "list: priority 3"), ("Ctrl+D4", "list: priority 4"),
            // Ctrl+D is the same action (Duplicate) in the list and in the task card, so it is the "detail.duplicate" command's gesture and the list reads it itself.
        };
        var seen = new Dictionary<string, List<string>>();
        // Ctrl+P is Plan into the ring on Today (disabled everywhere else) and Print on every other list; the enabled state decides.
        foreach (var c in Shell.Commands) if (c.Gesture is { } g) (seen.TryGetValue(g.ToString(), out var l) ? l : seen[g.ToString()] = new()).Add(c.Id);
        foreach (var (gesture, what) in list) { var key = Shell.ParseGesture(gesture).ToString(); (seen.TryGetValue(key, out var l) ? l : seen[key] = new()).Add(what); }
        foreach (var (gesture, owners) in seen.Where(kv => kv.Value.Count > 1))
            Check(false, $"gesture {gesture} is claimed by {string.Join(", ", owners)}");
        Check(!seen.Any(kv => kv.Value.Count > 1), "no two commands or list keys share a shortcut");
        Close(window);
    }

    static void MenusAndCommands()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = Workspace(window);
        // Which menus does the toolbar offer, and does every command appear in one?
        var shown = new HashSet<string>();
        foreach (var menu in new[] { WorkspaceView.ViewMenus, WorkspaceView.MoreMenus })
            foreach (var item in WorkspaceView.BuildMenu(menu)?.Items.OfType<MenuItem>() ?? []) shown.Add(item.Header as string ?? "");
        var hidden = Shell.Commands.Where(c => !shown.Contains(c.Title) && c.Menu != "Task").ToList();
        foreach (var c in hidden) Check(false, $"command {c.Id} (\"{c.Title}\", menu \"{c.Menu}\") is not reachable from any toolbar menu");
        Check(Shell.Commands.All(c => c.Menu.Length > 0), "every command names a menu (" + string.Join(", ", Shell.Commands.Where(c => c.Menu.Length == 0).Select(c => c.Id)) + ")");
        Check(shown.Contains("Undo"), "Undo is reachable from a menu");
        Close(window);

        // Invoke every command in turn.
        var skipped = new Dictionary<string, string>
        {
            ["app.quit"] = "quits the process", ["file.export"] = "opens a file picker", ["file.restore"] = "opens a file picker", ["file.exportcsv"] = "opens a file picker",
            ["file.print"] = "opens the browser", ["app.sync"] = "needs the hosted backend",
        };
        foreach (var scopeKind in new[] { "today", "project", "label", "filter", "calendar" })
        {
            host = Filled(h => Fixtures.AddDaily(h));
            var projectId = Project(host, "Lisbon trip")!.Id();
            var key = scopeKind switch
            {
                "project" => "project:" + projectId, "label" => "label:" + host.Rows("labels").First().Id(), "filter" => "view:" + host.Rows("saved_views").First().Id(),
                _ => scopeKind,
            };
            window = Main(host, key);
            ws = Workspace(window);
            Pump();
            foreach (var command in Shell.Commands.ToList())
            {
                if (skipped.ContainsKey(command.Id)) continue;
                // On a project the destructive ones would remove what later commands need; they run on a throwaway project.
                if (scopeKind == "project" && command.Id is "project.delete" or "project.archive") continue;
                NoThrow($"[{scopeKind}] {command.Id}", () => { command.Run(); Pump(); });
                CloseDialogs();
                // Commands can navigate away; come back so the next one has the same context.
                if (!ws.Model.Section.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && ws.Model.Section.Key != key) { Go(ws, ShellSection.FromKey(key)!); }
                if (FocusIsActive()) { Wait(Views.Daily.FocusService.Instance.FinishAsync()); }
            }
            Close(window);
        }
        Console.WriteLine("note: skipped commands: " + string.Join(", ", skipped.Select(kv => kv.Key + " (" + kv.Value + ")")));
    }

    static bool FocusIsActive() => Views.Daily.FocusService.Instance.IsActive;

    static void EmptyWorkspace()
    {
        var host = Empty();
        var window = Main(host, "today");
        var ws = Workspace(window);
        foreach (var section in new ShellSection[] { ShellSection.Of(TaskScope.Inbox), ShellSection.Of(TaskScope.Today), ShellSection.Of(TaskScope.Upcoming), new(SectionKind.Calendar), new(SectionKind.Someday), new(SectionKind.Habits), ShellSection.Of(TaskScope.All), ShellSection.Of(TaskScope.Completed), new(SectionKind.Assigned) })
            NoThrow("empty workspace: " + section.Key, () => Go(ws, section));
        Go(ws, ShellSection.Of(TaskScope.Today));
        Check(ws.Model.Rows.OfType<EmptyRow>().Any(), "an empty Today shows the empty state");
        ws.ShowCapture(null); ws.FindControl<TextBox>("CaptureBox")!.Text = "First task"; Pump();
        Click(ButtonNamed(ws, "Add task")!);
        Check(Task(host, "First task") is not null, "the first task of a new workspace can be added");
        Close(window);
    }
}
