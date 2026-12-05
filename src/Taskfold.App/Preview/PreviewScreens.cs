using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;

namespace Taskfold.App.Preview;

/// <summary>The screens rendered by <c>--capture</c>, each built on fixture data only.</summary>
public static class PreviewScreens
{
    public static IEnumerable<(string Name, Func<Window> Make)> All(string[] args)
    {
        var only = args.FirstOrDefault(a => a.StartsWith("--screen=", StringComparison.Ordinal))?["--screen=".Length..];
        foreach (var screen in Screens())
            if (only is null || screen.Name == only) yield return screen;
    }

    static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        Func<Window> Workspace(string key) => () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            host.Settings.Set(Services.AppSettings.Section, key);
            FeatureRegistry.Register();
            return new MainWindow();
        };
        yield return ("main", Workspace("today"));
        yield return ("inbox", Workspace("inbox"));
        yield return ("upcoming", Workspace("upcoming"));
        yield return ("all", Workspace("all"));
        // Rituals: each ritual on a filled workspace, the clock pinned to 08:00 so captures do not depend on the time of day.
        Func<Window> Ritual(Func<Control> make) => () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            Fixtures.AddRitualData(host);
            FeatureRegistry.Register();
            var zone = host.Zone;
            Views.Rituals.RitualData.Clock = () => new DateTimeOffset(host.Today.ToDateTime(new TimeOnly(8, 0)), zone.GetUtcOffset(host.Today.ToDateTime(new TimeOnly(8, 0))));
            var frame = new Avalonia.Controls.Border { Child = make() };
            frame.Bind(Avalonia.Controls.Border.BackgroundProperty, frame.GetResourceObservable("Ground"));
            return new Window { Width = 880, Height = 680, Content = frame };
        };
        yield return ("plan-day", Ritual(() => new Views.Rituals.PlanDayView()));
        yield return ("plan-day-estimate", Ritual(() => new Views.Rituals.PlanDayView(start: Taskfold.Core.DayPlanStep.Estimate)));
        yield return ("plan-day-timeblock", Ritual(() => new Views.Rituals.PlanDayView(start: Taskfold.Core.DayPlanStep.TimeBlock)));
        yield return ("plan-day-done", Ritual(() => new Views.Rituals.PlanDayView(start: Taskfold.Core.DayPlanStep.Done)));
        yield return ("shutdown", Ritual(() => new Views.Rituals.ShutdownView()));
        yield return ("shutdown-closed", Ritual(() => new Views.Rituals.ShutdownView(closed: true)));
        yield return ("weekly-review", Ritual(() => new Views.Rituals.WeeklyReviewView()));
        yield return ("weekly-review-step", Ritual(() => new Views.Rituals.WeeklyReviewView(step: 1)));
        yield return ("inbox-review", Ritual(() => new Views.Rituals.InboxReviewView()));
        yield return ("brain-dump", Ritual(() => new Views.Rituals.BrainDumpView()));
        yield return ("brain-dump-review", Ritual(() => new Views.Rituals.BrainDumpView(Views.Rituals.BrainDumpView.SampleText, review: true)));
        yield return ("smart-reschedule", Ritual(() => new Views.Rituals.SmartRescheduleView()));
        yield return ("schedule-my-day", Ritual(() => new Views.Rituals.ScheduleMyDayView()));
        yield return ("auth", () => new Window { Width = 1100, Height = 700, Content = new Views.AuthView() });
    }
}
