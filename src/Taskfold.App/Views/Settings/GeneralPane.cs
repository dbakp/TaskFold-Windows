using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Device preference: which weekday calendars start on. Stored in settings.json as <c>firstWeekday</c>.</summary>
public static class WeekStart
{
    public const string Key = "firstWeekday";

    /// <summary>The weekday the calendar starts on: the chosen one, or Monday/Sunday following the system culture.</summary>
    public static DayOfWeek Get(AppSettings settings) => settings.String(Key, "auto") switch
    {
        "sunday" => DayOfWeek.Sunday, "monday" => DayOfWeek.Monday, "saturday" => DayOfWeek.Saturday,
        _ => CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek,
    };
}

/// <summary>Settings ▸ General: where Taskfold opens, the week, the completion sound and the starter project.</summary>
public static class GeneralPane
{
    public static Control Build(Action rebuild)
    {
        var host = AppHost.Current;
        var settings = host.Settings;
        var open = host.Mode != AccountMode.SignedOut;

        var startViews = new List<(string, string)>
        {
            ("Today", "today"), ("Inbox", "inbox"), ("Upcoming", "upcoming"), ("All tasks", "all"), ("Completed", "completed"), ("Calendar", "calendar"),
        };
        startViews.AddRange(OrganizationOrder.Sorted(host.Rows("projects").Where(p => !p.Bool("is_archived"))).Select(p => (p.StrOr("name"), "project:" + p.Id())));
        startViews.AddRange(host.Rows("labels").OrderBy(l => l.StrOr("name"), StringComparer.CurrentCultureIgnoreCase).Select(l => ("#" + l.StrOr("name"), "label:" + l.Id())));

        var basics = Ui.Card(
            Ui.Row("Start view", "Where Taskfold opens.", Ui.Combo(startViews, settings.String(AppSettings.DefaultView, "today"), v => settings.Set(AppSettings.DefaultView, v), 180), icon: Symbol.Home),
            Ui.Row("First day of the week", "Calendars and the week view start here.", Ui.Combo(
                [("Follow Windows", "auto"), ("Monday", "monday"), ("Sunday", "sunday"), ("Saturday", "saturday")], settings.String(WeekStart.Key, "auto"), v => settings.Set(WeekStart.Key, v), 160), icon: Symbol.CalendarWeekStart),
            Ui.Row("Play sound on completion", "A short sound when you complete a task.", Ui.Switch(settings.Bool(AppSettings.PlayCompletionSound, true), v => settings.Set(AppSettings.PlayCompletionSound, v)), icon: Symbol.Speaker2));

        var help = Ui.Card(
            Ui.LinkRow("Show starter project", () => Shell.Run("help.starter"), "Creates a sample project and opens it.", Symbol.Lightbulb, enabled: open));

        return Ui.TitledPage("General", basics, Ui.Heading("Task list swipes"), SwipeSettings.Card(settings, rebuild), Ui.Heading("Help"), help);
    }
}
