using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Row swipes: precision-touchpad wheel steps through the real window, the revealed buttons, preferences, and that vertical scrolling and mouse wheels are left alone.</summary>
internal static class SwipeTests
{
    public static void Run() => Group("swipe", Touchpad);

    static void Touchpad()
    {
        var host = Filled(h => { h.Settings.Remove(RowSwipeSettings.LeadingKey); h.Settings.Remove(RowSwipeSettings.TrailingKey); h.Settings.Remove(RowSwipeSettings.FullSwipeKey);
            // The wheel's sign follows the machine's touchpad setting; cancel it so the test reads the same everywhere.
            h.Settings.Set(RowSwipeSettings.ReverseTouchpadKey, Platform.TouchpadDirection.IsNatural()); });
        // Tall enough that every row is on screen whatever else the day's list carries (a wheel outside the window reaches nothing).
        MainWindow Tall() { var w = Main(host, "today"); w.Height = 1400; Pump(6); return w; }
        var window = Tall();
        var ws = window.GetVisualDescendants().OfType<WorkspaceView>().First();
        var list = ws.FindControl<ListBox>("TaskList")!;
        var swipe = ws.Swipe;
        TaskLine Line(string title) => ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == title);
        Point Centre(TaskLine row) { var c = list.ContainerFromItem(row)!; return c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window) ?? default; }
        SwipeRow? RowOf(TaskLine row) => list.ContainerFromItem(row)!.GetVisualDescendants().OfType<SwipeRow>().FirstOrDefault();
        void Wheel(Point at, double x, double y, int steps = 3) { for (var i = 0; i < steps; i++) { window.MouseWheel(at, new Vector(x, y)); Pump(1); } }

        var plants = Line("Water the plants");
        var at = Centre(plants);
        Check(RowOf(plants) is not null, "every task row sits in a swipe host");

        // Vertical two-finger scrolling is never claimed.
        Wheel(at, 0, 0.3);
        Check(!swipe.Engine.Claiming && RowOf(plants)!.Offset == 0, "a vertical touchpad scroll leaves the row alone");
        swipe.EndWheel(); Pump(2);

        // A mouse wheel (whole notches) is never a swipe, even sideways.
        Wheel(at, 1, 0, 2);
        Check(!swipe.Engine.Claiming && RowOf(plants)!.Offset == 0, "a mouse wheel tilt is not a swipe");

        // A horizontal two-finger swipe reveals the leading action.
        Wheel(at, 0.4, 0, 3);
        Check(swipe.Engine.Claiming && RowOf(plants)!.Offset > 0, "a horizontal touchpad swipe moves the row after a few pixels: " + RowOf(plants)!.Offset);
        swipe.EndWheel(); Pump(2);
        Check(swipe.Engine.Motion.State == RowSwipeMotion.Stage.Open && Math.Abs(RowOf(plants)!.Offset - RowSwipeMotion.LeadingWidth) < 0.5, "letting go past the threshold leaves the Complete action revealed");
        var strip = RowOf(plants)!.Strip;
        var button = strip.GetVisualDescendants().OfType<Button>().FirstOrDefault();
        Check(button is not null && strip.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Complete"), "the revealed button reads Complete");
        Check(!Task(host, "Water the plants")!.Bool("completed"), "revealing alone changes nothing");
        button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Until(() => Task(host, "Water the plants")!.Bool("completed")), "pressing the revealed Complete completes the task");
        Check(Until(() => swipe.Engine.Surface is null), "the row closes once it acted");

        Taskfold.App.Services.CompletionLinger.Clear();   // the completed row would otherwise fold away and rebuild the list under the next window
        Pump(4);
        // The trailing edge shows Delete and Tomorrow; Tomorrow plans the task for tomorrow.
        window = Tall();
        ws = window.GetVisualDescendants().OfType<WorkspaceView>().First(); list = ws.FindControl<ListBox>("TaskList")!; swipe = ws.Swipe;
        var book = Line("Book train to the coast");
        at = Centre(book);
        Wheel(at, -0.4, 0, 3); swipe.EndWheel(); Pump(2);
        var row = RowOf(book)!;
        Check(Math.Abs(row.Offset + RowSwipeMotion.TrailingWidth) < 0.5, "a swipe left reveals the trailing actions");
        var names = row.Strip.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Check(names.Contains("Delete") && names.Contains("Tomorrow"), "...Delete beside Tomorrow");
        row.Strip.GetVisualDescendants().OfType<Button>().First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Tomorrow")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Until(() => Task(host, "Book train to the coast")!.Str("due_date") == Wire.Day(host.Today.AddDays(1))), "Tomorrow reschedules to tomorrow");

        // Preferences: None removes an edge; the engine follows a changed preference.
        host.Settings.Set(RowSwipeSettings.LeadingKey, "none"); Pump(4); Until(() => swipe.Engine.Motion.Leading == RowSwipeAction.None, 1000);
        var renew = Line("Renew library card");
        Wheel(Centre(renew), 0.4, 0, 3); swipe.EndWheel(); Pump(2);
        Check(!swipe.Engine.Claiming && RowOf(renew)!.Offset == 0, "an edge set to None does not move the row");
        host.Settings.Set(RowSwipeSettings.LeadingKey, "edit"); Until(() => swipe.Engine.Motion.Leading == RowSwipeAction.Edit, 1000);
        host.Settings.Set(RowSwipeSettings.FullSwipeKey, true); Until(() => swipe.Engine.Motion.FullSwipe, 1000);
        Check(swipe.Engine.Motion.Leading == RowSwipeAction.Edit && swipe.Engine.Motion.FullSwipe, "preferences reach the engine");
        Wheel(Centre(renew), 0.9, 0, 8);
        Check(swipe.Engine.Claiming && !swipe.Engine.Motion.Armed, "a full swipe never arms Edit");
        swipe.EndWheel(); Pump(2);
        Check(Until(() => RowOf(renew)!.Offset > 0) && !Task(host, "Renew library card")!.Bool("completed"), "...it only reveals the button");
        host.Settings.Remove(RowSwipeSettings.LeadingKey); host.Settings.Remove(RowSwipeSettings.FullSwipeKey);
        Until(() => swipe.Engine.Surface is null, 1000);

        // Settings pane shows the controls.
        var settings = new Views.Settings.SettingsView(Views.Settings.SettingsTab.General, null);
        var general = Show(settings, 960, 900);
        var texts = settings.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
        Check(texts.Contains("Swipe right") && texts.Contains("Swipe left") && texts.Contains("Full swipe to act"), "Settings ▸ General has the swipe controls");
        Close(general);
    }
}
