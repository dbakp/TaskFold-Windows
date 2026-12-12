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
        Shell.Add("calendar.previous", "Previous period", "Go", null, () => Current?.Shift(-1), InCalendar);
        Shell.Add("calendar.next", "Next period", "Go", null, () => Current?.Shift(1), InCalendar);
        foreach (var (id, title, mode) in new[]
        {
            ("day", "Calendar: day", CalendarMode.Day), ("3day", "Calendar: 3 days", CalendarMode.ThreeDay), ("5day", "Calendar: 5 days", CalendarMode.FiveDay),
            ("week", "Calendar: 7 days (week)", CalendarMode.Week), ("month", "Calendar: month", CalendarMode.Month), ("year", "Calendar: year", CalendarMode.Year),
        })
        {
            var m = mode;
            Shell.Add("calendar.mode." + id, title, "Go", null, () => { if (Current is { } c) c.Mode = m; else AppHost.Current.Settings.Set(AppSettings.CalendarMode, CalendarSection.ModeKey(m)); }, InCalendar);
        }
        Shell.Add("calendar.panel", "Show/hide day panel", "Go", "Ctrl+Alt+I", () => { if (Current is { } c) c.ShowDayPanel = !c.ShowDayPanel; }, InCalendar);
    }
}
