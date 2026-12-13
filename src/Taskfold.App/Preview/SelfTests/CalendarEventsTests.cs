using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Daily;
using Taskfold.App.Views.Rituals;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;
using CalendarMode = Taskfold.Core.CalendarMode;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Calendar events (subscriptions read through the real parser from invented offline feeds, the privacy choices, the day grid and
/// all-day lane, the ring and the rituals, the Settings section) and the multi-day card columns (structure, ordering, selection,
/// drag and drop, first weekday). Nothing here touches the network: the fetcher is <see cref="PreviewFeeds"/>.
/// </summary>
internal static class CalendarEventsTests
{
    public static void Run()
    {
        try
        {
            Group("calendar events", DayGrid);
            Group("calendar events", Choices);
            Group("calendar events", RingAndRituals);
            Group("calendar events", SettingsSection);
            Group("calendar columns", Columns);
            Group("calendar columns", Weekdays);
            Group("calendar columns", Drops);
        }
        finally { CalendarServices.Stop(); CalendarServices.Clear(); CalendarServices.Clock = () => DateTimeOffset.Now; }
    }

    static AppHost Host() => Filled(Fixtures.AddPlanning);

    /// <summary>"17:00–17:45" in the regional pattern (the grid blocks follow TimeFormat, not a fixed one).</summary>
    static string Span(int h1, int m1, int h2, int m2) => TimeFormat.Short(new TimeOnly(h1, m1)) + "–" + TimeFormat.Short(new TimeOnly(h2, m2));

    static CalendarSection Calendar(MainWindow window) => First<CalendarSection>(window)!;

    static Point In(Visual from, Control to, Point p) => from.TranslatePoint(p, to) ?? p;

    static IEnumerable<string> Tips(TimeGridCanvas canvas) => canvas.Children.OfType<Panel>().Select(p => ToolTip.GetTip(p) as string ?? "");

    static void Drag(Window w, Point from, Point to)
    {
        w.MouseMove(from, RawInputModifiers.None); Pump();
        w.MouseDown(from, MouseButton.Left, RawInputModifiers.None); Pump();
        for (var i = 1; i <= 6; i++) w.MouseMove(new Point(from.X + (to.X - from.X) * i / 6, from.Y + (to.Y - from.Y) * i / 6), RawInputModifiers.LeftMouseButton);
        Pump();
        w.MouseUp(to, MouseButton.Left, RawInputModifiers.None); Pump();
    }

    static void Tap(Window w, Point p)
    {
        w.MouseMove(p, RawInputModifiers.None); Pump();
        w.MouseDown(p, MouseButton.Left, RawInputModifiers.None); Pump();
        w.MouseUp(p, MouseButton.Left, RawInputModifiers.None); Pump();
    }

    // ---- Events in the Day view ----

    static void DayGrid()
    {
        var host = Host();
        var feeds = CalendarPreviews.Install(host);
        Check(feeds.Requests == 2, "each subscription was read once through the fake fetcher (" + feeds.Requests + " requests, no network)");
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        cal.Mode = CalendarMode.Day; cal.GoToToday(); Pump(8);
        var canvas = First<TimeGridCanvas>(cal)!;
        var tips = Tips(canvas).ToList();
        Check(tips.Any(t => t.StartsWith("Design review")), "a timed event is drawn on the grid");
        Check(tips.Any(t => t.StartsWith("Team lunch")) && tips.Any(t => t.StartsWith("School pick-up")), "events of every visible calendar are drawn");
        Check(tips.Any(t => t.StartsWith("Busy\n" + Span(17, 0, 17, 45))), "a private event reads Busy even with titles on");
        Check(!tips.Any(t => t.Contains("Dentist")), "the private event's title is never shown");
        Check(!tips.Any(t => t.Contains("Focus time")), "an event marked free takes no space");
        Check(HasText(cal, "Mira's birthday · All day · Family"), "an all-day event shows in the all-day lane as 'Title · All day · Calendar'");

        // Events and tasks share the lanes: the 09:30 event and the 09:45 task sit side by side.
        var planning = canvas.Children.OfType<Panel>().First(p => (ToolTip.GetTip(p) as string ?? "").StartsWith("Planning sync"));
        var sync = canvas.Children.OfType<Panel>().First(p => (ToolTip.GetTip(p) as string ?? "").StartsWith("Sync with design"));
        Check(Math.Abs(planning.Bounds.Left - sync.Bounds.Left) > 5, "an event and an overlapping task are laid out in separate lanes");

        // Clicking an event opens the read-only sheet.
        if (canvas.FindAncestorOfType<ScrollViewer>() is { } sv) { sv.Offset = new Vector(0, 450); Pump(); }
        var review = canvas.Children.OfType<Panel>().First(p => (ToolTip.GetTip(p) as string ?? "").StartsWith("Design review"));
        var at = In(canvas, window, review.Bounds.Center);
        Tap(window, at);
        var sheet = OpenDialogs().FirstOrDefault(d => d.Title == "Calendar event");
        Check(sheet is not null, "clicking an event opens the Calendar event sheet");
        if (sheet is not null)
        {
            Check(HasText(sheet, "Design review") && HasText(sheet, "Read-only calendar event") && HasText(sheet, "Work"), "the sheet names the event, its calendar and says it is read-only");
            Check(HasText(sheet, "Starts") && HasText(sheet, "Ends") && HasText(sheet, "All day"), "the sheet lists Starts, Ends and All day");
            Check(First<Button>(sheet, b => FirstText(b) == "Save") is null && First<TextBox>(sheet) is null, "the sheet has nothing to edit");
        }
        CloseDialogs();

        // Dragging an event does nothing to it or to any task.
        var before = host.Rows("tasks").Select(t => t.ToJsonString()).ToList();
        var from = In(canvas, window, review.Bounds.Center);
        Drag(window, from, new Point(from.X + 80, from.Y + 90));
        Check(host.Rows("tasks").Select(t => t.ToJsonString()).SequenceEqual(before), "dragging an event changes no task");
        CloseDialogs();
        Close(window);
    }

    // ---- The two choices ----

    static void Choices()
    {
        var host = Host();
        CalendarPreviews.Install(host);
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        cal.Mode = CalendarMode.Day; cal.GoToToday(); Pump(8);
        List<string> Tips2() => Tips(First<TimeGridCanvas>(cal)!).ToList();

        CalendarServices.SetShowTitles(false); Pump(8);
        Check(Tips2().Any(t => t.StartsWith("Busy\n" + Span(10, 0, 11, 0))) && !Tips2().Any(t => t.StartsWith("Design review")), "with titles off every event reads Busy");
        Check(host.Settings.Bool(CalendarServices.ShowTitlesKey, true) == false, "the choice is stored on this device");
        CalendarServices.SetShowTitles(true); Pump(8);

        CalendarServices.SetVisible("cal-work", false); Pump(8);
        Check(!Tips2().Any(t => t.StartsWith("Design review")) && Tips2().Any(t => t.StartsWith("School pick-up")), "hiding a calendar removes only its events");
        Check(!CalendarServices.Subscriptions().First(s => s.Id == "cal-work").Visible, "the visibility is stored");
        CalendarServices.SetVisible("cal-work", true); Pump(8);
        Check(Tips2().Any(t => t.StartsWith("Design review")), "showing it brings them back");

        CalendarServices.SetColor("cal-work", "#EF4444"); Pump(8);
        Check(CalendarServices.Subscriptions().First(s => s.Id == "cal-work").Color == "#EF4444", "a calendar's colour is stored");

        CalendarServices.SetCountAsBusy(false); Pump(8);
        Check(!Tips2().Any(t => t.EndsWith("\nWork") || t.EndsWith("\nFamily")), "with the master switch off no event is drawn");
        Check(!HasText(cal, "Mira's birthday"), "...nor in the all-day lane");
        CalendarServices.SetCountAsBusy(true); Pump(8);
        Check(HasText(cal, "Mira's birthday"), "switching it on again shows them");
        Close(window);
    }

    // ---- Ring, Today header, rituals ----

    static void RingAndRituals()
    {
        var host = Filled(Fixtures.AddDaily);
        CalendarServices.Clear();
        var without = DailyServices.Ring(host);
        var noEvents = RitualData.Events.Count;
        CalendarPreviews.Install(host);
        var with = DailyServices.Ring(host);
        Check(noEvents == 0 && RitualData.Events.Count > 0, "the rituals read the events of the next eight days (" + RitualData.Events.Count + ")");
        Check(with.FreeMinutes < without.FreeMinutes, $"events reduce the Today ring's free time ({without.FreeMinutes} to {with.FreeMinutes} min)");

        CalendarServices.SetCountAsBusy(false);
        Check(DailyServices.Ring(host).FreeMinutes == without.FreeMinutes && RitualData.Events.Count == 0, "the master switch takes events out of the ring and the rituals");
        CalendarServices.SetCountAsBusy(true);

        var window = Main(host, "today");
        var header = First<TodayHeaderView>(window);
        Check(header is not null, "the Today header is shown");
        if (header is not null)
        {
            var before = string.Join("|", Texts(header));
            CalendarServices.SetCountAsBusy(false); Pump(8);
            var off = string.Join("|", Texts(header));
            CalendarServices.SetCountAsBusy(true); Pump(8);
            Check(before != off && string.Join("|", Texts(header)) == before, "the Today header rebuilds when events change");
        }
        Close(window);
    }

    // ---- Settings: Calendars ----

    static void SettingsSection()
    {
        var host = Host();
        var feeds = CalendarPreviews.Install(host, true, failFamilyAfterSuccess: true);
        var section = new CalendarsSection();
        var window = Show(Views.Settings.Ui.Page(section), 640, 760);
        Pump(6);
        Check(HasText(section, "Work") && HasText(section, "Family"), "both subscriptions are listed");
        Check(HasText(section, "Updated just now") && HasText(section, "Couldn't refresh · updated 3 h ago"), "each shows when it was last updated, or that it couldn't refresh");
        Check(!Texts(section).Any(t => t.Contains("work-0001") || t.Contains("/feeds/")), "the address is shown as a host name only");

        // A bad address is refused with a sentence; nothing is stored.
        section.AddressBox.Text = "not an address";
        var refused = section.AddFromFields();
        Check(refused is not null && section.Message.Length > 0 && CalendarServices.Subscriptions().Count == 2, "an invalid address is refused with a message");
        // A good address is stored on this device and read in the background by the fake fetcher.
        var added = "https://calendar.example.invalid/feeds/new-0003.ics";
        feeds.Set(added, PreviewFeeds.Work(host.Today, host.Zone));
        section.AddressBox.Text = added; section.NameBox.Text = "Side project";
        Check(section.AddFromFields() is null, "a valid address is accepted");
        Check(Until(() => feeds.Requests >= 4 && CalendarServices.Ics!.StatusOf(CalendarServices.Subscriptions()[2].Id).State == CalendarSourceState.Ready), "the new calendar is read in the background (requests: " + feeds.Requests + ")");
        Pump(6);
        Check(CalendarServices.Subscriptions().Count == 3 && HasText(section, "Side project"), "it is listed under the name given");
        Check(host.Settings.Node(CalendarSubscriptions.SettingsKey)?.ToJsonString().Contains("new-0003") == true, "the address is stored in this device's settings");
        var everything = string.Join("", new[] { "tasks", "projects", "sections", "labels", "view_preferences", "view_orders", "comments", "reminders" }.SelectMany(host.Rows).Select(r => r.ToJsonString()));
        Check(!everything.Contains("example.invalid"), "no address is written to any synced table");
        Check(CalendarServices.Subscriptions().Any(s => s.Name == "Side project" && s.Location == added), "...and it is a duplicate-checked, normalised location");
        Check(CalendarServices.Add(added) is { } dup && dup.Contains("already"), "adding the same address twice is refused");

        // Colour, visibility, refresh, remove.
        var swatch = All<Button>(section).First(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Colour #8B5CF6");
        Click(swatch); Pump(6);
        Check(CalendarServices.Subscriptions().Any(s => s.Color == "#8B5CF6"), "a colour swatch sets the calendar's colour");
        var toggles = All<ToggleSwitch>(section).Where(t => !Avalonia.VisualTree.VisualExtensions.GetVisualAncestors(t).OfType<CloudCalendarsSection>().Any()).ToList(); // the cloud accounts section has its own switches
        Check(toggles.Count >= 5, "each calendar has a show switch beside the two choices (" + toggles.Count + " switches)");
        toggles[2].IsChecked = false; Pump(6);
        Check(CalendarServices.Subscriptions().Count(s => !s.Visible) == 1, "the show switch hides that calendar");
        toggles[0].IsChecked = false; Pump(6);
        Check(!CalendarServices.Hub.CountAsBusy && !host.Settings.Bool(CalendarServices.CountAsBusyKey, true), "'Count events as busy time' turns events off for planning and is stored");
        CalendarServices.SetCountAsBusy(true);

        feeds.SeenValidators.Clear();
        var refresh = All<Button>(section).First(b => FirstText(b) == "Refresh");
        Click(refresh);
        Check(Until(() => feeds.SeenValidators.Count == 1), "Refresh reads that calendar again");
        Check(feeds.SeenValidators.FirstOrDefault() == "\"fixture-1\"", "...sending the validator from the last read, so an unchanged calendar costs little");

        var remove = All<Button>(section).First(b => FirstText(b) == "Remove");
        Click(remove); Pump(6);
        Check(CalendarServices.Subscriptions().Count == 2, "Remove deletes a subscription");
        Close(window);

        // The fake fetcher must have been the only transport.
        Check(feeds.Requests >= 5, "all reads went through the fake fetcher (" + feeds.Requests + ")");
    }

    // ---- Multi-day card columns ----

    static void Columns()
    {
        CalendarServices.Clear();
        var host = Host();
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        cal.GoToToday();
        foreach (var (mode, count) in new[] { (CalendarMode.ThreeDay, 3), (CalendarMode.FiveDay, 5), (CalendarMode.Week, 7) })
        {
            cal.Mode = mode; Pump(8);
            var view = First<DayColumnsView>(cal);
            Check(view is not null && view.ColumnCount == count, $"{mode} shows {count} card columns");
            Check(First<TimeGridCanvas>(cal) is null, $"{mode} has no hour grid");
        }
        cal.Mode = CalendarMode.Week; Pump(8);
        var week = First<DayColumnsView>(cal)!;
        var today = host.Today;
        var index = week.Days.ToList().IndexOf(today);
        Check(index >= 0, "the week contains today");
        var expected = CalendarColumns.Cards(host.Rows("tasks").Where(t => !t.Bool("is_heading")), today, CalendarColumns.ManualOrder(host.Rows("view_orders"), today), host.ZoneId).Select(t => t.Id()).ToList();
        Check(week.CardIds(index).SequenceEqual(expected) && expected.Count >= 5, $"today's column lists its tasks in the Core order ({expected.Count} cards)");
        Check(HasText(week, "Sync with design") && HasText(week, "9:45"), "a card shows the title and the planned time");
        Check(All<Border>(week).Any(b => b.Tag is JsonObject), "cards are bordered and tagged with their task");
        var empty = week.Days.ToList().FindIndex(d => CalendarColumns.Cards(host.Rows("tasks"), d, [], host.ZoneId).Count == 0);
        if (empty >= 0) Check(HasText(week, "Nothing planned"), "an empty day says Nothing planned");

        // Count beside the date (wide), compact cards (narrow).
        // The count would read like a day number ("10" in a week with the 10th), so only text beyond the day labels counts.
        var openCount = expected.Count(id => !host.Find("tasks", id)!.Bool("completed")).ToString();
        Check(week.Fit.Compact && Texts(week).Count(t => t == openCount) <= week.Days.Count(d => d.Day.ToString() == openCount), "a week in this window is compact: smaller cards and no count beside the date (" + week.Fit.ColumnWidth.ToString("0") + "px columns)");
        cal.Mode = CalendarMode.FiveDay; Pump(8);
        var five = First<DayColumnsView>(cal)!;
        var fiveToday = five.Days.ToList().IndexOf(today);
        var fiveOpen = CalendarColumns.Cards(host.Rows("tasks"), today, [], host.ZoneId).Count(t => !t.Bool("completed")).ToString();
        Check(fiveToday >= 0 && !five.Fit.Compact, "five days at this width use the full card (" + five.Fit.ColumnWidth.ToString("0") + "px columns)");
        Check(Texts(five).Contains(fiveOpen), "the header shows the open count beside the date (" + fiveOpen + ")");
        cal.Mode = CalendarMode.Week; Pump(8);
        window.Width = 700; Pump(10);
        var narrow = First<DayColumnsView>(cal)!;
        Check(narrow.Fit.Compact || narrow.Fit.Scrolls, "in a narrow window cards go compact or the period scrolls (" + narrow.Fit.ColumnWidth.ToString("0") + "px columns)");
        window.Width = 1380; Pump(10);

        // Clicking a card selects its day; double click opens the task.
        cal.Mode = CalendarMode.Week; Pump(8);
        week = First<DayColumnsView>(cal)!;
        var other = week.Days.ToList().FindIndex(d => d != today && CalendarColumns.Cards(host.Rows("tasks"), d, [], host.ZoneId).Count > 0);
        var card = All<Border>(week).First(b => b.Tag is JsonObject t && week.CardIds(other).Contains(t.Id()));
        var target = ((JsonObject)card.Tag!).Id();
        var centre = In(card, window, new Point(card.Bounds.Width * 0.6, card.Bounds.Height / 2));
        Tap(window, centre); Pump(8);
        Check(cal.Selected == week.Days[other], "clicking a card selects its day");
        string? opened = null;
        Shell.OpenTask = id => opened = id;
        week = First<DayColumnsView>(cal)!;
        card = All<Border>(week).First(b => b.Tag is JsonObject t && t.Id() == target);
        centre = In(card, window, new Point(card.Bounds.Width * 0.6, card.Bounds.Height / 2));
        var open = ((ContextMenu)card.ContextMenu!).Items.OfType<MenuItem>().First(m => m.Header as string == "Open");
        open.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent)); Pump();
        Check(opened == target, "the card's Open command opens the task");
        Close(window);
    }

    static void Weekdays()
    {
        CalendarServices.Clear();
        var host = Host();
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        cal.GoToToday();
        foreach (var (setting, day) in new[] { ("monday", DayOfWeek.Monday), ("sunday", DayOfWeek.Sunday), ("saturday", DayOfWeek.Saturday) })
        {
            host.Settings.Set(WeekStart.Key, setting);
            cal.Mode = CalendarMode.Day; Pump(); cal.Mode = CalendarMode.Week; Pump(8);
            var first = First<DayColumnsView>(cal)!.Days[0];
            Check(first.DayOfWeek == day, $"the week starts on {day} when Settings say {setting} (starts on {first.DayOfWeek})");
        }
        host.Settings.Set(WeekStart.Key, "monday");
        cal.Mode = CalendarMode.Day; Pump(); cal.Mode = CalendarMode.Week; Pump(8);
        var days = First<DayColumnsView>(cal)!.Days;
        Check(days.Count(d => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) == 2 && days.Count == 7, "weekends are ordinary columns, as on the Mac");
        Close(window);
    }

    static void Drops()
    {
        CalendarServices.Clear();
        var host = Host();
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        DayColumnsView.ExpandDay(host.Today);
        cal.GoToToday(); cal.Mode = CalendarMode.Week; Pump(8);
        var view = First<DayColumnsView>(cal)!;
        var today = host.Today;
        var from = view.Days.ToList().IndexOf(today);
        var to = from + 1 < view.ColumnCount ? from + 1 : from - 1;
        var destination = view.Days[to];

        // A real pointer drag from one column to the next.
        var task = Task(host, "Call the bank")!;
        var card = All<Border>(view).First(b => b.Tag is JsonObject t && t.Id() == task.Id());
        var start = In(card, window, new Point(card.Bounds.Width * 0.6, card.Bounds.Height / 2));
        var column = view.Fit.ColumnWidth + CalendarColumns.Divider;
        Drag(window, start, new Point(start.X + (to - from) * column, start.Y + 30));
        Check(Until(() => Task(host, "Call the bank")!.Str("due_date") == Wire.Day(destination)), "dragging a card to another column reschedules it to that day");
        Check(Task(host, "Call the bank")!.StrOr("due_time").StartsWith("16:45"), "...keeping its time of day");
        var order = CalendarColumns.ManualOrder(host.Rows("view_orders"), destination);
        Check(order.Contains(task.Id()), "...and places it in the destination day's order");

        // A drop above the columns (outside) does nothing; a completed task never moves.
        var done = host.Rows("tasks").FirstOrDefault(t => t.Bool("completed") && CivilDay.PlannedDay(t, host.ZoneId) == Wire.Day(today));
        if (done is not null)
        {
            var edits = CalendarColumns.Drop(done, destination, host.Rows("tasks"), host.Rows("view_orders"), host.UserId, today, host.Zone);
            Check(edits.Count == 0, "a completed task is never moved by a drop");
        }

        // The same write through the view's own entry point, then undo restores both the day and the order.
        view = First<DayColumnsView>(cal)!;
        var other = Task(host, "Order flowers")!;
        var originalDay = other.Str("due_date");
        Wait(view.DropOn(other, from));
        Check(Task(host, "Order flowers")!.Str("due_date") == Wire.Day(view.Days[from]), "a drop through the view writes the day");
        Wait(TaskActions.Current.UndoAsync().ContinueWith(_ => true));
        Check(Task(host, "Order flowers")!.Str("due_date") == originalDay, "undo puts the task back on its day");
        Close(window);
    }
}
