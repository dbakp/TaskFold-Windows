using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Daily;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Today with the morning card (with and without meetings, over-booked, no estimates) and the wrap-up card; the clock is pinned.</summary>
public static class BriefingPreviews
{
    public static DateTimeOffset At(AppHost host, int hour, int minute)
    {
        var local = host.Today.ToDateTime(new TimeOnly(hour, minute));
        return new DateTimeOffset(local, host.Zone.GetUtcOffset(local));
    }

    /// <summary>Three meetings from 09:30 (the Mac fixture): 3 h 30 m busy against the working hours.</summary>
    public static List<PlannerEvent> Meetings(AppHost host) =>
    [
        new("br-review", "work", "Design review", "Work", At(host, 9, 30), At(host, 10, 30)),
        new("br-sprint", "work", "Sprint planning", "Work", At(host, 11, 0), At(host, 12, 30)),
        new("br-oneonone", "work", "1:1 with Alex", "Work", At(host, 15, 0), At(host, 16, 0)),
    ];

    /// <summary>Replaces the fixture's tasks with a small set for the day, then pins the clock.</summary>
    public static void Prepare(AppHost host, string variant)
    {
        var user = AppHost.LocalUserId;
        var project = host.Rows("projects").First().Id();
        var mutations = host.Rows("tasks").Select(t => MutationCapture.ForDelete("tasks", t)).ToList();
        void Add(string title, int? minutes, int days = 0, int priority = 4, DateTimeOffset? done = null)
        {
            var row = MutationCapture.NewTask(user, project, host.Today.AddDays(days));
            row["title"] = title; row["priority"] = priority; row["created_at"] = Wire.Instant(At(host, 8, 0).AddDays(-30));
            if (minutes is not null && variant != "noestimates") row["duration_minutes"] = minutes;
            if (done is { } d) { row["completed"] = true; row["completed_at"] = Wire.Instant(d); }
            mutations.Add(new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row });
        }
        if (variant == "wrapup")
        {
            var earlier = At(host, 14, 0);
            Add("Review the Q4 numbers", 60, done: earlier); Add("Write the release notes", 45, done: earlier); Add("Book the dentist", 15, done: earlier);
            Add("Reply to the partner emails", 30, done: earlier); Add("Water the plants", 10, done: earlier);
            Add("Renew the parking permit", 45); Add("Sketch the next chapter", 60);
        }
        else
        {
            Add("Review the Q4 numbers", 60); Add("Sketch the next chapter", 60); Add("Renew the parking permit", 45);
            Add("Reply to the partner emails", 30); Add("Book the dentist", 15); Add("Water the plants", 15);
            Add("Send the revised proposal", 30, -1, 1);
            Add("Tidy the downloads folder", null, -9);
            if (variant == "amber") Add("Rewrite the pitch deck", 120);
        }
        host.CommitAsync(mutations).GetAwaiter().GetResult();
        var (hour, minute) = variant == "wrapup" ? (17, 48) : (8, 12);
        RitualData.Clock = () => At(host, hour, minute);
        var connected = variant != "nocalendar" && variant != "wrapup";
        BriefingCardView.CalendarConnected = () => connected;
        BriefingCardView.EventSource = () => Meetings(host);
    }

    /// <summary>Six tasks finished this month with a 30 minute estimate and 40 minutes of Focus time each (the Estimates insight becomes reliable).</summary>
    public static void AddEstimateHistory(AppHost host)
    {
        var user = AppHost.LocalUserId;
        var project = host.Rows("projects").First().Id();
        var mutations = new List<Mutation>();
        for (var i = 0; i < 6; i++)
        {
            var done = At(host, 10, 0).AddDays(-2 - i);
            var row = MutationCapture.NewTask(user, project, host.Today.AddDays(-2 - i));
            row["title"] = "Estimated " + i; row["completed"] = true; row["completed_at"] = Wire.Instant(done); row["duration_minutes"] = 30;
            mutations.Add(new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row });
            var entry = new ActualEntry("s" + i, done.ToUnixTimeMilliseconds(), 40 * 60);
            var key = ActualTime.Key(row.Id());
            mutations.Add(new Mutation { Table = "view_orders", RecordId = key, Method = Mutation.Post, Fields = new JsonObject { ["id"] = key, ["user_id"] = user, ["ids"] = new JsonArray(entry.Encoded) } });
        }
        host.CommitAsync(mutations).GetAwaiter().GetResult();
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("weekly-review-estimates", () =>
        {
            var host = Fixtures.DailyHost(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-wre" + Environment.ProcessId));
            Fixtures.AddRitualData(host);
            AddEstimateHistory(host);
            FeatureRegistry.Register();
            RitualData.Clock = () => At(host, 8, 0);
            var view = new WeeklyReviewView(step: 2);
            var frame = new Border { Child = view };
            frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("Ground"));
            return new Window { Width = 880, Height = 680, Content = frame };
        });
        foreach (var variant in new[] { "morning", "amber", "noestimates", "nocalendar", "wrapup" })
            yield return ("briefing-" + variant, () =>
            {
                var host = Fixtures.DailyHost(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-briefing-" + variant + Environment.ProcessId));
                host.Settings.Set(AppSettings.Section, "today");
                FeatureRegistry.Register();
                Prepare(host, variant);
                return new MainWindow();
            });
    }
}
