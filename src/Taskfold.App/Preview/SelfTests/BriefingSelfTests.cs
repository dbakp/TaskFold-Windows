using System;
using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Views.Daily;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The briefing cards on Today: the morning card, "Not today", Someday, the wrap-up card and vacation mode.</summary>
internal static class BriefingSelfTests
{
    public static void Run()
    {
        try { Group("briefing", Morning); Group("briefing", WrapUp); Group("briefing", Vacation); Group("weekly review", Estimates); Group("weekly review", Reminder); }
        finally { RitualData.Clock = null; BriefingCardView.EventSource = null; BriefingCardView.CalendarConnected = () => false; }
    }

    static Control? Tagged(Avalonia.Visual root, string tag) => First<Control>(root, c => c.Tag as string == tag);

    /// <summary>Visible text including run-based lines (HasText reads only the Text property).</summary>
    static bool Has(Avalonia.Visual root, string needle)
        => All<TextBlock>(root).Where(t => t.IsVisible).Any(t => (t.Inlines is { Count: > 0 } i ? string.Concat(i.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) : t.Text ?? "").Contains(needle));

    static void Morning()
    {
        var host = Filled(h => { Fixtures.AddDaily(h); BriefingPreviews.Prepare(h, "morning"); });
        var main = Main(host, "today");
        Pump(6);
        Check(Tagged(main, "briefingMorningCard") is not null, "Today shows the morning card before the cut-off");
        Check(Has(main, "at a glance") && Has(main, "3 meetings"), "The agenda line counts the meetings");
        Check(Has(main, "6 planned") && Has(main, "to spare"), "The plan line says how the day fits");
        Check(Has(main, "Consider dropping") && Has(main, "Overdue for 9 days"), "The drop suggestion names the old task");
        Check(Tagged(main, "briefingPrimary") is Button { Content: "Schedule My Day" }, "The primary button is Schedule My Day when tasks have estimates");

        var downloads = Task(host, "Tidy the downloads folder")!;
        Click((Button)Tagged(main, "briefingSomeday")!);
        Check(Until(() => host.Rows("view_orders").FirstOrDefault(r => r.Id() == Planning.SomedayKey) is { } row && Planning.Ids(row, host.UserId).Contains(downloads.Id())), "Someday moves the suggested task to Someday");
        Pump(6);
        Check(!Has(main, "Consider dropping"), "The drop line is gone afterwards");

        Click((Button)Tagged(main, "briefingNotToday")!);
        var key = Briefing.DismissKey(Civil.Key(host.Today));
        Check(Until(() => host.Rows("view_orders").Any(r => r.Id() == key && r.StrOr("user_id") == host.UserId)), "Not today stores the planning:brief marker for today");
        Pump(6);
        Check(Tagged(main, "briefingMorningCard") is null, "Not today hides the card");
        main.Close();
    }

    static void WrapUp()
    {
        var host = Filled(h => { Fixtures.AddDaily(h); BriefingPreviews.Prepare(h, "wrapup"); });
        var main = Main(host, "today");
        Pump(6);
        Check(Tagged(main, "briefingWrapUpCard") is not null && Tagged(main, "briefingMorningCard") is null, "After working hours Today shows only the wrap-up card");
        Check(HasText(main, "Wrap up the day") && HasText(main, "5 done · 2 still open"), "The wrap-up card counts done and open tasks");
        Click((Button)Tagged(main, "briefingShutDown")!);
        Pump(8);
        Check(OpenDialogs().Any(w => w.Title == "Shut Down Day"), "Shut Down opens the shutdown ritual");
        CloseDialogs();
        main.Close();
    }

    static void Vacation()
    {
        var host = Filled(h => { Fixtures.AddDaily(h); BriefingPreviews.Prepare(h, "morning"); });
        var now = RitualData.Instant;
        Check(BriefingCardView.Current(host, now).Morning is not null, "The card shows without a vacation");
        var goals = DailyServices.Goals(host);
        goals.StartVacation(null, now);
        Check(goals.VacationStatusAt(now) is VacationStatus.On, "Vacation mode covers today");
        var outcome = Briefing.Outcome(new BriefingInputs { Tasks = host.Rows("tasks"), State = new DayPlanState(Civil.Key(host.Today)), Now = now, Zone = host.Zone, Hours = new WorkingHours(), Vacation = goals.VacationStatusAt(now) is VacationStatus.On });
        Check(outcome.Hidden == BriefingHidden.Vacation, "Vacation mode hides the briefing");
    }

    static void Estimates()
    {
        var plain = Filled(Fixtures.AddRitualData);
        Check(Views.Daily.EstimateInsightCard.Reading(plain) is null, "No estimate reading without Focus time");
        var host = Filled(h => { Fixtures.AddRitualData(h); BriefingPreviews.AddEstimateHistory(h); });
        var reading = Views.Daily.EstimateInsightCard.Reading(host);
        Check(reading is { Samples: 6, IsReliable: true } && reading.Message == "Your estimates run about 35% short", "Six finished tasks with Focus time give a reliable reading");
        var view = new WeeklyReviewView(step: 2);
        var window = Show(view, 880, 680);
        Pump(6);
        Check(HasText(view, "Estimates") && Tagged(view, "estimateInsightCard") is not null && Has(view, "Your estimates run about 35% short"), "The Estimates step shows the insight card");
        Check(Has(view, "Keep this in mind when you give next week"), "The Estimates step carries its closing line");
        Close(window);
    }

    static void Reminder()
    {
        var host = Filled();
        var notifier = new ConsoleNotifier(_ => { });
        var shown = new System.Collections.Generic.List<string>();
        var spy = new SpyNotifier(notifier, shown);
        // A reminder whose time passed an hour ago fires once when the scheduler starts.
        var zone = host.Zone;
        var past = TimeZoneInfo.ConvertTime(DateTimeOffset.Now.AddHours(-1), zone);
        host.Settings.Set(WeeklyReviewReminder.EnabledKey, true);
        host.Settings.Set(WeeklyReviewReminder.WeekdayKey, (int)past.DayOfWeek + 1);
        host.Settings.Set(WeeklyReviewReminder.MinutesKey, past.Hour * 60 + past.Minute);
        var scheduler = new Services.RemindersScheduler(host, spy);
        scheduler.Start();
        Check(shown.Contains("Weekly review"), "The weekly review reminder toast is shown when its time has passed");
        var count = shown.Count;
        scheduler.Dispose();
        var again = new Services.RemindersScheduler(host, spy);
        again.Start();
        Check(shown.Count == count, "It is not shown twice for the same occurrence");
        // Quitting hands the next occurrence to Windows.
        again.ScheduleAhead();
        Check(notifier.Scheduled.ContainsKey("taskfold.weekly-review"), "Quitting schedules the next occurrence through the notifier");
        var at = notifier.Scheduled["taskfold.weekly-review"].At;
        Check(at > DateTimeOffset.Now && at < DateTimeOffset.Now.AddDays(8), "The scheduled time is within the coming week");
        // Turned off: nothing is scheduled.
        host.Settings.Set(WeeklyReviewReminder.EnabledKey, false);
        var off = new ConsoleNotifier(_ => { });
        var third = new Services.RemindersScheduler(host, off);
        third.Start(); third.ScheduleAhead();
        Check(!off.Scheduled.ContainsKey("taskfold.weekly-review"), "With the toggle off nothing is scheduled");
        again.Dispose(); third.Dispose();
    }

    sealed class SpyNotifier(ConsoleNotifier inner, System.Collections.Generic.List<string> shown) : INotifier
    {
        public event Action<NotificationAction>? Activated { add => inner.Activated += value; remove => inner.Activated -= value; }
        public void Show(ToastRequest request) { shown.Add(request.Title); inner.Show(request); }
        public void Schedule(ToastRequest request, DateTimeOffset at) => inner.Schedule(request, at);
        public void Cancel(string tag) => inner.Cancel(tag);
        public void CancelTask(string taskId) => inner.CancelTask(taskId);
        public void CancelAll() => inner.CancelAll();
    }
}
