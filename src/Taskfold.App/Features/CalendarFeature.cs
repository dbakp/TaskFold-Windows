using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Board;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.ViewOptions;
using Avalonia.VisualTree;
using Taskfold.Core;

namespace Taskfold.App.Features;

/// <summary>Registers the Calendar section, the board and calendar layouts of a list, and the View-menu options.</summary>
public static class CalendarFeature
{
    static CalendarSection? Current => Shell.Window?.GetVisualDescendants() is { } d ? System.Linq.Enumerable.FirstOrDefault(System.Linq.Enumerable.OfType<CalendarSection>(d)) : null;

    public static void Register()
    {
        Shell.Sections[SectionKind.Calendar] = () => new CalendarSection();
        Shell.Layout = LayoutHost.Build;
        ViewOptionCommands.Sync();

        bool InCalendar() => Shell.Model?.Section.Kind == SectionKind.Calendar || Current is not null;
        Shell.Add("calendar.today", "Today in Calendar", "Go", "Ctrl+Alt+T", () => Current?.GoToToday(), InCalendar);
        Shell.Add("calendar.previous", "Previous Period", "Go", null, () => Current?.Shift(-1), InCalendar);
        Shell.Add("calendar.next", "Next Period", "Go", null, () => Current?.Shift(1), InCalendar);
        foreach (var (id, title, mode) in new[]
        {
            ("day", "Calendar: Day", CalendarMode.Day), ("3day", "Calendar: 3 Days", CalendarMode.ThreeDay), ("5day", "Calendar: 5 Days", CalendarMode.FiveDay),
            ("week", "Calendar: 7 Days (Week)", CalendarMode.Week), ("month", "Calendar: Month", CalendarMode.Month), ("year", "Calendar: Year", CalendarMode.Year),
        })
        {
            var m = mode;
            Shell.Add("calendar.mode." + id, title, "Go", null, () => { if (Current is { } c) c.Mode = m; else AppHost.Current.Settings.Set(AppSettings.CalendarMode, CalendarSection.ModeKey(m)); }, InCalendar);
        }
        Shell.Add("calendar.panel", "Show/Hide Day Panel", "Go", "Ctrl+Alt+I", () => { if (Current is { } c) c.ShowDayPanel = !c.ShowDayPanel; }, InCalendar);
    }
}
