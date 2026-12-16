using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Smart words (p1, tomorrow, #project, @label) are recognised in every place a title is typed, marked live, and applied on commit.</summary>
internal static class SmartWordsSelfTests
{
    public static void Run() => Group("smart words", Body);

    static QuickHighlight? HighlightOf(Visual root, TextBox box) => All<QuickHighlight>(root).FirstOrDefault(h => ReferenceEquals(Owner(h), box));
    static TextBox? Owner(QuickHighlight h) => (TextBox?)typeof(QuickHighlight).GetField("_box", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(h);

    static void Marks(Visual root, TextBox box, string where, string text = SmartWordsPreviews.Sample)
    {
        box.Text = text; Pump(6);
        var h = HighlightOf(root, box);
        Check(h is not null, where + ": the field marks smart words");
        h?.Recompute();
        var roles = h?.Spans.Select(s => s.Role).Distinct().ToList() ?? [];
        Check(roles.Contains("priority") && roles.Contains("date"), where + ": priority and date words are marked (" + string.Join(",", roles) + ")");
    }

    static void Body()
    {
        var host = Filled(h => Fixtures.AddPlanning(h));
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;

        // Quick add inline composer.
        ws.NewTask(); Pump(4);
        var capture = ws.FindControl<TextBox>("CaptureBox")!;
        Marks(window, capture, "composer");
        capture.Text = "";

        // Task editor title: marked while typing, applied on commit and stripped from the title.
        var row = ws.Model.Rows.OfType<Models.TaskLine>().First(r => r.Depth == 0);
        ws.OpenTask(row.Id, false); Pump(8);
        var view = ws.PopoverEditor!;
        Marks(window, view.TitleBox, "task title");
        view.Flush(); Pump(8);
        var saved = host.Find("tasks", row.Id)!;
        Check(saved.StrOr("title") == "Email Priya", "task title: words leave the title (" + saved.StrOr("title") + ")");
        Check(saved.Int("priority") == 1, "task title: p1 becomes priority 1");
        Check(saved.Str("due_date") == Wire.Day(host.Today.AddDays(1)), "task title: tomorrow becomes the date");
        Check(saved.Str("project_id") == host.Rows("projects").First(p => p.StrOr("name") == "Home").Id(), "task title: #Home becomes the project");
        Check(TagNames(host, saved).Contains("errand"), "task title: @errand becomes a label");

        // Escaped words stay in the title.
        view.TitleBox.Text = "Write \\p1 note"; view.Flush(); Pump(4);
        Check(host.Find("tasks", row.Id)!.Int("priority") == 1 && host.Find("tasks", row.Id)!.StrOr("title").Contains("p1"), "task title: an escaped word stays in the title");
        ws.ClosePopover(); Pump(4);

        // Data safety: words already in a stored title are never re-read, whatever the user does to the box.
        string Stored() => host.Find("tasks", row.Id)!.StrOr("title");
        void Reopen(string title, int priority, string? due, string? text = null)
        {
            ws.ClosePopover(); Pump(4);
            TaskActions.Current.PatchAsync(host.Find("tasks", row.Id)!, new JsonObject { ["title"] = title, ["priority"] = priority, ["due_date"] = due }, "Reset").GetAwaiter().GetResult(); Pump(4);
            ws.OpenTask(row.Id, false); Pump(8);
            view = ws.PopoverEditor!;
            if (text is not null) view.TitleBox.Text = text;
        }
        var friday = Wire.Day(host.Today.AddDays(10));
        Reopen("Prepare for Product Demo p1", 4, null, "Prepare for Product Demo p1 ");
        view.Flush(); Pump(6);
        Check(Stored() == "Prepare for Product Demo p1" && host.Find("tasks", row.Id)!.Int("priority") == 4, "untouched title: a typed and deleted space leaves the title and priority alone (" + Stored() + ")");
        Reopen("Review priority 2 items", 4, null, "Review priority 2 items");
        view.Flush(); Pump(6);
        Check(Stored() == "Review priority 2 items" && host.Find("tasks", row.Id)!.Int("priority") == 4, "untouched title: 'priority 2' in the title is not re-read");
        Reopen("Call mon tomorrow", 4, friday, "Call mom tomorrow");
        view.Flush(); Pump(6);
        Check(Stored() == "Call mom tomorrow" && host.Find("tasks", row.Id)!.Str("due_date") == friday, "typo fix next to 'tomorrow': title fixed, due date kept (" + Stored() + ", " + host.Find("tasks", row.Id)!.Str("due_date") + ")");
        Reopen("Call mom", 4, null, "Call mom p1");
        view.Flush(); Pump(6);
        Check(Stored() == "Call mom" && host.Find("tasks", row.Id)!.Int("priority") == 1, "a newly typed p1 still sets the priority and leaves the title");
        // The typing pause never saves a title that still holds smart words.
        Reopen("Call mom", 4, null, "Call mom p3");
        view.FlushPause(); Pump(6);
        Check(Stored() == "Call mom" && host.Find("tasks", row.Id)!.Int("priority") == 4, "typing pause: a half-parsed title is not saved");
        // A change that arrives while the box is open wins unless the user typed.
        Reopen("Call mom", 4, null);
        TaskActions.Current.PatchAsync(host.Find("tasks", row.Id)!, new JsonObject { ["title"] = "Changed elsewhere" }, "Sync").GetAwaiter().GetResult(); Pump(6);
        Check(view.TitleBox.Text == "Changed elsewhere", "a newer stored title replaces an untouched box (" + view.TitleBox.Text + ")");
        view.Flush(); Pump(4);
        Check(Stored() == "Changed elsewhere", "an untouched box never overwrites the newer title on save");
        view.TitleBox.Text = "Mine"; Pump(2);
        TaskActions.Current.PatchAsync(host.Find("tasks", row.Id)!, new JsonObject { ["title"] = "Other" }, "Sync").GetAwaiter().GetResult(); Pump(6);
        Check(view.TitleBox.Text == "Mine", "typed text wins over a newer stored title");
        view.Flush(); Pump(4);
        Check(Stored() == "Mine", "typed text is what gets saved");
        ws.ClosePopover(); Pump(4);

        // Subtask field: same grammar, but the subtask stays in its parent's project.
        var parent = host.Rows("tasks").First(t => t.Str("project_id") is { Length: > 0 } && t.Str("parent_id") is null or "");
        var sub = TaskActions.Current.AddAsync("Check footer p2 #Home", new JsonObject { ["parent_id"] = parent.Id(), ["project_id"] = parent.Str("project_id") }, QuickEntryTitle.DisabledForSubtask(false)).GetAwaiter().GetResult()!;
        Check(sub.Int("priority") == 2 && sub.StrOr("title").StartsWith("Check footer") , "subtask: p2 is read (" + sub.StrOr("title") + ")");
        Check(sub.Str("project_id") == parent.Str("project_id"), "subtask: stays in its parent's project");

        // Calendar day add and tray flyout fields.
        var day = new DayQuickAdd(host.Today, host.Today, "Add task", (_, _) => System.Threading.Tasks.Task.CompletedTask, () => { });
        var shown = Show(day, 400, 120);
        Marks(shown, day.Box, "calendar day add");
        Close(shown);

        var quick = new QuickAddWindow(); quick.Show(); Pump(4);
        Marks(quick, quick.FindControl<TextBox>("Box")!, "quick add window");
        Close(quick);
        Close(window);
    }

    static string[] TagNames(AppHost host, JsonObject task)
        => Row.ListOf(task["labels"]).Select(Row.TextOf).Select(v => host.Find("labels", v) is { } l ? l.StrOr("name") : v).ToArray();
}
