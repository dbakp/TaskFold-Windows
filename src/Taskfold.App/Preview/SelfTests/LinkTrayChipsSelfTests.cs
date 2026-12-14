using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>"Copy link" and opening a task link, the tray flyout's row menu (right-click and the hover "..."), and the #project chip of the composers.</summary>
internal static class LinkTrayChipsSelfTests
{
    public static void Run()
    {
        Group("links copy and open", Links);
        Group("tray row menu", Tray);
        Group("composer project chip", ProjectChip);
    }

    static MenuItem? Item(ContextMenu menu, string header) => menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Header as string == header);

    static void Links()
    {
        var host = Filled();
        var window = Main(host, "today");
        var task = host.Rows("tasks").First(t => !t.Bool("completed"));
        var toasts = new System.Collections.Generic.List<string>();
        var oldToast = Shell.Toast; Shell.Toast = toasts.Add;
        try
        {
            var menu = TaskMenu.Build(host, [task], task, window, new TaskMenuOptions());
            var copy = Item(menu, "Copy link");
            Check(copy is not null, "the task menu has Copy link");
            copy?.Command?.Execute(null);
            Check(Until(() => toasts.Contains("Link copied")), "it toasts Link copied (" + string.Join("|", toasts) + ")");
            var text = window.Clipboard is { } cb ? Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(cb).GetAwaiter().GetResult() : null;
            var expected = TaskfoldLink.ForTask(task.Id(), host.UserId);
            Check(text == expected && expected.StartsWith("taskfold://task/", StringComparison.Ordinal) && expected.Contains("?account="), "the clipboard holds the Mac's link format (" + text + ")");

            // Opening it: the registered scheme hands the URL to the app as an argument.
            string? opened = null; var oldOpen = Shell.OpenTask; Shell.OpenTask = id => opened = id;
            try
            {
                var action = LaunchRouter.Plan([expected]).Actions.Single();
                Check(AppLifecycle.OpenLinkedTask(host, action.Value!, action.Account) == TaskLinkOutcome.Open && opened == task.Id(), "opening the copied link opens that task");
                opened = null; toasts.Clear();
                var other = LaunchRouter.Plan([TaskfoldLink.ForTask(task.Id(), "someone-else")]).Actions.Single();
                Check(AppLifecycle.OpenLinkedTask(host, other.Value!, other.Account) == TaskLinkOutcome.OtherAccount && opened is null && toasts.Count == 1, "a link made under another account opens nothing and says so");
                toasts.Clear();
                var gone = LaunchRouter.Plan([TaskfoldLink.ForTask("no-such-task", host.UserId)]).Actions.Single();
                Check(AppLifecycle.OpenLinkedTask(host, gone.Value!, gone.Account) == TaskLinkOutcome.Missing && opened is null && toasts.Count == 1, "a link to a missing task says so");
            }
            finally { Shell.OpenTask = oldOpen; }
        }
        finally { Shell.Toast = oldToast; }
        Close(window);
    }

    static void Tray()
    {
        var host = Filled();
        var flyout = TrayFlyout.ForPreview();
        flyout.Show(); Pump(8);
        var list = flyout.FindControl<ItemsControl>("List")!;
        Check(list.ItemCount >= 2, "the tray lists today's tasks (" + list.ItemCount + ")");
        if (list.ItemCount < 2) { flyout.Close(); return; }
        var first = (Control)list.ContainerFromIndex(0)!; var second = (Control)list.ContainerFromIndex(1)!;
        Border Actions(Control row) => All<Border>(row).First(b => b.Classes.Contains("rowActions"));

        // Hover shows the "..." of the row under the pointer only.
        Check(Actions(first).Opacity == 0 && Actions(second).Opacity == 0, "the row buttons are hidden at rest");
        var at = first.TranslatePoint(new Point(120, first.Bounds.Height / 2), flyout)!.Value;
        flyout.MouseMove(at); Pump(4);
        Check(Actions(first).Opacity == 1 && Actions(second).Opacity == 0, "hovering a row shows its ... button (" + Actions(first).Opacity + "/" + Actions(second).Opacity + ")");

        // Right-click opens the shared task menu.
        flyout.MouseDown(at, MouseButton.Right, RawInputModifiers.RightMouseButton); flyout.MouseUp(at, MouseButton.Right, RawInputModifiers.None); Pump(4);
        var menu = flyout.OpenMenu;
        Check(menu is not null, "right-clicking a tray row opens the task menu");
        var headers = menu?.Items.OfType<MenuItem>().Select(m => m.Header as string).ToList() ?? [];
        Check(headers.Contains("Open") && headers.Contains("Complete") && headers.Contains("Copy link") && headers.Contains("Delete"), "with the same items as the main window (" + string.Join(",", headers) + ")");
        menu?.Close(); Pump(4);
        Check(flyout.OpenMenu is null && flyout.IsVisible, "closing the menu leaves the flyout open");

        // The "..." button opens it too.
        var more = All<Button>(second).First(b => b.Classes.Contains("rowAction"));
        Click(more);
        Check(flyout.OpenMenu is not null, "the ... button opens the same menu");
        flyout.OpenMenu?.Close(); Pump(4);
        flyout.Close(); Pump();
    }

    static void ProjectChip()
    {
        var host = Filled(Fixtures.AddPlanning);
        QuickAddWindow.Open(); Pump(6);
        var window = QuickAddWindow.Current!;
        var box = window.FindControl<TextBox>("Box")!;
        var chips = window.Composer;
        Type(box, "Plan launch #Home");
        var chip = chips.Chips.FirstOrDefault(c => c.Kind == "project");
        Check(chip is { IsSet: true, Text: "Home" }, "a typed #project is a chip (" + string.Join(",", chips.Chips.Select(c => c.Kind)) + ")");
        var body = All<Button>(window).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "chip-project");
        Check(body is not null, "the project chip is a button");
        if (body is not null) { Click(body); Check(chips.IsPicking, "clicking it opens the project picker"); }
        Press(window, Key.Escape); Pump(4);

        // Picking another project replaces the typed one, which stays as text.
        var work = host.Rows("projects").First(p => p.StrOr("name") != "Home" && !p.Bool("is_archived"));
        chips.State.Set(new JsonObject { ["project_id"] = work.Id(), ["section_id"] = null });
        Check(chips.Chips.Single(c => c.Kind == "project").Text == work.StrOr("name") && chips.Entry!.Title.Contains("#Home"), "a picked project shows on the chip and the typed words stay as text");
        chips.State.Clear(["project_id", "section_id"]); Pump(2);

        var x = All<Button>(window).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "decline-project");
        Check(x is not null, "the project chip has an x");
        if (x is not null) Click(x);
        Check(chips.Entry!.Title.Contains("#Home") && !chips.Chips.Any(c => c.Kind == "project"), "declining it keeps #Home literal in the title");
        Close(window);
    }
}
