using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>Invented tasks for the detail previews (kept out of Fixtures.cs so other areas do not collide with it).</summary>
public static class DetailFixtures
{
    static string Add(AppHost host, string table, JsonObject row)
    {
        row["id"] ??= Rec.NewId();
        row["user_id"] = AppHost.LocalUserId;
        host.CommitAsync([new Mutation { Table = table, RecordId = row.Id(), Method = Mutation.Post, Fields = row }]).GetAwaiter().GetResult();
        return row.Id();
    }

    static JsonObject Task(AppHost host, string title, string? project = null, int offset = 0, bool noDate = false)
    {
        var row = MutationCapture.NewTask(AppHost.LocalUserId, project, noDate ? null : host.Today.AddDays(offset));
        row["title"] = title;
        row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddDays(-3));
        return row;
    }

    static string Project(AppHost host, string name) => host.Rows("projects").First(p => p.StrOr("name") == name).Id();
    static string Section(AppHost host, string name) => host.Rows("sections").First(p => p.StrOr("name") == name).Id();
    static string Label(AppHost host, string name) => host.Rows("labels").First(p => p.StrOr("name") == name).Id();

    /// <summary>A subtask with most fields set: parent, project, section, labels, reminders, blocker, notes with a link, spent time.</summary>
    public static string RichTask(AppHost host)
    {
        var work = Project(host, "Website relaunch");
        var parent = Add(host, "tasks", Task(host, "Relaunch the website", work, 7));
        var blocker = host.Rows("tasks").First(t => t.StrOr("title") == "Send revised quote to the printer").Id();

        var row = Task(host, "Prepare the launch checklist", work, 1);
        row["parent_id"] = parent; row["child_order"] = 1;
        row["description"] = "Cover DNS, redirects and the cache purge.\nBrief: https://example.com/launch-brief\nAsk Maria to double-check the analytics tags.";
        row["priority"] = 2; row["due_time"] = "14:30"; row["duration_minutes"] = 90;
        row["section_id"] = Section(host, "Launch");
        row["deadline_date"] = Wire.Day(host.Today.AddDays(6));
        row["labels"] = new JsonArray(Label(host, "deep-work"), Label(host, "errand"));
        row["waiting_on"] = "Legal sign-off";
        row["attachments"] = new JsonArray(new JsonObject { ["id"] = Rec.NewId(), ["name"] = "launch-brief.pdf", ["size"] = 482133, ["type"] = "application/pdf" });
        row["comments"] = new JsonArray(
            new JsonObject { ["id"] = Rec.NewId(), ["text"] = "Printer confirmed the stock, so we can go ahead.", ["createdAt"] = Wire.Instant(DateTimeOffset.UtcNow.AddHours(-30)), ["authorName"] = "Maria" },
            new JsonObject { ["id"] = Rec.NewId(), ["text"] = "I will start with the redirects.", ["createdAt"] = Wire.Instant(DateTimeOffset.UtcNow.AddHours(-3)), ["authorName"] = "You" });
        var specs = new JsonArray();
        var task = row;
        ReminderSpec.Append(ReminderSpec.Relative(-30), task);
        ReminderSpec.Append(ReminderSpec.Absolute(DateTimeOffset.Now.AddDays(1).AddHours(2), null, host.ZoneId), task);
        var id = Add(host, "tasks", row);

        foreach (var (title, done) in new[] { ("Confirm DNS records", true), ("List the old URLs to redirect", false), ("Schedule the cache purge", false) })
        {
            var child = Task(host, title, work, 1);
            child["parent_id"] = id; child["completed"] = done; child["child_order"] = host.Rows("tasks").Count;
            if (done) child["completed_at"] = Wire.Instant(DateTimeOffset.UtcNow);
            Add(host, "tasks", child);
        }
        host.CommitAsync([TaskDependencies.Add(id, blocker, AppHost.LocalUserId, DateTimeOffset.UtcNow)]).GetAwaiter().GetResult();
        Add(host, "view_orders", new JsonObject { ["id"] = ActualTime.Key(id), ["ids"] = new JsonArray(new ActualEntry(Rec.NewId(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 4980).Encoded) });
        return id;
    }

    /// <summary>A weekly task repeating on Monday and Friday with an end date.</summary>
    public static string RecurringTask(AppHost host)
    {
        var row = Task(host, "Weekly review", Project(host, "Home"), 0);
        row["due_time"] = "17:00"; row["priority"] = 3;
        row["is_recurring"] = true;
        row["recurrence_pattern"] = new JsonObject { ["type"] = "weekly", ["interval"] = 1, ["daysOfWeek"] = new JsonArray(1, 5), ["endDate"] = Wire.Day(host.Today.AddDays(120)) };
        row["description"] = "Clear the inbox, plan next week, check what slipped.";
        ReminderSpec.SetPlanned(true, row);
        return Add(host, "tasks", row);
    }

    /// <summary>A preview screen: a fixture workspace and the editor for a rich (or recurring) task, optionally with one editor open.</summary>
    public static Func<Window> Screen(bool recurring, string? open, double height, bool comments = false) => () =>
    {
        var host = Taskfold.App.Preview.Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
        FeatureRegistry.Register();
        return Preview(recurring ? RecurringTask(host) : RichTask(host), open, comments, height);
    };

    /// <summary>
    /// Drives the editor against the fixture workspace and throws when it misbehaves: typed text is saved, a remote change
    /// does not overwrite the field being typed in, other edits show up, subtasks and completion work.
    /// </summary>
    public static Func<Window> SelfTest() => () =>
    {
        var host = Taskfold.App.Preview.Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
        FeatureRegistry.Register();
        var id = RichTask(host);
        var window = Preview(id, null, false, 1500);
        window.Show();
        var view = (TaskDetailView)((Border)window.Content!).Child!;
        void Pump() { for (var i = 0; i < 4; i++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
        void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException("detail self-test failed: " + what); Console.WriteLine("ok: " + what); }
        JsonObject Live() => host.Find("tasks", id)!;
        Pump();
        Check(view.TitleBox.Text == "Prepare the launch checklist", "title is shown");

        view.TitleBox.Text = "Prepare the launch checklist now"; view.Flush(); Pump();
        Check(Live().StrOr("title") == "Prepare the launch checklist now", "typed title is saved");

        view.NotesBox.Text = "New notes"; view.Flush(); Pump();
        Check(Live().StrOr("description") == "New notes", "typed notes are saved");

        view.TitleBox.Focus(); Pump();
        view.TitleBox.Text = "Typing in progress";
        TaskActions.Current.PatchAsync(Live(), new JsonObject { ["priority"] = 1 }).GetAwaiter().GetResult(); Pump();
        Check(view.TitleBox.Text == "Typing in progress", "a data change does not overwrite the title being typed");
        Check(Live().Int("priority") == 1, "priority change saved");
        view.Flush(); Pump();
        Check(Live().StrOr("title") == "Typing in progress", "pending title flushed");

        TaskActions.Current.ScheduleAsync([Live()], host.Today.AddDays(3)).GetAwaiter().GetResult(); Pump();
        Check(Live().StrOr("due_date") == Wire.Day(host.Today.AddDays(3)), "date change saved");

        var kids = new TaskTree(host.Rows("tasks")).Children(id).Count;
        TaskActions.Current.AddAsync("Write the press note", new JsonObject { ["parent_id"] = id, ["project_id"] = Live().StrOr("project_id") }).GetAwaiter().GetResult(); Pump();
        Check(new TaskTree(host.Rows("tasks")).Children(id).Count == kids + 1, "subtask added under the task");

        view.Complete(); Pump();
        Check(Live().Bool("completed"), "Ctrl+Enter completes the task");
        view.Complete(); Pump();
        Check(!Live().Bool("completed"), "completing again reopens it");

        view.OpenEditor("repeat"); Pump();
        var fields = RecurrenceEditor.Enable(Live(), host.Today);
        TaskActions.Current.PatchAsync(Live(), fields).GetAwaiter().GetResult(); Pump();
        Check(Live().Bool("is_recurring") && Recurrence.Valid(Recurrence.Effective(Live())), "repeat saved with a valid rule");
        window.Close();
        return Preview(id, null, false, 1500);
    };

    /// <summary>A narrow window like the inspector column, tall enough to show the whole editor.</summary>
    public static Window Preview(string id, string? open = null, bool comments = false, double height = 1900)
    {
        var view = new TaskDetailView(id, comments);
        if (open is not null) view.OpenEditor(open);
        // The pickers open to the right of their row (as they do beside the popover card), so a screen with one open leaves room for it.
        var card = new Border { Background = K.Brush("Surface"), Child = view, Width = 400, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        if (open is null) return new Window { Width = 400, Height = height, Content = card };
        var ground = new Border { Child = card };
        ground.Bind(Border.BackgroundProperty, ground.GetResourceObservable("Ground"));
        return new Window { Width = 400 + 340, Height = height, Content = ground };
    }
}
