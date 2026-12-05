using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// What the ledger recorded for one project over the last seven days, then the project's activity timeline (the Mac's Project pulse
/// "Recorded in the last 7 days" and "Project activity"): counts, coverage notes, "Only my changes", events recorded together grouped,
/// and a link to the task as it is now. This is also the per-task history surface: every row names the task and opens it.
/// </summary>
public sealed class PulseActivityPanel : UserControl
{
    const int Page = 30;
    readonly AppHost _host;
    readonly ProjectPulse _pulse;
    readonly string _project;
    readonly Action<string> _openTask;
    bool _onlyMine;
    int _limit = Page;
    readonly Dictionary<string, int> _groupLimits = new();
    readonly HashSet<string> _expanded = new();

    public PulseActivityPanel(AppHost host, JsonObject project, ProjectPulse pulse, Action<string> openTask)
    {
        _host = host; _pulse = pulse; _project = project.Id(); _openTask = openTask;
        Build();
    }

    string Moment(DateTimeOffset t)
    {
        var local = TimeZoneInfo.ConvertTime(t, _host.Zone);
        return local.ToString("d MMM yyyy", CultureInfo.CurrentCulture) + ", " + local.ToString("t", CultureInfo.CurrentCulture);
    }

    void Build()
    {
        var history = _pulse.Activity!;
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(Ui.Text("Recorded in the last 7 days", "sectionHeader"));
        var from = TimeZoneInfo.ConvertTime(history.Start, _host.Zone).ToString("d MMM", CultureInfo.CurrentCulture);
        var to = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _host.Zone).ToString("d MMM", CultureInfo.CurrentCulture);
        stack.Children.Add(Ui.Text($"{from} – {to} · {_host.ZoneId}", "meta"));

        if (!history.HasHistory)
        {
            stack.Children.Add(Ui.Text(_host.Mode == AccountMode.Local ? "Activity will be recorded when you change a task on this device." : "Sync your workspace to load recorded history.", "secondary", wrap: true).With(t => t.Tag = "pulseHistoryUnavailable"));
            Content = stack;
            return;
        }

        if (history.Malformed == 0)
        {
            stack.Children.Add(Ui.Text($"{history.Completions} completion {(history.Completions == 1 ? "event" : "events")} · {history.Reopens} reopen {(history.Reopens == 1 ? "event" : "events")}", wrap: true).With(t => t.Tag = "pulseActivityCounts"));
            stack.Children.Add(Ui.Text($"{history.Additions} added · {history.MovedIn} moved in · {history.MovedOut} moved out", "meta"));
        }
        else stack.Children.Add(Ui.Text("Some activity could not be read. Refresh before relying on these counts.", "secondary", wrap: true).With(t => t.Tag = "pulseMalformed"));
        if (history.Partial) stack.Children.Add(Ui.Text("Some history is unavailable. These are the recorded changes we can verify.", "meta", wrap: true).With(t => t.Tag = "pulseHistoryPartial"));
        stack.Children.Add(Ui.Text($"Recorded history starts {Moment(history.RecordedFrom!.Value)}. Earlier work has no recorded timeline. Offline changes appear when received; a completion's chosen time is retained.", "meta", wrap: true).With(t => t.Tag = "pulseHistoryCoverage"));
        stack.Children.Add(Ui.Text((_host.Mode == AccountMode.Local ? "Saved on this device. " : "Activity is limited to currently accessible work. ") + "Ordinary checklist details do not earn separate completion credit.", "meta", wrap: true));

        stack.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 8) }.Res(Border.BackgroundProperty, "Separator"));
        stack.Children.Add(Ui.Text("Project activity", "sectionHeader"));
        stack.Children.Add(Ui.Text("Most recently received changes.", "meta"));
        var mine = new CheckBox { Content = "Only my changes", IsChecked = _onlyMine, Tag = "pulseOnlyMine" };
        mine.IsCheckedChanged += (_, _) => { _onlyMine = mine.IsChecked == true; _limit = Page; Build(); };
        stack.Children.Add(mine);

        var events = history.Timeline.Where(e => !_onlyMine || string.Equals(e.Actor, _host.UserId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (events.Count == 0)
        {
            stack.Children.Add(Ui.Text(_onlyMine ? "No recorded changes by you in this project yet." : "No recorded activity for this project yet.", "secondary").With(t => t.Tag = "pulseActivityEmpty"));
            Content = stack;
            return;
        }

        var projects = _host.Rows("projects");
        var members = MemberDirectory.Members(_project, _host);
        var groups = ActivityGroup.Reading(events);
        foreach (var group in groups.Take(_limit))
        {
            if (group.Events.Count > 1) stack.Children.Add(Group(group, projects, members));
            else stack.Children.Add(EventRow(group.Events[0], projects, members));
        }
        if (_limit < groups.Count)
        {
            var more = Ui.Button("Show more activity", () => { _limit += Page; Build(); }, "quiet"); more.Tag = "pulseMoreActivity";
            more.HorizontalAlignment = HorizontalAlignment.Left; stack.Children.Add(more);
        }
        Content = stack;
    }

    Control Group(ActivityGroup group, IReadOnlyList<JsonObject> projects, IEnumerable<JsonObject> members)
    {
        var first = group.Events[0];
        var (actor, _) = ProjectActivity.Context(first, _project, _host.Rows("tasks"), projects, members, _host.UserId);
        var head = new StackPanel { Spacing = 2 };
        head.Children.Add(Ui.Text(group.Title, size: 13.5, weight: FontWeight.SemiBold, brush: "TextPrimary"));
        head.Children.Add(Ui.Text($"{group.Events.Count} recorded changes", "meta"));
        head.Children.Add(Ui.Text(actor, "meta"));
        head.Children.Add(Ui.Text("Recorded " + Moment(first.RecordedAt), "meta"));
        var body = new StackPanel { Spacing = 12, Margin = new Thickness(0, 8, 0, 0) };
        var shown = _groupLimits.GetValueOrDefault(group.Id, Page);
        foreach (var e in group.Events.Take(shown)) body.Children.Add(EventRow(e, projects, members));
        if (shown < group.Events.Count)
        {
            var more = Ui.Button("Show more changes", () => { _groupLimits[group.Id] = shown + Page; Build(); }, "quiet"); more.Tag = "pulseMoreChanges-" + group.Id;
            more.HorizontalAlignment = HorizontalAlignment.Left; body.Children.Add(more);
        }
        var expander = new Expander { Header = head, Content = body, IsExpanded = _expanded.Contains(group.Id), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "pulseActivityGroup-" + group.Id };
        expander.Expanded += (_, _) => _expanded.Add(group.Id);
        expander.Collapsed += (_, _) => _expanded.Remove(group.Id);
        return expander;
    }

    Control EventRow(TaskActivity e, IReadOnlyList<JsonObject> projects, IEnumerable<JsonObject> members)
    {
        var (actor, task) = ProjectActivity.Context(e, _project, _host.Rows("tasks"), projects, members, _host.UserId);
        var row = new StackPanel { Spacing = 3, Tag = "pulseEvent-" + e.Id };
        row.Children.Add(Ui.Text(ProjectActivity.TitleOf(e), size: 13.5, weight: FontWeight.SemiBold, brush: "TextPrimary"));
        row.Children.Add(Ui.Text(actor, "meta").With(t => t.Tag = "pulseActor-" + e.Id));
        if (task is not null)
        {
            var id = task.Id();
            var link = new Button { Content = Ui.Text(task.StrOr("title"), size: 13, brush: "Crimson"), HorizontalAlignment = HorizontalAlignment.Left, Tag = "pulseActivityTask-" + e.Id };
            link.Classes.Add("ghost");
            ToolTip.SetTip(link, "Open the current task");
            link.Click += (_, _) => _openTask(id);
            row.Children.Add(link);
        }
        else row.Children.Add(Ui.Text("Removed or unavailable task", "meta"));
        row.Children.Add(Ui.Text("Recorded " + Moment(e.RecordedAt), "meta"));
        if (e.Kinds.Contains(ActivityKind.Completed) && Math.Abs((e.EffectiveAt - e.RecordedAt).TotalSeconds) >= 60)
            row.Children.Add(Ui.Text("Completion time " + Moment(e.EffectiveAt), "meta"));
        if (e.Kinds.Contains(ActivityKind.Moved))
            row.Children.Add(Ui.Text($"{ProjectActivity.Place(e.Before, projects)} → {ProjectActivity.Place(e.After, projects)}", "meta", wrap: true));
        return row;
    }

}
