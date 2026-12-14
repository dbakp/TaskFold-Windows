using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Taskfold.Core;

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
        yield return ("detail", Views.Detail.DetailFixtures.Screen(false, null, 1500));
        yield return ("detail-comments", Views.Detail.DetailFixtures.Screen(false, null, 1750, true));
        yield return ("detail-date", Views.Detail.DetailFixtures.Screen(false, "when", 2050));
        yield return ("detail-selftest", Views.Detail.DetailFixtures.SelfTest());
        yield return ("detail-recurring", Views.Detail.DetailFixtures.Screen(true, "repeat", 1700));
        foreach (var screen in new[] { "notes", "heading", "reminders", "format", "format-preview", "reminder-repeat", "reminder-interval", "pinned", "pinned-note" }) yield return ("detail-" + screen, Views.Detail.NoteFixtures.Screen(screen));

        // ---- Daily ----
        Func<Window> DailyWorkspace(string key, Action<Services.AppHost>? tweak = null) => () =>
        {
            var host = Fixtures.DailyHost(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            host.Settings.Set(Services.AppSettings.Section, key);
            FeatureRegistry.Register();
            tweak?.Invoke(host);
            return new MainWindow();
        };
        Func<Window> Dialog(double width, double height, Func<Services.AppHost, Avalonia.Controls.Control> make, Action<Services.AppHost>? tweak = null) => () =>
        {
            var host = Fixtures.DailyHost(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            FeatureRegistry.Register();
            tweak?.Invoke(host);
            return new Window { Width = width, Height = height, Content = make(host) };
        };
        string FirstTask(Services.AppHost h, string title) => Taskfold.Core.Rec.Id(h.Rows("tasks").First(t => Taskfold.Core.Rec.StrOr(t, "title") == title));
        yield return ("today", DailyWorkspace("today"));
        yield return ("today-done", DailyWorkspace("today", Fixtures.CompleteToday));
        // A task just completed: its row lingers checked and dimmed in place, and the strip names it with Undo and Ctrl+Z.
        yield return ("today-linger", DailyWorkspace("today", host => { Services.CompletionLinger.LingerSeconds = 600; Services.TaskActions.Current.ToggleAsync(host.Rows("tasks").First(t => !t.Bool("completed") && t.Str("due_date") == Taskfold.Core.Wire.Day(host.Today) && !t.Bool("is_recurring"))).GetAwaiter().GetResult(); }));
        yield return ("habits", DailyWorkspace("habits"));
        // Narrow window (the sidebar becomes the icon rail) and the empty states of the lists.
        yield return ("main-narrow", () => { var w = Workspace("today")(); w.Width = 900; return w; });
        yield return ("inbox-empty", DailyWorkspace("inbox", Fixtures.CompleteInbox));
        yield return ("someday-empty", DailyWorkspace("someday"));
        yield return ("someday-review", DailyWorkspace("someday", Fixtures.AddRitualData));
        yield return ("focus", Dialog(360, 300, _ => new Border { Padding = new Avalonia.Thickness(20, 18), Child = new Views.Daily.FocusPanel() },
            h => { Views.Daily.FocusService.Instance.EnsureAttached(); Views.Daily.FocusService.Instance.StartAsync(FirstTask(h, "Review homepage copy"), 45, false).GetAwaiter().GetResult(); }));
        yield return ("pomodoro", Dialog(360, 330, _ => new Border { Padding = new Avalonia.Thickness(20, 18), Child = new Views.Daily.FocusPanel() },
            h => { var f = Views.Daily.FocusService.Instance; f.EnsureAttached(); f.StartAsync(FirstTask(h, "Draft launch announcement"), 25, true).GetAwaiter().GetResult(); f.PreviewBreakReady(); }));
        yield return ("focus-sheet", Dialog(460, 600, h => new Views.Daily.FocusSheet(FirstTask(h, "Review homepage copy"))));
        yield return ("pomodoro-sheet", Dialog(460, 700, h => new Views.Daily.FocusSheet(FirstTask(h, "Review homepage copy")), h => { Views.Daily.FocusService.Instance.EnsureAttached(); Views.Daily.FocusService.Instance.SetMode(Taskfold.Core.PomodoroMode.Pomodoro); }));
        yield return ("insights", Dialog(700, 900, _ => new Views.Daily.InsightsView()));
        yield return ("pulse", Dialog(700, 820, h => new Views.Daily.PulseView(Taskfold.Core.Rec.Id(h.Rows("projects").First()))));
        foreach (var screen in Views.Organize.OrganizePreviews.Screens()) yield return screen;
        foreach (var screen in Views.Drag.DragPreviews.Screens()) yield return screen;
        // Platform: loading state, global quick add, tray flyout.
        Services.AppHost PreviewHost(string name)
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + name + Environment.ProcessId));
            FeatureRegistry.Register();
            return host;
        }
        yield return ("loading", () => new Window { Width = 1100, Height = 700, Content = new Views.LoadingView() });
        yield return ("quick-add", () =>
        {
            PreviewHost("qa");
            var window = new Views.QuickAddWindow();
            window.PreviewText("Call Sam tomorrow 3pm p1 #Home");
            return window;
        });
        yield return ("quick-add-empty", () => { PreviewHost("qae"); return new Views.QuickAddWindow(); });
        yield return ("quick-add-added", () =>
        {
            PreviewHost("qac");
            var window = new Views.QuickAddWindow();
            window.PreviewConfirmation("Added to Inbox");
            return window;
        });
        yield return ("tray-flyout", () => { PreviewHost("tf"); return new Views.TrayFlyout(); });
        yield return ("tray-flyout-clear", () =>
        {
            var host = PreviewHost("tfc");
            Services.TaskActions.Current.DeleteAsync(host.Rows("tasks").ToList()).GetAwaiter().GetResult();
            return new Views.TrayFlyout();
        });
        Func<Window> Planning(string mode, string? project = null, string? layout = null) => () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            Fixtures.AddPlanning(host);
            Views.Calendar.CalendarSection.Reset();
            if (project is null) { host.Settings.Set(Services.AppSettings.Section, "calendar"); host.Settings.Set(Services.AppSettings.CalendarMode, mode); }
            else
            {
                var scope = Taskfold.Core.TaskScope.Project(host.Rows("projects").First(p => p.StrOr("name") == project).Id());
                Fixtures.SetLayout(host, scope, layout ?? "board");
                host.Settings.Set(Services.AppSettings.Section, scope.PreferenceKey);
            }
            FeatureRegistry.Register();
            return new MainWindow();
        };
        yield return ("calendar-week", Planning("week"));
        yield return ("calendar-day", Planning("day"));
        yield return ("calendar-month", Planning("month"));
        yield return ("calendar-year", Planning("year"));
        yield return ("board", Planning("", "Website relaunch"));
        yield return ("board-full-column", () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            Fixtures.AddPlanning(host); Fixtures.AddCrowdedDay(host);
            Views.Calendar.CalendarSection.Reset();
            Fixtures.SetLayout(host, Taskfold.Core.TaskScope.Upcoming, "board");
            host.Settings.Set(Services.AppSettings.Section, Taskfold.Core.TaskScope.Upcoming.PreferenceKey);
            FeatureRegistry.Register();
            return new MainWindow();
        });
        yield return ("calendar-3day", Planning("3day"));
        yield return ("calendar-month-narrow", () => { var w = Planning("month")(); w.Width = 880; return w; });
        yield return ("calendar-week-narrow", () => { var w = Planning("week")(); w.Width = 880; return w; });
        yield return ("project-calendar", Planning("", "Website relaunch", "calendar"));
        foreach (var screen in Views.Board.BoardPreviews.Screens()) yield return (screen.Name, screen.Build);
        foreach (var screen in RingFlightPreviews.Screens()) yield return screen;
        foreach (var screen in QuitSafetyPreviews.Screens()) yield return screen;
        foreach (var screen in Features.AppChromeFeature.Previews()) yield return screen;
        foreach (var screen in CloudPreviews.Screens()) yield return screen;
        foreach (var screen in CalendarPreviews.Screens()) yield return screen; // keep last: it installs calendar events
        foreach (var screen in CloudCalendarPreviews.Screens()) yield return screen;
        foreach (var screen in WorkflowStarterPreviews.Screens()) yield return screen;
        foreach (var screen in BriefingPreviews.Screens()) yield return screen;
        foreach (var screen in ActivityPreviews.Screens()) yield return screen;
        foreach (var screen in Views.Settings.AgentPreviews.Screens()) yield return screen;
        foreach (var screen in Views.TrayPreviews.Screens()) yield return screen;
        foreach (var screen in TaskAttachmentsPreviews.Screens()) yield return screen;
        foreach (var screen in AudioCommentPreviews.Screens()) yield return screen;
        foreach (var screen in ProfilePreviews.Screens()) yield return screen;
        foreach (var screen in GoalsReviewPreviews.Screens()) yield return screen;
        foreach (var screen in CommentImagePreviews.Screens()) yield return screen;
        foreach (var screen in CalendarAddPreviews.Screens()) yield return screen;
        foreach (var screen in VoicePreviews.Screens()) yield return screen;
        foreach (var screen in WidgetPreviews.Screens()) yield return screen;
        foreach (var screen in SmartWordsPreviews.Screens()) yield return screen;
        foreach (var screen in ComposerPreviews.Screens()) yield return screen;
        foreach (var screen in ThemePreviews.Screens()) yield return screen;
        foreach (var screen in Views.BulkEdit.BulkEditPreviews.Screens()) yield return screen;
        foreach (var screen in Views.Swipe.SwipePreviews.Screens()) yield return screen;
        foreach (var screen in Views.Detail.HolidayPreviews.Screens()) yield return screen;
        foreach (var screen in Views.Places.PlaceFixtures.Screens()) yield return screen;
        foreach (var screen in TeamOrganizationPreviews.Screens()) yield return screen;
        foreach (var screen in TeamProjectManagementPreviews.Screens()) yield return screen;
        foreach (var screen in TeamProjectAdoptionPreviews.Screens()) yield return screen;
        foreach (var screen in TeamCompletionReviewPreviews.Screens()) yield return screen;
        foreach (var screen in TeamTemplateLibraryPreviews.Screens()) yield return screen;
        foreach (var screen in TeamWorkflowRunPreviews.Screens()) yield return screen;
        foreach (var screen in TeamTaskDeletionPreviews.Screens()) yield return screen;
        foreach (var screen in TeamTaskMovePreviews.Screens()) yield return screen;
        foreach (var screen in TeamTaskPickerPreviews.Screens()) yield return screen;
        foreach (var screen in TeamInspectorPreviews.Screens()) yield return screen;
        foreach (var screen in TaskPopoverPreviews.Screens()) yield return screen;
        foreach (var screen in FinderSearchPreviews.Screens()) yield return screen;
        foreach (var screen in DialogPreviews.Screens()) yield return screen;
        foreach (var screen in Views.BulkEdit.BatchEditorPreviews.Screens()) yield return screen;
        foreach (var screen in RowPartsPreviews.Screens()) yield return screen;
        foreach (var screen in TimeBlockingPreviews.Screens()) yield return screen;
        foreach (var screen in PlanningWiringPreviews.Screens()) yield return screen;
    }
}
