using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Daily;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The mark that flies from a completed row into the Today ring, and the ring settling to its new value.</summary>
internal static class RingFlightSelfTests
{
    public static void Run() { Group("ringflight", Flight); }

    static int Dots(Window w) => w.GetVisualDescendants().OfType<Ellipse>().Count(e => Equals(e.Tag, "ringFlight"));

    static void Flight()
    {
        var host = Filled(Fixtures.AddDaily);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        TodayHeaderView H() => (TodayHeaderView)ws.FindControl<ContentControl>("TodayHeaderHost")!.Content!;
        TaskActions.Current.ClearHistory();
        CompletionLinger.Clear();
        CompletionLinger.LingerSeconds = 600;
        Motion.ReducedOverride = false; Motion.ResetFlights();
        try
        {
            Check(H().Ring is not null, "the Today header shows the ring");
            var open = ws.Model.Rows.OfType<Models.TaskLine>().Where(l => !l.Completed).ToList();
            Check(open.Count >= 2, "Today has open rows");
            double Expect() { var r = DailyServices.Ring(host); return r.PlannedMinutes <= 0 ? 0 : (double)r.DoneMinutes / r.PlannedMinutes; }
            var before = H().RingProgress;
            Check(Math.Abs(before - Expect()) < 1e-9, "the ring value matches done / planned before: " + before);
            var target = open.First(l => host.Rows("tasks").Any(t => t.Id() == l.Id && Row.DurationMinutes(t) is > 0));

            Motion.FlightFreeze = 0.3;
            Wait(TaskActions.Current.ToggleAsync(host.Find("tasks", target.Id)!)); Pump();
            Check(Dots(window) >= 1, "a mark is on the overlay layer after the completion");
            Check(ws.FlightsInAir >= 1 && Motion.FlightsActive >= 1, "the flight is counted");
            Check(Math.Abs(H().Ring!.DisplayedProgress - before) < 1e-9 && H().RingProgress > before, "the ring still shows the old arc while the mark is in the air (shows " + H().Ring.DisplayedProgress + ")");
            Motion.FlightFreeze = null;
            Check(Until(() => Dots(window) == 0 && Motion.FlightsActive == 0, 2500), "the mark is gone after the flight");
            Until(() => H().Ring is { Settle: >= 1 }, 1500);
            var after = H().RingProgress;
            Check(after > before && Math.Abs(after - Expect()) < 1e-9, "the ring value equals done / planned after completion: " + after);
            Check(Math.Abs(H().Ring!.DisplayedProgress - after) < 1e-6, "and what is drawn arrives at it: " + H().Ring.DisplayedProgress);

            Wait(TaskActions.Current.UndoAsync()); Pump();
            Until(() => H().Ring is { Settle: >= 1 }, 1500);
            Until(() => Math.Abs(H().RingProgress - before) < 1e-9, 1500);
            Check(Dots(window) == 0, "undo sends no mark");
            Check(Math.Abs(H().RingProgress - before) < 1e-9 && Math.Abs(H().Ring!.DisplayedProgress - before) < 1e-6, "the ring is back to " + before + " after undo: " + H().RingProgress);

            // Frozen mid-flight: the dot is between the row and the ring, not at either end.
            CompletionLinger.Clear();
            Motion.FlightFreeze = 0.5;
            Wait(TaskActions.Current.ToggleAsync(host.Find("tasks", target.Id)!)); Pump(); Pump();
            Check(Dots(window) == 1, "one mark mid-flight");
            Motion.FlightFreeze = null;
            Check(Until(() => Dots(window) == 0, 2500), "it lands and goes");
            Wait(TaskActions.Current.UndoAsync()); Pump();

            // Many at once: a few marks, not dozens.
            CompletionLinger.Clear();
            Motion.FlightFreeze = 0.5;
            var ids = ws.Model.Rows.OfType<Models.TaskLine>().Where(l => !l.Completed).Select(l => l.Id).ToList();
            var launched = ws.FlyToRing(ids);
            Check(launched <= WorkspaceView.MaxFlights && Dots(window) <= WorkspaceView.MaxFlights, $"a bulk change sends at most {WorkspaceView.MaxFlights} marks ({launched}, {ids.Count} rows)");
            Motion.FlightFreeze = null;
            Check(Until(() => Dots(window) == 0 && Motion.FlightsActive == 0, 2500), "they all land");

            // Reduced motion: no flight at all, the value still updates.
            Motion.ReducedOverride = true;
            CompletionLinger.Clear();
            var other = ws.Model.Rows.OfType<Models.TaskLine>().First(l => !l.Completed);
            Wait(TaskActions.Current.ToggleAsync(host.Find("tasks", other.Id)!)); Pump();
            Check(Dots(window) == 0 && Motion.FlightsActive == 0, "reduced motion: no mark");
            Check(Math.Abs(H().RingProgress - Expect()) < 1e-9 && Math.Abs(H().Ring!.DisplayedProgress - Expect()) < 1e-9, "reduced motion: the value just updates");
            Motion.ReducedOverride = false;

            // Ring hidden: nothing to fly to, nothing breaks.
            host.Settings.Set(AppSettings.ShowDayRing, false);
            var nudge = ws.Model.Rows.OfType<Models.TaskLine>().First(l => !l.Completed);
            Wait(TaskActions.Current.ToggleAsync(host.Find("tasks", nudge.Id)!)); Until(() => H().Ring is null && Motion.FlightsActive == 0, 2500);
            Check(H().Ring is null, "the ring is switched off");
            var okHidden = NoThrow("flight with the ring hidden", () =>
            {
                Check(ws.FlyToRing(ws.Model.Rows.OfType<Models.TaskLine>().Select(l => l.Id).ToList()) == 0, "no mark without a ring");
                var again = ws.Model.Rows.OfType<Models.TaskLine>().FirstOrDefault(l => !l.Completed);
                if (again is not null) Wait(TaskActions.Current.ToggleAsync(host.Find("tasks", again.Id)!));
                Pump();
            });
            Check(okHidden && Dots(window) == 0, "completing with the ring hidden is safe");
            host.Settings.Set(AppSettings.ShowDayRing, true);
        }
        finally { Motion.ReducedOverride = null; Motion.ResetFlights(); CompletionLinger.Clear(); CompletionLinger.LingerSeconds = CraftMoments.LingerDuration; }
        Close(window);
    }
}
