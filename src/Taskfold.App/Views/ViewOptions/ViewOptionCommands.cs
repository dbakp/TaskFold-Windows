using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.ViewOptions;

/// <summary>
/// The "View" menu of a list: layout, show completed, sort, group by, priority filter, reset. Each choice is one
/// <see cref="ViewPreferences.Set"/> write (a view_preferences row, or the saved filter's own row), sent through
/// <see cref="TaskActions.SendAsync"/>; the list then re-reads its settings. Commands have static titles, so the set is
/// registered again (<see cref="Sync"/>) whenever the list on screen changes, putting a tick on the current choice.
/// </summary>
public static class ViewOptionCommands
{
    static readonly (string Value, string Title)[] Groupings = [("none", "None"), ("project", "Project"), ("priority", "Priority"), ("deadline", "Deadline")];

    /// <summary>The scope whose settings the menu edits, or null when the screen is not a list.</summary>
    static TaskScope? CurrentScope => Shell.Model is { Section.Kind: SectionKind.Scope } m ? m.Section.Scope : null;

    static ViewPreferences.Settings Read(TaskScope scope)
    {
        var host = AppHost.Current;
        return ViewPreferences.Read(scope, host.Rows("saved_views").ToList(), host.Rows("view_preferences").ToList());
    }

    /// <summary>Registers the commands for the list on screen (call again after the scope or its settings changed).</summary>
    public static void Sync()
    {
        var scope = CurrentScope;
        var settings = scope is { } s ? Read(s) : null;
        var available = scope is { } sc ? TaskLayout.Available(sc) : Array.Empty<string>();
        bool Has() => CurrentScope is not null;
        static string Lower(string title) => title.Length > 0 ? char.ToLowerInvariant(title[0]) + title[1..] : title;
        static string Tick(bool on, string title) => (on ? "✓  " : "     ") + title;

        var order = 0;
        void Add(string id, string title, string? gesture, Action run, bool enabled, bool separator = false)
            => Shell.Add("view." + id, title, "View", gesture, run, () => enabled, separator);

        var key = 0;
        foreach (var layout in TaskLayout.All)
        {
            var l = layout;
            Add("layout." + l, Tick(settings?.Layout == l, TaskLayout.Title(l) + " layout"), "Ctrl+Alt+" + (++key), () => Set("layout", l), available.Contains(l), separator: order++ == 0);
        }
        Add("completed", Tick(settings?.IncludeCompleted == true, "Show completed"), null, () => Set("include_completed", !(settings?.IncludeCompleted ?? false)), Has(), separator: true);
        // Today and Upcoming only; a device-local choice, so the shared view rows keep their schema.
        var blockedKey = scope is { } bs ? ShellModel.ShowBlockedKey(bs) : null;
        Add("showblocked", Tick(blockedKey is not null && AppHost.Current.Settings.Bool(blockedKey, false), "Show blocked tasks"), null, ToggleBlocked, blockedKey is not null);
        var first = true;
        foreach (var (value, title) in SortOptions.Choices)
        {
            var v = value;
            var on = settings is { } st && (v == "manual" ? SortOptions.IsManual(st.SortBy) : st.SortBy == v);
            Add("sort." + v, Tick(on, "Sort by " + Lower(title)), null, () => Set("sort_by", v), Has(), separator: first);
            first = false;
        }
        var canGroup = scope is { Kind: TaskScopeKind.Saved };
        first = true;
        foreach (var (value, title) in Groupings)
        {
            var v = value;
            Add("group." + v, Tick(settings?.Grouping == v, "Group by " + Lower(title)), null, () => Set("grouping", v), canGroup, separator: first);
            first = false;
        }
        first = true;
        foreach (var p in SortOptions.PriorityFilters)
        {
            var n = p;
            Add("priority." + n, Tick(settings?.PriorityFilter == n, n == 0 ? "Show all priorities" : "Show priority " + n + " only"), null, () => Set("priority_filter", n), Has(), separator: first);
            first = false;
        }
        Add("reset", "Reset view options", null, Reset, Has(), separator: true);
    }

    /// <summary>Flips "Show blocked tasks" for Today or Upcoming (kept on this device, like the Mac's showBlockedTasks.* defaults).</summary>
    public static void ToggleBlocked()
    {
        if (CurrentScope is not { } scope || ShellModel.ShowBlockedKey(scope) is not { } key) return;
        var settings = AppHost.Current.Settings;
        settings.Set(key, !settings.Bool(key, false));
        Shell.Model?.Refresh();
        Sync();
    }

    /// <summary>Writes one setting for the list on screen.</summary>
    public static void Set(string field, JsonNode? value) => _ = SetAsync(field, value);

    public static async Task SetAsync(string field, JsonNode? value)
    {
        if (CurrentScope is not { } scope) return;
        var host = AppHost.Current;
        var mutation = ViewPreferences.Set(scope, field, value, host.UserId, host.Rows("saved_views").ToList(), host.Rows("view_preferences").ToList());
        if (mutation is not null) await TaskActions.Current.SendAsync([mutation]);
        Shell.Model?.RefreshList();
        Sync();
    }

    static void Reset() => _ = ResetAsync();

    /// <summary>Back to the defaults: list layout, no grouping, default order, completed hidden, every priority.</summary>
    public static async Task ResetAsync()
    {
        if (CurrentScope is not { } scope) return;
        var host = AppHost.Current;
        var defaults = new (string Field, JsonNode? Value)[] { ("layout", "list"), ("grouping", "none"), ("sort_by", "manual"), ("include_completed", false), ("priority_filter", 0) };
        // One by one: each write must see the row the previous one created.
        foreach (var (field, value) in defaults)
            if (ViewPreferences.Set(scope, field, value, host.UserId, host.Rows("saved_views").ToList(), host.Rows("view_preferences").ToList()) is { } m)
                await TaskActions.Current.SendAsync([m]);
        Shell.Model?.RefreshList();
        Sync();
    }
}
