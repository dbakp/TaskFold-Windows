using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentIcons.Common;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Models;

/// <summary>State of the main window: where we are, what the sidebar and the list show.</summary>
public sealed partial class ShellModel : ObservableObject
{
    readonly AppHost _host;

    public ObservableCollection<SidebarRow> Sidebar { get; } = new();
    public ObservableCollection<ListRow> Rows { get; } = new();

    [ObservableProperty] ShellSection _section = ShellSection.Of(TaskScope.Today);
    [ObservableProperty] string _title = "Today";
    [ObservableProperty] string _subtitle = "";
    [ObservableProperty] string _searchText = "";
    [ObservableProperty] bool _showHero;
    [ObservableProperty] bool _isListSection = true;
    [ObservableProperty] string _accountLine = "";
    [ObservableProperty] string _syncLine = "";
    [ObservableProperty] bool _syncIssue;
    [ObservableProperty] bool _isLocal;
    /// <summary>The signed-in person's display name, email and photo url (empty on this PC).</summary>
    [ObservableProperty] string _accountName = "";
    [ObservableProperty] string _accountEmail = "";
    [ObservableProperty] string _avatarUrl = "";
    [ObservableProperty] IBrush? _titlePebble;

    /// <summary>Raised after rows were rebuilt, so the view can restore selection.</summary>
    public event Action? Rebuilt;
    /// <summary>Raised just before the rows are replaced (the view notes where the focus was).</summary>
    public event Action? Rebuilding;

    /// <summary>Why the saved filter on screen cannot be evaluated (null when it can, or when no saved filter is shown). Printing and exporting refuse while it is set.</summary>
    public string? FilterError { get; private set; }

    /// <summary>While tasks are dragged, empty groups (an empty This Evening, a day with nothing on it) stay in the list as drop targets.</summary>
    public bool ShowEmptyGroups { get; set; }

    /// <summary>The sidebar is the compact icon rail (set by the view, which owns the width rules).</summary>
    public bool SidebarRail { get; private set; }
    public void SetSidebarRail(bool rail) { SidebarRail = rail; foreach (var row in Sidebar) row.InRail = rail; }

    public HashSet<string> CollapsedHeaders { get; } = new();

    // ---- Review Someday ----

    /// <summary>Seconds since 1970 of the last review or snooze; kept on this device, never synced (the Mac's mac.somedayLastReview).</summary>
    public const string SomedayLastReviewKey = "somedayLastReview";
    /// <summary>"Review" was pressed: Someday lists only the ideas that waited more than a month, until "Done reviewing" or leaving the list.</summary>
    public bool SomedayReviewing { get; private set; }

    Planning.ReviewPrompt? SomedayReview(IReadOnlyList<JsonObject> ideas)
    {
        var seconds = _host.Settings.Has(SomedayLastReviewKey) ? _host.Settings.Double(SomedayLastReviewKey, 0) : 0;
        DateTimeOffset? last = seconds > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : null;
        return Planning.Review(ideas, DateTimeOffset.Now, last, _host.Zone);
    }

    /// <summary>"Review": narrows the list to the stale ideas.</summary>
    public void StartSomedayReview() { SomedayReviewing = true; RefreshList(); }

    /// <summary>"Not now" and "Done reviewing": remember the moment so the card stays away for a week.</summary>
    public void SnoozeSomedayReview()
    {
        _host.Settings.Set(SomedayLastReviewKey, (double)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        SomedayReviewing = false;
        RefreshList();
    }

    // ---- Collapsed groups of the list (sections, days, This Evening) ----

    /// <summary>The device-local setting: one "&lt;list&gt;|&lt;group&gt;" entry per line, like the Mac's mac.collapsedProjectSections.</summary>
    public const string CollapsedGroupsKey = "list.collapsedGroups";
    readonly HashSet<string> _collapsedGroups = new(StringComparer.Ordinal);

    /// <summary>The key of the list on screen: a scope's preference key (today, project:id, label:id, view:id…) or the section's name (someday, assigned).</summary>
    public string ListKey => Section.Kind == SectionKind.Scope && Section.Scope is { } s ? s.PreferenceKey : Section.Kind.ToString().ToLowerInvariant();

    /// <summary>Whether a group is folded in the list on screen. Overdue is the synced <c>overdue_collapsed</c> view preference of the list; every other group is this device's.</summary>
    public bool IsGroupCollapsed(string groupId, bool overdue)
        => overdue && Section.Kind == SectionKind.Scope ? View.OverdueCollapsed : _collapsedGroups.Contains(ListKey + "|" + groupId);

    /// <summary>Folds or unfolds a group of the list on screen and rebuilds the list.</summary>
    public void ToggleGroup(HeaderRow header)
    {
        if (header.IsOverdue && Section.Kind == SectionKind.Scope)
        {
            // Stored per list in view_preferences, so it follows the account to the Mac; the list rebuilds once the write is in.
            _ = Views.ViewOptions.ViewOptionCommands.SetAsync("overdue_collapsed", !View.OverdueCollapsed);
            return;
        }
        var key = ListKey + "|" + header.Id;
        if (!_collapsedGroups.Remove(key)) _collapsedGroups.Add(key);
        _host.Settings.Set(CollapsedGroupsKey, string.Join('\n', _collapsedGroups.Order(StringComparer.Ordinal)));
        RefreshList();
    }
    public HashSet<string> ExpandedTasks { get; } = new();
    public ViewPreferences.Settings View { get; private set; } = new("list", "list", "none", "manual", false, 0, false);

    public ShellModel(AppHost host)
    {
        _host = host;
        foreach (var key in new[] { "sidebar.projectsExpanded", "sidebar.filtersExpanded", "sidebar.labelsExpanded", "sidebar.browseExpanded", "sidebar.favoritesExpanded" })
            if (host.Settings.Has(key) && !host.Settings.Bool(key, true)) CollapsedHeaders.Add(key);
        foreach (var entry in host.Settings.String(CollapsedGroupsKey).Split('\n', StringSplitOptions.RemoveEmptyEntries)) _collapsedGroups.Add(entry);
        // An explicit "Start view" wins over the last section (every navigation saves the section, so it would otherwise never apply).
        var chosen = host.Settings.Has(AppSettings.DefaultView) ? ShellSection.FromKey(host.Settings.String(AppSettings.DefaultView)) : null;
        var start = chosen ?? ShellSection.FromKey(host.Settings.String(AppSettings.Section)) ?? ShellSection.Of(TaskScope.Today);
        _section = start;
        // Settings ▸ Appearance ▸ Density changes the row padding of the list on screen.
        host.Settings.Changed += key => { if (key == AppSettings.Density && IsListSection) RefreshList(); };
    }

    // What one rebuild of the list shares between its rows (set at the top of RefreshList).
    readonly TaskNotePreviewReadCache _notes = new();
    readonly NotePreviewContext _noteContext = new("taskfold", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    TaskDependencies.DependencyIndex _deps = TaskDependencies.DependencyIndex.Empty;
    Lazy<TaskTree> _tree = new(() => new TaskTree(new List<JsonObject>()));
    ILookup<string, JsonObject> _kids = Array.Empty<JsonObject>().ToLookup(t => "");
    bool _compact;

    public AppHost Host => _host;
    public TaskScope? Scope => Section.Kind == SectionKind.Scope ? Section.Scope : null;
    public string Today => Wire.Day(_host.Today);

    partial void OnSearchTextChanged(string value) => RefreshList();

    public void Navigate(ShellSection section)
    {
        if (section == Section) return;
        Section = section;
        SomedayReviewing = false;
        _host.Settings.Set(AppSettings.Section, section.Key);
        SearchText = "";
        Refresh();
    }

    public void ToggleHeader(SidebarRow header)
    {
        if (!CollapsedHeaders.Remove(header.HeaderKey)) CollapsedHeaders.Add(header.HeaderKey);
        _host.Settings.Set(header.HeaderKey, !CollapsedHeaders.Contains(header.HeaderKey));
        RefreshSidebar();
    }

    // ---- Source ----

    public ListSource Source()
    {
        var snapshot = _host.Snapshot;
        var source = new ListSource
        {
            Tasks = CompletionLinger.Overlay(snapshot.RowsOf("tasks")), Projects = snapshot.RowsOf("projects").ToList(),
            Sections = snapshot.RowsOf("sections").ToList(), Labels = snapshot.RowsOf("labels").ToList(),
            SavedViews = snapshot.RowsOf("saved_views").ToList(), ViewOrders = snapshot.RowsOf("view_orders").ToList(),
            UserId = _host.UserId,
        };
        // Today and Upcoming leave out work waiting on an open task unless the viewer chose to show it (the Mac's dependencyIndex.blocked).
        var dependencies = snapshot.RowsOf("task_dependencies").ToList();
        if (dependencies.Count > 0) source.BlockedIds = new TaskDependencies.DependencyIndex(source.Tasks, dependencies).Blocked;
        return source;
    }

    /// <summary>Settings key of the device-local "Show blocked tasks" choice (Today and Upcoming only; the Mac's showBlockedTasks.*), else null.</summary>
    public static string? ShowBlockedKey(TaskScope scope) => scope.Kind switch { TaskScopeKind.Today => "showBlockedTasks.today", TaskScopeKind.Upcoming => "showBlockedTasks.upcoming", _ => null };

    bool ShowsBlocked(TaskScope scope) => ShowBlockedKey(scope) is { } key && _host.Settings.Bool(key, false);

    public ListQuery Query(TaskScope scope) => new()
    {
        Scope = scope, Text = SearchText.Trim(), IncludeCompleted = View.IncludeCompleted || scope.Kind == TaskScopeKind.Completed,
        Priority = View.PriorityFilter, Sort = View.SortBy, Today = Today, TimeZone = _host.ZoneId, Now = DateTimeOffset.Now,
        ShowBlocked = ShowsBlocked(scope),
    };

    static bool Dark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
    static IBrush Brush(BrandPair pair) => new SolidColorBrush(CheckRing.ToColor(pair.Value(Dark)));
    public static IBrush ProjectBrush(JsonObject? project) => Brush(project is null ? ProjectPalette.Inbox.Pair : ProjectPalette.Hue(project.Str("color"), project.Id()).Pair);

    // ---- Refresh ----

    public void Refresh()
    {
        RefreshSidebar();
        RefreshList();
        RefreshAccount();
    }

    public void RefreshAccount()
    {
        IsLocal = _host.Mode == AccountMode.Local;
        AccountLine = _host.Mode switch
        {
            AccountMode.Local => "On this PC",
            AccountMode.Cloud => _host.Email ?? "Signed in",
            _ => "",
        };
        var cloud = _host.Mode == AccountMode.Cloud;
        var profile = cloud ? _host.Find("profiles", _host.UserId) ?? _host.Rows("profiles").FirstOrDefault() : null;
        AccountName = profile?.StrOr("display_name").Trim() ?? "";
        AccountEmail = cloud ? _host.Email ?? "" : "";
        AvatarUrl = profile?.StrOr("avatar_url") ?? "";
        var s = _host.SyncState;
        SyncIssue = _host.Mode == AccountMode.Cloud && s.Status is SyncStatus.Error or SyncStatus.Offline;
        SyncLine = _host.Mode != AccountMode.Cloud ? "Tasks are saved only on this PC" : s.Status switch
        {
            SyncStatus.Syncing => "Syncing…",
            SyncStatus.Offline => s.PendingCount > 0 ? $"Offline · {s.PendingCount} waiting" : "Offline",
            SyncStatus.Error => s.Message ?? "Sync problem",
            _ => s.PendingCount > 0 ? $"{s.PendingCount} waiting to sync" : s.LastSynced is { } t ? "Synced " + TimeFormat.Short(t) : "Up to date",
        };
    }

    /// <summary>"2 of 6" on the starter project's row while it is unfinished; empty for every other project.</summary>
    string StarterPill(JsonObject project)
    {
        if (!project.Id().Equals(Taskfold.Core.Onboarding.ProjectId(_host.UserId), StringComparison.OrdinalIgnoreCase)) return "";
        var progress = Taskfold.Core.Onboarding.ProgressOf(_host.Rows("tasks"), _host.UserId);
        return progress.Finished ? "" : $"{progress.Count} of {progress.Total}";
    }

    public void RefreshSidebar()
    {
        var source = Source();
        var counts = TaskLists.Sidebar(source, Query(TaskScope.All));
        var rows = new List<SidebarRow>();

        SidebarRow Item(string title, Symbol? symbol, ShellSection section, int count = 0, int overdue = 0, IBrush? pebble = null, double indent = 0, string record = "", string group = "", string pill = "") => new()
        {
            Kind = SidebarRowKind.Item, Title = title, Symbol = symbol, Section = section, Pebble = pebble, Indent = indent, RecordId = record, Group = group,
            Pill = pill, Count = count > 0 && pill.Length == 0 ? count.ToString(CultureInfo.CurrentCulture) : "", Overdue = overdue > 0 && pill.Length == 0 ? overdue.ToString(CultureInfo.CurrentCulture) : "",
            CountTip = overdue > 0 && count > 0 ? $"{overdue} overdue, {Math.Max(0, count - overdue)} today" : "",
            IsSelected = section == Section,
        };
        bool Header(string title, string key, bool canAdd = false)
        {
            var open = !CollapsedHeaders.Contains(key);
            rows.Add(new SidebarRow { Kind = SidebarRowKind.Header, Title = title, HeaderKey = key, IsExpanded = open, CanAdd = canAdd });
            return open;
        }

        rows.Add(Item("Inbox", Symbol.MailInbox, ShellSection.Of(TaskScope.Inbox), counts.Inbox));
        rows.Add(Item("Today", Symbol.WeatherSunny, ShellSection.Of(TaskScope.Today), counts.TodayRemaining, counts.TodayOverdue));
        rows.Add(Item("Upcoming", Symbol.CalendarAgenda, ShellSection.Of(TaskScope.Upcoming)));
        rows.Add(Item("Calendar", Symbol.Calendar, new ShellSection(SectionKind.Calendar)));
        rows.Add(Item("Someday", Symbol.WeatherMoon, new ShellSection(SectionKind.Someday)));
        rows.Add(Item("Habits", Symbol.ArrowSync, new ShellSection(SectionKind.Habits)));

        var archived = ProjectOrganization.ArchivedIds(source.Projects);
        var favorites = Favorites.Scopes(Favorites.Sorted(_host.Rows("favorites")));
        if (favorites.Count > 0 && Header("Favorites", "sidebar.favoritesExpanded"))
            foreach (var scope in favorites)
            {
                // An archived project (or one under an archived parent) leaves the sidebar, favorite or not.
                if (scope.Kind == TaskScopeKind.Project && (archived.Contains(scope.Id) || source.Projects.FirstOrDefault(p => p.Id() == scope.Id)?.Bool("is_archived") == true)) continue;
                var (title, symbol, pebble) = Describe(scope, source);
                if (title is null) continue;
                rows.Add(Item(title, symbol, ShellSection.Of(scope), pebble: pebble, record: scope.PreferenceKey, group: "favorites"));
            }

        var projects = OrganizationOrder.Sorted(source.Projects.Where(p => !archived.Contains(p.Id()) && !p.Bool("is_archived")));
        if (Header("Projects", "sidebar.projectsExpanded", canAdd: true))
        {
            var byParent = projects.ToLookup(p => p.Str("parent_id") ?? "");
            var known = projects.Select(p => p.Id()).ToHashSet();
            void Add(JsonObject p, int depth)
            {
                rows.Add(Item(p.StrOr("name"), null, ShellSection.Of(TaskScope.Project(p.Id())), counts.Project(p.Id()), pebble: ProjectBrush(p), indent: depth * 12, record: p.Id(), group: "projects", pill: StarterPill(p)));
                if (depth < 6) foreach (var child in byParent[p.Id()]) Add(child, depth + 1);
            }
            foreach (var p in projects.Where(p => p.Str("parent_id") is not { } parent || !known.Contains(parent))) Add(p, 0);
        }

        var saved = OrganizationOrder.Sorted(source.SavedViews);
        if (saved.Count > 0 && Header("Filters", "sidebar.filtersExpanded"))
            foreach (var v in saved)
                rows.Add(Item(v.StrOr("name"), Symbol.Filter, ShellSection.Of(TaskScope.Saved(v.Id())), record: v.Id(), group: "filters"));

        if (source.Labels.Count > 0 && Header("Labels", "sidebar.labelsExpanded"))
            foreach (var l in source.Labels.OrderBy(l => l.StrOr("name"), StringComparer.CurrentCultureIgnoreCase))
                rows.Add(Item(l.StrOr("name"), Symbol.NumberSymbol, ShellSection.Of(TaskScope.Label(l.Id())), counts.Label(l.Id()), record: l.Id()));

        if (Header("Browse", "sidebar.browseExpanded"))
        {
            rows.Add(Item("All tasks", Symbol.MailInboxAll, ShellSection.Of(TaskScope.All), counts.Total));
            if (counts.Assigned > 0) rows.Add(Item("Assigned to me", Symbol.Person, new ShellSection(SectionKind.Assigned), counts.Assigned));
            if (MentionState.Unread > 0 || Section.Kind == SectionKind.Mentions) rows.Add(Item("Mentions", Symbol.Mention, new ShellSection(SectionKind.Mentions), MentionState.Unread));
            rows.Add(Item("Completed", Symbol.CheckmarkCircle, ShellSection.Of(TaskScope.Completed)));
        }

        Sidebar.Clear();
        foreach (var row in rows) { row.InRail = SidebarRail; Sidebar.Add(row); }
    }

    (string? Title, Symbol? Symbol, IBrush? Pebble) Describe(TaskScope scope, ListSource source) => scope.Kind switch
    {
        TaskScopeKind.Project => source.Projects.FirstOrDefault(p => p.Id() == scope.Id) is { } p ? (p.StrOr("name"), null, ProjectBrush(p)) : (null, null, null),
        TaskScopeKind.Label => source.Labels.FirstOrDefault(l => l.Id() == scope.Id) is { } l ? (l.StrOr("name"), Symbol.NumberSymbol, null) : (null, null, null),
        TaskScopeKind.Saved => source.SavedViews.FirstOrDefault(v => v.Id() == scope.Id) is { } v ? (v.StrOr("name"), Symbol.Filter, null) : (null, null, null),
        TaskScopeKind.Today => ("Today", Symbol.WeatherSunny, null), TaskScopeKind.Inbox => ("Inbox", Symbol.MailInbox, null),
        TaskScopeKind.Upcoming => ("Upcoming", Symbol.CalendarAgenda, null), TaskScopeKind.All => ("All tasks", Symbol.MailInboxAll, null),
        _ => ("Completed", Symbol.CheckmarkCircle, null),
    };

    public void RefreshList()
    {
        IsListSection = Section.Kind is SectionKind.Scope or SectionKind.Assigned or SectionKind.Someday;
        if (!IsListSection) { Rows.Clear(); Title = Section.Kind.ToString(); TitlePebble = null; ShowHero = false; Rebuilt?.Invoke(); return; }

        var source = Source();
        var scope = Scope ?? TaskScope.All;
        View = ViewPreferences.Read(scope, source.SavedViews, _host.Rows("view_preferences"));
        var query = Query(scope);
        var today = _host.Today;
        List<ListSection> sections;
        ReviewRow? somedayCard = null;
        TitlePebble = null;
        ShowHero = false;
        Subtitle = "";
        FilterError = null;

        if (Section.Kind == SectionKind.Assigned)
        {
            Title = "Assigned to me";
            sections = [new ListSection("assigned", "", TaskLists.AssignedToMe(source, query))];
        }
        else if (Section.Kind == SectionKind.Someday)
        {
            Title = "Someday";
            var listed = TaskLists.SomedayListed(source.ViewOrders, source.UserId);
            var ideas = TaskLists.BaseOrder(source.Tasks).Where(t => listed.Contains(t.Id()) && !t.Bool("completed")).ToList();
            Subtitle = ideas.Count == 1 ? "1 idea" : $"{ideas.Count} ideas";
            // The weekly "Review Someday" card; while reviewing, only the ideas that have waited more than a month show.
            var prompt = SomedayReview(ideas);
            if (prompt is null) SomedayReviewing = false;
            else if (SomedayReviewing) { var stale = prompt.StaleIds.ToHashSet(StringComparer.OrdinalIgnoreCase); ideas = ideas.Where(t => stale.Contains(t.Id())).ToList(); }
            somedayCard = prompt is null ? null : new ReviewRow { Message = SomedayReviewing ? "Schedule what’s ready, delete what isn’t. Nothing is urgent." : prompt.Message + " A quick look can keep the list light.", Reviewing = SomedayReviewing };
            sections = [new ListSection("someday", "", ideas)];
        }
        else switch (scope.Kind)
        {
            case TaskScopeKind.Today:
                Title = "Today"; ShowHero = SearchText.Length == 0;
                Subtitle = DateTime.Now.ToString("dddd, d MMMM", CultureInfo.CurrentCulture);
                sections = TaskLists.Today(source, query, EveningIds(source));
                break;
            case TaskScopeKind.Upcoming:
                Title = "Upcoming";
                sections = TaskLists.Upcoming(source, query, today);
                break;
            case TaskScopeKind.Completed:
                Title = "Completed";
                sections = TaskLists.CompletedByDay(source, query);
                break;
            case TaskScopeKind.Project:
                var project = source.Projects.FirstOrDefault(p => p.Id() == scope.Id);
                Title = project?.StrOr("name") ?? "Project";
                TitlePebble = ProjectBrush(project);
                Subtitle = project?.Str("description") ?? "";
                sections = TaskLists.Project(source, query, scope.Id);
                break;
            case TaskScopeKind.Label:
                var label = source.Labels.FirstOrDefault(l => l.Id() == scope.Id);
                Title = "#" + (label?.StrOr("name") ?? "label");
                query.LabelName = label?.StrOr("name") ?? "";
                sections = TaskLists.Label(source, query, scope.Id);
                break;
            case TaskScopeKind.Saved:
                var view = source.SavedViews.FirstOrDefault(v => v.Id() == scope.Id);
                Title = view?.StrOr("name") ?? "Filter";
                FilterError = TaskLists.FilterError(source, scope.Id);
                if (FilterError is not null) { sections = []; break; }
                try { sections = TaskLists.SavedFilter(source, query, scope.Id, View.Grouping); }
                catch (Exception e) { sections = []; FilterError = e.Message; }
                break;
            case TaskScopeKind.Inbox:
                Title = "Inbox";
                sections = [new ListSection("inbox", "", TaskLists.Inbox(source, query))];
                break;
            default:
                Title = "All tasks";
                sections = TaskLists.Flat(source, query);
                break;
        }

        var rows = new List<ListRow>();
        var projects = source.Projects.ToDictionary(p => p.Id(), p => p);
        var labels = source.Labels.ToDictionary(l => l.Id(), l => l.StrOr("name"));
        var children = source.Tasks.Where(t => t.Str("parent_id") is not null).ToLookup(t => t.Str("parent_id")!.ToLowerInvariant());
        var showProject = scope.Kind != TaskScopeKind.Project || Section.Kind != SectionKind.Scope;
        var first = true;
        var total = 0;
        if (somedayCard is not null) rows.Add(somedayCard);
        // Upcoming days each get a "+"; the Overdue group (its id is no day) and searches do not.
        var showsDayAdd = scope.Kind == TaskScopeKind.Upcoming && Section.Kind == SectionKind.Scope && SearchText.Trim().Length == 0;
        _compact = _host.Settings.String(AppSettings.Density, "roomy") == "compact";
        _deps = new TaskDependencies.DependencyIndex(source.Tasks, _host.Rows("task_dependencies").ToList());
        _tree = new Lazy<TaskTree>(() => new TaskTree(source.Tasks));
        _kids = children;
        var (quietSkip, quietLine) = showsDayAdd && !ShowEmptyGroups ? QuietRuns(sections, today) : ([], new Dictionary<string, string>());
        var hours = showsDayAdd ? Views.Daily.DailyServices.Hours(_host) : null;

        foreach (var section in sections)
        {
            var visible = section.Tasks;
            if (quietSkip.Contains(section.Id))
            {
                if (quietLine.TryGetValue(section.Id, out var line)) { rows.Add(new HeaderRow { Id = "quiet:" + section.Id, IsQuiet = true, QuietText = line, IsFirst = false }); first = false; }
                continue;
            }
            if (section.Title.Length > 0)
            {
                var emptyDay = showsDayAdd && Wire.ParseDay(section.Id) is not null;
                if (visible.Count == 0 && scope.Kind is not TaskScopeKind.Project && !emptyDay && !(ShowEmptyGroups && DropKey(section.Id).Length > 0 && section.Id != "Overdue")) continue;
                var overdue = section.Id == "overdue" || section.Title == "Overdue";
                var title = HeaderTitle(section.Title, today);
                var sectionId = scope.Kind == TaskScopeKind.Project && section.Id is not ("" or "none") ? section.Id : null;
                var day = Wire.ParseDay(section.Id);
                var load = showsDayAdd && day is { } loadDay ? DayLoadOf(loadDay, title, source, hours) : null;
                var header = new HeaderRow
                {
                    Title = load is { DayOff: true } ? title + " · Day off" : title,
                    RingSegments = load?.Segments, RingCapacity = load?.Capacity ?? 0, FigureLead = load?.Lead ?? "", FigureRest = load?.Rest ?? "", FigureAlert = load?.Alert ?? false,
                    DayOff = load?.DayOff ?? false, AutomationName = load?.Label ?? "",
                    Id = section.Id, Count = visible.Count == 0 && emptyDay ? "" : TaskKindRules.ListCountLabel(section.Counted ?? visible), IsOverdue = overdue, IsFirst = first,
                    Day = day is not null ? section.Id : null,
                    ShowsAdd = (showsDayAdd && day is not null) || (sectionId is not null && SearchText.Trim().Length == 0),
                    AddLabel = sectionId is not null ? "Add task to " + title : DayAddLabel.Make(section.Id, today),
                    SectionId = sectionId, IsProjectSection = sectionId is not null && Section.Kind == SectionKind.Scope,
                    DropKey = DropKey(section.Id),
                    IsCollapsed = IsGroupCollapsed(section.Id, overdue),
                    ShowsReschedule = overdue && scope.Kind is TaskScopeKind.Today or TaskScopeKind.Upcoming && Section.Kind == SectionKind.Scope && visible.Any(CanReschedule),
                };
                rows.Add(header);
                first = false;
                if (header.IsCollapsed) continue;
            }
            var inSection = visible.Select(t => t.Id()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var task in visible)
            {
                if (task.Str("parent_id") is { } parentId && inSection.Contains(parentId)) continue;
                total++;
                AddTask(rows, task, 0, section.Id, projects, labels, children, showProject, today, scope);
            }
            first = false;
        }

        if (total == 0)
        {
            rows.RemoveAll(r => r is HeaderRow && scope.Kind != TaskScopeKind.Project);
            var searching = SearchText.Trim().Length > 0;
            if (FilterError is { } failure && scope.Kind == TaskScopeKind.Saved)
            {
                // The Mac's "Filter unavailable" screen: the reason, a reassurance, and a way to edit the filter. Nothing else is offered.
                rows.Clear();
                rows.Add(new EmptyRow
                {
                    Title = "Filter unavailable", Detail = failure, IsError = true,
                    Note = "Your saved filter is preserved. Its results cannot be shown in this version of Taskfold.",
                    Primary = _host.Find("saved_views", scope.Id) is null ? "" : "Edit filter…", PrimaryEditsFilter = true,
                });
                Rebuilding?.Invoke();
                Rows.Clear();
                foreach (var errorRow in rows) Rows.Add(errorRow);
                Rebuilt?.Invoke();
                return;
            }
            var (emptyTitle, detail) = searching ? ("No matches", "Nothing in this list matches your search.") : Section.Kind == SectionKind.Someday ? ("Someday is empty", "Park ideas here until they’re ready.") : scope.Kind switch
            {
                TaskScopeKind.Today when DayPlan.CompletedCount(_host.Rows("tasks"), today, _host.Zone) > 0 => ("All done for today", "Nothing is left on today's list."),
                TaskScopeKind.Today => ("Nothing planned for today", "Add a task, or pull one in from your Inbox."),
                TaskScopeKind.Inbox => ("Inbox zero", "New tasks without a project land here."),
                TaskScopeKind.Upcoming => ("Nothing ahead", "Tasks with a date in the next two weeks appear here."),
                TaskScopeKind.Completed => ("Nothing completed yet", "Finished tasks appear here."),
                TaskScopeKind.Saved => ("No matching tasks", "No task fits this filter right now."),
                TaskScopeKind.Label => ("No tasks with this label", "Add the label to a task and it shows up here."),
                _ => ("No tasks", "Add one with Ctrl+N."),
            };
            var canAdd = !searching && Section.Kind != SectionKind.Assigned && scope.Kind is not (TaskScopeKind.Completed or TaskScopeKind.Saved);
            var plansAhead = !searching && Section.Kind == SectionKind.Scope && scope.Kind == TaskScopeKind.Today && emptyTitle == "All done for today";
            rows.Add(new EmptyRow
            {
                Title = emptyTitle, Detail = detail,
                Primary = plansAhead ? "Plan tomorrow" : canAdd ? (Section.Kind == SectionKind.Someday ? "Add an idea" : "Add task") : "", PrimaryTomorrow = plansAhead,
                Secondary = plansAhead ? "Add task" : "",
            });
        }
        // An empty list already offers "Add task" in its own block; the trailing line would say it twice.
        if (scope.Kind != TaskScopeKind.Completed && Section.Kind is SectionKind.Scope or SectionKind.Someday && SearchText.Trim().Length == 0 && !(rows.LastOrDefault() is EmptyRow { HasPrimary: true })) rows.Add(new AddRow { Text = Section.Kind == SectionKind.Someday ? "Add an idea for someday" : "New task" });

        Rebuilding?.Invoke();
        Rows.Clear();
        foreach (var row in rows) Rows.Add(row);
        Rebuilt?.Invoke();
    }

    IReadOnlyList<string> EveningIds(ListSource source)
        => source.ViewOrders.FirstOrDefault(r => r.Id() == TaskLists.EveningKey + ":" + Today)?.Strings("ids") ?? new List<string>();

    void AddTask(List<ListRow> rows, JsonObject task, int depth, string header, Dictionary<string, JsonObject> projects, Dictionary<string, string> labels,
        ILookup<string, JsonObject> children, bool showProject, DateOnly today, TaskScope scope)
    {
        var kids = children[task.Id().ToLowerInvariant()].OrderBy(c => c.Double("child_order") ?? double.MaxValue).ThenBy(c => c.StrOr("created_at"), StringComparer.Ordinal).ThenBy(c => c.Id().ToLowerInvariant(), StringComparer.Ordinal).ToList();
        var open = kids.Where(k => !k.Bool("completed")).ToList();
        var expanded = ExpandedTasks.Contains(task.Id());
        projects.TryGetValue(task.Str("project_id") ?? "", out var project);
        var due = Wire.ParseDay(task.Str("due_date"));
        var lingering = CompletionLinger.IsLingering(task.Id());   // just completed: still here, checked, until the linger ends
        var completed = task.Bool("completed") || lingering;
        var (dueText, tone) = due is { } d ? DescribeDue(d, today, scope) : ("", 0);
        var time = Wire.ParseTime(task.Str("due_time"));
        var minutes = task.Int("duration_minutes");
        var role = due is { } roleDay ? RowDates.Role(roleDay, today) : DueRole.Later;
        var ind = TaskIndicators.Of(task, _deps);
        rows.Add(new TaskLine
        {
            Record = lingering ? _host.Find("tasks", task.Id()) ?? task : task, Title = task.StrOr("title"), Note = NoteOf(task), Priority = Math.Clamp(task.Int("priority", 4) == 0 ? 4 : task.Int("priority", 4), 1, 4),
            Completed = completed, IsHeading = task.Bool("is_heading"), Pebble = project is not null ? ProjectBrush(project) : null,
            ProjectName = showProject && depth == 0 && project is not null ? project.StrOr("name") : "",
            Assignee = AssigneeOf(task, project), AddedBy = Platform.AgentServer.RowMark(task.Id()),
            Labels = string.Join("  ", task.Strings("labels").Select(id => labels.TryGetValue(id, out var name) ? "#" + name : null).Where(n => n is not null)),
            Due = completed ? "" : dueText,
            DueBrush = Res(RoleKey(role)),
            DueOverdue = !completed && tone == 1, Role = completed ? DueRole.Later : role,
            CommentCount = ind.CommentCount, AttachmentCount = ind.AttachmentCount,
            BlockedTip = ind.BlockedTip, BlockedIsWaiting = ind.BlockedIsWaiting,
            ParentLine = ParentLineOf(task, depth, scope), Compact = _compact,
            Time = time is { } t ? TimeFormat.Short(t) : "",
            Estimate = minutes > 0 ? FormatMinutes(minutes) : "",
            Progress = kids.Count > 0 ? $"{kids.Count - open.Count}/{kids.Count}" : "",
            Deadline = !completed && Wire.ParseDay(task.Str("deadline_date")) is { } dl ? "Due " + ShortDay(dl, today) : "",
            IsRecurring = ind.IsRecurring, HasReminder = ind.HasReminder,
            HasChildren = kids.Count > 0, Depth = depth, HeaderId = header, IsExpanded = expanded, OrderKey = OrderKey(header), DropKey = DropKey(header),
        });
        if (expanded && depth < 10)
            foreach (var kid in View.IncludeCompleted ? kids : open)
                AddTask(rows, kid, depth + 1, header, projects, labels, children, false, today, scope);
    }

    /// <summary>The note's one-line preview, read as plain text (no markup characters) through the shared preview cache.</summary>
    string NoteOf(JsonObject task)
    {
        var raw = task.StrOr("description");
        return raw.Length == 0 ? "" : FirstLine(_notes.Read(raw, task.Id(), false, _noteContext));
    }

    /// <summary>"↳ Parent" under a subtask shown outside its parent; searches, labels, filters and All tasks show the whole trail. Project and Inbox lists nest their subtasks, so they need none.</summary>
    string ParentLineOf(JsonObject task, int depth, TaskScope scope)
    {
        if (depth > 0 || task.Str("parent_id") is null) return "";
        var inScope = Section.Kind == SectionKind.Scope;
        if (inScope && scope.Kind is TaskScopeKind.Project or TaskScopeKind.Inbox) return "";
        var trail = _tree.Value.Breadcrumb(task.Id());
        if (trail.Count == 0) return "";
        var flat = SearchText.Trim().Length > 0 || (inScope && scope.Kind is TaskScopeKind.Label or TaskScopeKind.Saved or TaskScopeKind.All or TaskScopeKind.Completed);
        static string Name(JsonObject t) => t.StrOr("title").Trim() is { Length: > 0 } s ? s : "Untitled task";
        return "↳ " + (flat ? string.Join(" › ", trail.Select(Name)) : Name(trail[^1]));
    }

    /// <summary>Whether Smart reschedule may move this overdue task (open, a real task, and the signed-in person's own).</summary>
    bool CanReschedule(JsonObject task)
        => Planning.Eligible(task) && (task.StrOr("user_id").Length == 0 || string.Equals(task.StrOr("user_id"), _host.UserId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Upcoming: which empty days fold into a "quiet" line. <c>Skip</c> holds every day of a run (the first also holds the line to draw);
    /// today is never folded.
    /// </summary>
    (HashSet<string> Skip, Dictionary<string, string> Line) QuietRuns(List<ListSection> sections, DateOnly today)
    {
        var skip = new HashSet<string>(); var lines = new Dictionary<string, string>();
        var days = sections.Where(s => Wire.ParseDay(s.Id) is not null).Select(s => (s.Id, s.Tasks.Count == 0)).ToList();
        foreach (var item in UpcomingDayRuns.Collapse(days, new HashSet<string> { Wire.Day(today) }))
        {
            if (item is not UpcomingDayRuns.Quiet quiet) continue;
            foreach (var (id, _) in days) if (string.CompareOrdinal(id, quiet.First) >= 0 && string.CompareOrdinal(id, quiet.Last) <= 0) skip.Add(id);
            lines[quiet.First] = RowDates.QuietLine(Wire.ParseDay(quiet.First)!.Value, Wire.ParseDay(quiet.Last)!.Value);
        }
        return (skip, lines);
    }

    sealed record DayLoad(IReadOnlyList<Taskfold.App.Controls.RingSegment>? Segments, double Capacity, string Lead, string Rest, bool Alert, bool DayOff, string Label);

    /// <summary>The planned time of an Upcoming day: the small ring, "3h of 6h", "Day off", and the header's accessible name.</summary>
    DayLoad DayLoadOf(DateOnly day, string title, ListSource source, WorkingHours? hours)
    {
        var ring = DayPlan.Ring(day, source.Tasks, CalendarServices.Hub.PlannerEventsOn(day, _host.Zone), hours, _host.Zone);
        var off = DayPlan.IsDayOff(ring, hours);
        var figure = off ? new DayFigure("", false, "") : DayPlan.DayFigure(ring, hours);
        var segments = ring.Segments.Count == 0 ? null : Views.Daily.DailyServices.Segments(_host, ring);
        return new DayLoad(segments, ring.HasWorkingHours ? ring.FreeMinutes : 0, figure.Lead, figure.Rest.TrimStart(), figure.LeadIsAlert, off, DayPlan.DayRingLabel(ring, title, hours));
    }

    /// <summary>The assignee shown on a row of a shared project.</summary>
    string AssigneeOf(JsonObject task, JsonObject? project)
    {
        var person = task.StrOr("assigned_to");
        if (person.Length == 0 || project is null || !MemberDirectory.IsShared(project, _host.Snapshot, _host.UserId)) return "";
        return string.Equals(person, _host.UserId, StringComparison.OrdinalIgnoreCase) ? "You" : MemberDirectory.NameOf(project.Id(), person, _host) ?? ProjectCollaboration.UnknownAssignee;
    }

    /// <summary>The view_orders key a section's hand order is stored under (mirrors TaskLists); empty unless the list is sorted by hand.</summary>
    string OrderKey(string sectionId) => View.SortBy != "manual" || sectionId == TaskLists.EveningKey ? "" : DropKey(sectionId);

    /// <summary>
    /// The key of the list a section stands for in drag and drop, whatever the sort: a planner day, "overdue:…", a project section
    /// ("group:…"), a filter group, the scope itself, or "planning:evening". Empty where nothing can be dropped (Completed, Someday, Assigned).
    /// </summary>
    public string DropKey(string sectionId)
    {
        if (Section.Kind != SectionKind.Scope || Scope is not { } scope) return "";
        if (sectionId == TaskLists.EveningKey) return scope.Kind == TaskScopeKind.Today ? TaskLists.EveningKey : "";
        return scope.Kind switch
        {
            TaskScopeKind.Today or TaskScopeKind.Upcoming => sectionId == "Overdue" ? "overdue:" + scope.PreferenceKey : sectionId,
            TaskScopeKind.Project => TaskScope.GroupOrderKey(scope.Id, sectionId == "none" ? null : sectionId),
            TaskScopeKind.Saved or TaskScopeKind.Label when sectionId is not ("all" or "") => "scope:" + scope.PreferenceKey + ":group:" + sectionId,
            TaskScopeKind.Completed => "",
            _ => scope.ScopeOrderKey,
        };
    }

    static string HeaderTitle(string title, DateOnly today)
    {
        if (Wire.ParseDay(title) is not { } day) return title;
        var delta = day.DayNumber - today.DayNumber;
        var date = DayFormat.WeekdayDayMonth(day);
        return delta switch { 0 => "Today", 1 => "Tomorrow, " + DayFormat.DayMonth(day), _ => date };
    }

    static IBrush? Res(string key) => Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) ? value as IBrush : null;

    static string FirstLine(string text)
    {
        var line = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    public static string FormatMinutes(int minutes) => TimeFormat.Duration(minutes);

    public static string ShortDay(DateOnly day, DateOnly today)
    {
        var delta = day.DayNumber - today.DayNumber;
        if (delta == 0) return "Today";
        if (delta == 1) return "Tomorrow";
        if (delta == -1) return "Yesterday";
        if (delta is > 1 and < 7) return day.ToString("dddd", CultureInfo.CurrentCulture);
        return day.Year == today.Year ? DayFormat.DayMonth(day) : day.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    /// <summary>A date as a row (or a card) words it: a day already gone as "3 Dec", anything else by its nearness ("Tomorrow", "Friday", "12 Dec").</summary>
    internal static string DueWording(DateOnly day, DateOnly today)
        => day < today ? (day.Year == today.Year ? day.ToString("d MMM", CultureInfo.CurrentCulture) : day.ToString("d MMM yyyy", CultureInfo.CurrentCulture)) : ShortDay(day, today);

    /// <summary>The theme brush key of a date role (the colour of a row's date).</summary>
    internal static string RoleKey(DueRole role) => role switch { DueRole.Overdue => "DateOverdue", DueRole.Today => "DateToday", DueRole.Tomorrow => "DateTomorrow", DueRole.ThisWeek => "DateThisWeek", _ => "DateLater" };

    // ---- What a card shows beyond the row's own columns (read from the same rebuild the list uses) ----

    /// <summary>The indicators of a task (repeats, reminder, blocked, comments, attachments).</summary>
    internal TaskIndicators IndicatorsOf(JsonObject task) => TaskIndicators.Of(task, _deps);

    /// <summary>"↳ Parent" for a card whose parent is not in its column; empty for a task without one.</summary>
    internal string CardParentLine(JsonObject task)
    {
        if (task.Str("parent_id") is null) return "";
        var trail = _tree.Value.Breadcrumb(task.Id());
        if (trail.Count == 0) return "";
        var parent = trail[^1].StrOr("title").Trim();
        return "↳ " + (parent.Length > 0 ? parent : "Untitled task");
    }

    /// <summary>The first line of the note, as a row shows it.</summary>
    internal string CardNote(JsonObject task) => NoteOf(task);

    /// <summary>"1/3": the subtasks done over all of them; empty without subtasks.</summary>
    internal string SubtaskProgress(JsonObject task)
    {
        var kids = _kids[task.Id().ToLowerInvariant()].ToList();
        return kids.Count == 0 ? "" : $"{kids.Count(k => k.Bool("completed"))}/{kids.Count}";
    }

    static (string Text, int Tone) DescribeDue(DateOnly day, DateOnly today, TaskScope scope)
    {
        if (day < today) return (DueWording(day, today), 1);
        if (scope.Kind is TaskScopeKind.Today or TaskScopeKind.Upcoming) return ("", 0);
        return (ShortDay(day, today), 0);
    }
}
