using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>
/// The pieces of the local agent connection UI (Settings ▸ Agents): connection rows, the Connect and Edit sheets, the activity log and the
/// two questions Taskfold asks. Port of the Mac's AgentsSettings and AgentActivityView. Every builder takes the runtime it shows, so the
/// off-screen captures and self tests run the same code on a fixture runtime.
/// </summary>
public static class AgentViews
{
    static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Courier New");

    // ---- Small parts ----

    /// <summary>The first letter of the agent's name in a rounded square.</summary>
    public static Control Monogram(string name, bool muted = false, double size = 28)
    {
        var letter = (name.Trim().Length > 0 ? char.ToUpperInvariant(name.Trim()[0]) : 'A').ToString();
        var text = new TextBlock { Text = letter, FontWeight = FontWeight.SemiBold, FontSize = size * 0.46, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        text.Res(TextBlock.ForegroundProperty, muted ? "TextTertiary" : "TextSecondary");
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.27), Child = text, VerticalAlignment = VerticalAlignment.Center }.Res(Border.BackgroundProperty, "ChipFill");
    }

    static Control Pills(AgentConnection connection)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var scope in connection.OrderedScopes) row.Children.Add(Ui.Pill(AgentLabels.Pill(scope)));
        return row;
    }

    /// <summary>A pill that toggles. On uses the accent, off the chip fill.</summary>
    static Control Chip(string text, bool on, Action<bool> changed, bool enabled = true)
    {
        var label = new TextBlock { Text = text, FontSize = 11.5 };
        var chip = new Border { CornerRadius = new CornerRadius(20), Padding = new Thickness(10, 3), Child = label, Margin = new Thickness(0, 0, 6, 6), Cursor = new Cursor(StandardCursorType.Hand), Opacity = enabled ? 1 : 0.5 };
        void Paint()
        {
            chip.Res(Border.BackgroundProperty, on ? "AccentFill" : "ChipFill");
            label.Res(TextBlock.ForegroundProperty, on ? "OnAccent" : "TextPrimary");
        }
        Paint();
        if (enabled) chip.PointerPressed += (_, _) => { on = !on; Paint(); changed(on); };
        return chip;
    }

    static Control Label(string text) => Ui.Text(text, "sectionHeader");

    static string ProjectName(AgentRuntime runtime, string id)
        => id == AgentProjectLimit.InboxId ? "Inbox" : runtime.Workspace?.Find("projects", id) is { } p && p.StrOr("name").Length > 0 ? p.StrOr("name") : "a project";

    // ---- Connection row ----

    /// <summary>One connection: name, what it may do, when it was used, and Edit or Resume.</summary>
    public static Control ConnectionRow(AgentRuntime runtime, AgentConnection connection, Action edit)
    {
        var waiting = !runtime.PairedIds.Contains(connection.Id) && connection.LastUsedAt is null;
        var name = Ui.Text(connection.DisplayName, null, wrap: false);
        name.FontWeight = FontWeight.Medium; name.TextTrimming = TextTrimming.CharacterEllipsis;
        if (connection.Paused) name.Res(TextBlock.ForegroundProperty, "TextSecondary");
        var detail = new StackPanel { Spacing = 4 };
        detail.Children.Add(name);
        if (connection.Paused) detail.Children.Add(Ui.Note(AgentLabels.PausedText(connection, runtime.Now())));
        else if (waiting) detail.Children.Add(Ui.Note("Waiting for its first connection"));
        else
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            line.Children.Add(Pills(connection));
            var summary = Ui.Note(AgentLabels.Summary(connection, id => runtime.Workspace?.Find("projects", id) is { } p ? p.StrOr("name") : null));
            summary.TextWrapping = TextWrapping.NoWrap; summary.TextTrimming = TextTrimming.CharacterEllipsis; summary.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(summary);
            detail.Children.Add(line);
        }
        var trailing = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right };
        if (connection.Paused) trailing.Children.Add(Ui.Action("Resume", () => runtime.Resume(connection.Id)));
        else
        {
            var used = Ui.Note(AgentUseText.LastUsed(connection.LastUsedAt, runtime.Now(), TimeZoneInfo.Local));
            used.HorizontalAlignment = HorizontalAlignment.Right;
            trailing.Children.Add(used);
            trailing.Children.Add(Ui.Action("Edit…", edit));
        }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12, Margin = new Thickness(14, 10) };
        grid.Children.Add(Monogram(connection.DisplayName, connection.Paused));
        Grid.SetColumn(detail, 1); grid.Children.Add(detail);
        Grid.SetColumn(trailing, 2); grid.Children.Add(trailing);
        return grid;
    }

    // ---- "It can" and "In" ----

    static readonly (AutomationScope Scope, string Title, string? Help)[] ScopeRows =
    [
        (AutomationScope.Read, "Read tasks", "Titles, dates, projects, labels"), (AutomationScope.Create, "Add tasks", null),
        (AutomationScope.Update, "Change details and dates", null), (AutomationScope.Complete, "Complete and reopen", null),
    ];

    static Control Toggle(string title, string? help, bool on, Action<bool> changed, bool enabled = true)
    {
        var text = new StackPanel { Spacing = 0 };
        text.Children.Add(Ui.Text(title, null, wrap: false));
        if (help is not null) text.Children.Add(Ui.Note(help));
        var box = new CheckBox { IsChecked = on, Content = text, IsEnabled = enabled };
        box.IsCheckedChanged += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    /// <summary>"It can" (what it may do) and "In" (which projects). Delete is shown off and disabled: a choice nobody gets.</summary>
    public static Control Permissions(AgentRuntime runtime, AgentDraft draft, bool showsShared, Action changed)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), RowSpacing = 6, ColumnSpacing = 16 };
        var rows = Enumerable.Range(0, showsShared ? 3 : 2).Select(_ => new RowDefinition(GridLength.Auto)).Append(new RowDefinition(GridLength.Auto)).ToArray();
        foreach (var r in rows) grid.RowDefinitions.Add(r);
        void Place(Control c, int row, int column) { Grid.SetRow(c, row); Grid.SetColumn(c, column); grid.Children.Add(c); }
        for (var i = 0; i < ScopeRows.Length; i++)
        {
            var (scope, title, help) = ScopeRows[i];
            Place(Toggle(title, help, draft.Scopes.Contains(scope), on => { if (on) draft.Scopes.Add(scope); else draft.Scopes.Remove(scope); }), i / 2, i % 2);
        }
        Place(Toggle("Delete", "Not available to agents", false, _ => { }, enabled: false), 2, 0);
        Place(Toggle("Include notes", null, draft.IncludeNotes, on => draft.IncludeNotes = on), 2, 1);
        if (showsShared)
            Place(Toggle("Include shared projects", "Other people write the tasks in them", draft.IncludeShared, on => { draft.IncludeShared = on; changed(); }), 3, 0);

        var chips = new WrapPanel();
        chips.Children.Add(Chip("Inbox", draft.Projects.Contains(AgentProjectLimit.InboxId), on => Set(draft, AgentProjectLimit.InboxId, on)));
        foreach (var project in runtime.Workspace is { } ws ? AgentProjectPicks.Projects(ws) : [])
        {
            var id = project.Id();
            chips.Children.Add(Chip(project.StrOr("name"), draft.Projects.Contains(id), on => Set(draft, id, on)));
        }
        var shared = Ui.Note(draft.IncludeShared ? "Shared projects included" : "Shared projects excluded");
        shared.VerticalAlignment = VerticalAlignment.Center; shared.Margin = new Thickness(4, 0, 0, 6);
        chips.Children.Add(shared);

        return new StackPanel { Spacing = 8, Children = { Label("It can"), grid, Label("In"), chips } };
    }

    static void Set(AgentDraft draft, string id, bool on) { if (on) draft.Projects.Add(id); else draft.Projects.Remove(id); }

    // ---- Sheets ----

    static Control SnippetBox(string text)
    {
        var block = new SelectableTextBlock { Text = text, FontFamily = Mono, FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        block.Res(TextBlock.ForegroundProperty, "TextPrimary");
        return new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8), Child = block }.Res(Border.BackgroundProperty, "ChipFill");
    }

    static Control Buttons(params Control[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    /// <summary>
    /// "Connect an agent": the kind, what it may do, the line to copy and the pairing code. Copy or Done registers the code, so the helper's
    /// first request finds a connection to pair. <paramref name="copy"/> puts text on the clipboard.
    /// </summary>
    public static Control ConnectSheet(AgentRuntime runtime, string code, string helperPath, Action<string> copy, Action close, AgentKind kind = AgentKind.ClaudeDesktop)
    {
        var candidates = runtime.Workspace is { } ws ? AgentProjectPicks.Candidates(ws) : [AgentProjectLimit.InboxId];
        var draft = new AgentDraft(candidates, kind);
        var registered = false;
        var holder = new StackPanel { Spacing = 0 };
        void Register()
        {
            runtime.Upsert(draft.ToConnection(code, runtime.Connection(code), candidates, runtime.Now()));
            registered = true;
        }
        void Render()
        {
            holder.Children.Clear();
            var heading = Ui.Text("Connect an agent", "inspectorTitle");
            var kinds = Ui.Segmented(AgentKinds.All.Select(k => (k.Title(), k.Wire())).ToList(), draft.Kind.Wire(), v => { draft.ChangeKind(AgentKinds.Parse(v)); Render(); }, 110);
            var snippet = AgentSnippet.Text(draft.Kind, code, helperPath);
            var hint = AgentSnippet.Hint(draft.Kind);
            var note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11.5 };
            note.Res(TextBlock.ForegroundProperty, "TextSecondary");
            note.Inlines!.Add(new Run("The first time it connects, Taskfold asks you to match the code "));
            note.Inlines.Add(new Run(code) { FontWeight = FontWeight.Bold });
            note.Inlines.Add(new Run(". The code alone can’t be used from another PC or another Windows account."));
            var cancel = Ui.Action("Cancel", () => { if (registered) runtime.DiscardUnpaired(code); close(); });
            var copyButton = Ui.Action("Copy", () => { Register(); copy(snippet); });
            var done = Ui.Action("Done", () => { Register(); close(); }, "primary");
            holder.Children.Add(heading);
            holder.Children.Add(Gap(kinds, 12));
            holder.Children.Add(Gap(Permissions(runtime, draft, false, () => { }), 14));
            holder.Children.Add(Gap(Label(AgentSnippet.Heading(draft.Kind)), 14));
            holder.Children.Add(Gap(SnippetBox(snippet), 8));
            if (hint is not null) holder.Children.Add(Gap(Ui.Note(hint), 6));
            holder.Children.Add(Gap(note, 8));
            holder.Children.Add(Gap(Buttons(cancel, copyButton, done), 16));
        }
        Render();
        return new Border { Padding = new Thickness(20), Child = holder };
    }

    static Control Gap(Control control, double top) { control.Margin = new Thickness(0, top, 0, 0); return control; }

    /// <summary>"Edit connection": name, what it may do, Pause or Resume, and Remove.</summary>
    public static Control EditSheet(AgentRuntime runtime, AgentConnection connection, Action close, Func<AgentConnection, System.Threading.Tasks.Task<bool>> confirmRemove)
    {
        var candidates = runtime.Workspace is { } ws ? AgentProjectPicks.Candidates(ws) : [AgentProjectLimit.InboxId];
        var live = runtime.Connection(connection.Id) ?? connection;
        var draft = new AgentDraft(live, candidates);
        var holder = new StackPanel { Spacing = 0 };
        void Save() => runtime.Upsert(draft.ToConnection(connection.Id, runtime.Connection(connection.Id) ?? connection, candidates, runtime.Now()));
        void Render()
        {
            holder.Children.Clear();
            var title = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(Ui.Text("Edit connection", "inspectorTitle"));
            title.Children.Add(Ui.Note($"Code {connection.Id} · {AgentUseText.LastUsed(live.LastUsedAt, runtime.Now(), TimeZoneInfo.Local)}"));
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { Monogram(draft.Name, size: 32), title } };
            var name = new TextBox { Text = draft.Name, PlaceholderText = "Name", MaxLength = 80 };
            name.TextChanged += (_, _) => draft.Name = name.Text ?? "";
            var remove = Ui.Action("Remove…", async () =>
            {
                if (await confirmRemove(live)) { runtime.Remove(connection.Id); close(); }
            });
            remove.Res(TemplatedControl.ForegroundProperty, "Danger");
            var pause = live.Paused ? Ui.Action("Resume", () => { runtime.Resume(connection.Id); close(); }) : Ui.Action("Pause", () => { runtime.Pause(connection.Id); close(); });
            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { remove, pause } };
            var right = Buttons(Ui.Action("Cancel", close), Ui.Action("Done", () => { Save(); close(); }, "primary"));
            right.HorizontalAlignment = HorizontalAlignment.Right;
            var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 16, 0, 0) };
            buttons.Children.Add(left); Grid.SetColumn(right, 1); buttons.Children.Add(right);
            holder.Children.Add(head);
            holder.Children.Add(Gap(name, 12));
            holder.Children.Add(Gap(Permissions(runtime, draft, true, Render), 14));
            holder.Children.Add(buttons);
        }
        Render();
        return new Border { Padding = new Thickness(20), Child = holder };
    }

    /// <summary>The text under the Remove confirmation.</summary>
    public const string RemoveMessage = "It stops working at once, and the secret Taskfold kept for it on this PC is deleted. Tasks it added stay.";

    // ---- Activity log ----

    /// <summary>The Agent Activity window's content: what agents did, by session, with Undo. Rebuilds itself when the log changes.</summary>
    public static Control ActivityView(AgentRuntime runtime, Action<string>? say = null)
    {
        string? filter = null;
        var host = new Border();
        var zone = TimeZoneInfo.Local;

        List<(string Id, string Name)> Agents()
        {
            var seen = new HashSet<string>(); var result = new List<(string, string)>();
            foreach (var entry in Enumerable.Reverse(runtime.Log.Entries))
                if (seen.Add(entry.ConnectionId)) result.Add((entry.ConnectionId, runtime.Connection(entry.ConnectionId)?.DisplayName ?? entry.ConnectionName));
            return result;
        }

        void Build()
        {
            var agents = Agents();
            var items = new List<(string Label, string Value)> { ("All agents", "") };
            items.AddRange(agents.Select(a => (a.Name, a.Id)));
            var combo = Ui.Combo(items, filter ?? "", v => { filter = v.Length == 0 ? null : v; Build(); }, 160);
            var title = Ui.Text("Agent Activity", "sectionHeader");
            var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(16, 8) };
            head.Children.Add(title); title.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(combo, 1); head.Children.Add(combo);

            var sessions = runtime.Log.Sessions().Where(s => filter is null || s.ConnectionId == filter).ToList();
            var body = new StackPanel { Spacing = 12, Margin = new Thickness(16, 12) };
            if (sessions.Count == 0)
            {
                var empty = new StackPanel { Spacing = 6, Margin = new Thickness(24, 60), HorizontalAlignment = HorizontalAlignment.Center };
                var heading = Ui.Text("No agent activity yet", "emptyTitle"); heading.HorizontalAlignment = HorizontalAlignment.Center;
                var detail = Ui.Text($"What agents read and change appears here for {runtime.Settings.RetentionDays} days. It stays on this PC.", "secondary");
                detail.TextAlignment = TextAlignment.Center;
                empty.Children.Add(heading); empty.Children.Add(detail);
                body.Children.Add(empty);
            }
            foreach (var session in sessions) body.Children.Add(SessionCard(runtime, session, zone, Build, say));
            var separator = new Border { Height = 1 }.Res(Border.BackgroundProperty, "Separator");
            var stack = new DockPanel();
            DockPanel.SetDock(head, Dock.Top); DockPanel.SetDock(separator, Dock.Top);
            stack.Children.Add(head); stack.Children.Add(separator);
            stack.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            host.Child = stack;
        }
        Build();
        host.AttachedToVisualTree += (_, _) => runtime.Changed += OnChanged;
        host.DetachedFromVisualTree += (_, _) => runtime.Changed -= OnChanged;
        void OnChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(Build);
        return host;
    }

    static Control SessionCard(AgentRuntime runtime, AgentSession session, TimeZoneInfo zone, Action rebuild, Action<string>? say)
    {
        var name = runtime.Connection(session.ConnectionId)?.DisplayName ?? session.ConnectionName;
        var undoable = session.Changes.Any(e => runtime.UndoPlan(e).IsAvailable);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 8, Margin = new Thickness(12, 6), MinHeight = 24 };
        header.Children.Add(Monogram(name, size: 22));
        var who = Ui.Text(name, null, wrap: false); who.FontWeight = FontWeight.SemiBold; who.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(who, 1); header.Children.Add(who);
        var span = Ui.Note(AgentSessionText.Span(session, runtime.Now(), zone)); span.VerticalAlignment = VerticalAlignment.Center; span.TextWrapping = TextWrapping.NoWrap;
        Grid.SetColumn(span, 2); header.Children.Add(span);
        if (session.ChangeCount > 0)
        {
            var undoAll = Ui.Action("Undo All", async () =>
            {
                var (undone, kept) = await runtime.UndoAllAsync(session.Id);
                if (kept > 0) say?.Invoke($"Undid {undone}. {kept} changed since and stayed as they are.");
                rebuild();
            }, enabled: undoable);
            Grid.SetColumn(undoAll, 3); header.Children.Add(undoAll);
        }
        var card = new StackPanel();
        card.Children.Add(new Border { Child = header }.Res(Border.BackgroundProperty, "ChipFill"));
        foreach (var entry in session.Changes) card.Children.Add(EntryRow(runtime, entry, zone, rebuild, say));
        if (session.ReadSummaries.Count > 0)
        {
            var more = session.ReadSummaries.Count - 1;
            var firstRead = session.Entries.First(e => e.Kind == AgentActivityKind.Read);
            var text = session.ReadSummaries[0] + (more > 0 ? $" · and {more} more {(more == 1 ? "read" : "reads")}" : "");
            card.Children.Add(LogLine(TimeText(firstRead.Time, zone), "◌", Ui.Note(text), null, secondary: true));
        }
        return new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, BorderThickness = new Thickness(1), Child = card }
            .Res(Border.BackgroundProperty, "Surface").Res(Border.BorderBrushProperty, "Separator");
    }

    static string TimeText(DateTimeOffset time, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(time, zone).ToString("t", CultureInfo.CurrentCulture);

    static Control LogLine(string time, string glyph, Control sentence, Control? trailing, bool secondary = false)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,16,*,Auto"), ColumnSpacing = 8, Margin = new Thickness(12, 7), MinHeight = 22 };
        var t = Ui.Text(time, secondary ? "note" : "secondary", wrap: false); t.VerticalAlignment = VerticalAlignment.Center;
        var g = Ui.Text(glyph, "secondary", wrap: false); g.VerticalAlignment = VerticalAlignment.Center; g.HorizontalAlignment = HorizontalAlignment.Center;
        sentence.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(t); Grid.SetColumn(g, 1); grid.Children.Add(g); Grid.SetColumn(sentence, 2); grid.Children.Add(sentence);
        if (trailing is not null) { trailing.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(trailing, 3); grid.Children.Add(trailing); }
        return new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = grid }.Res(Border.BorderBrushProperty, "Separator");
    }

    static Control EntryRow(AgentRuntime runtime, AgentActivityEntry entry, TimeZoneInfo zone, Action rebuild, Action<string>? say)
    {
        var today = Civil.Today(runtime.Now(), zone);
        var line = AgentActivityLine.Make(entry, id => runtime.Workspace?.Find("projects", id) is { } p ? p.StrOr("name") : "a project", today);
        var sentence = new TextBlock { TextWrapping = TextWrapping.Wrap };
        sentence.Res(TextBlock.ForegroundProperty, "TextPrimary");
        foreach (var (text, isTitle) in line.Pieces) sentence.Inlines!.Add(new Run(text) { FontWeight = isTitle ? FontWeight.Medium : FontWeight.Normal });
        var plan = runtime.UndoPlan(entry);
        Control? trailing = plan.State switch
        {
            AgentUndoState.Available => Ui.Action("Undo", async () =>
            {
                var result = await runtime.UndoAsync(entry.Id);
                if (!result.Undone) say?.Invoke(result.Message);
                rebuild();
            }),
            AgentUndoState.ChangedSince => Ui.Note("Changed since"),
            AgentUndoState.TaskGone => Ui.Note("Task gone"),
            AgentUndoState.AlreadyUndone => Ui.Note("Undone"),
            _ => null,
        };
        return LogLine(TimeText(entry.Time, zone), line.Glyph, sentence, trailing);
    }

    // ---- "Added by" in the task details ----

    /// <summary>Changes when what <see cref="AddedByLine"/> would show changes, so a details view knows when to rebuild its footer.</summary>
    public static string AddedByKey(AgentRuntime? runtime, string taskId)
        => runtime?.AddedBy(taskId) is { } added ? added.Entry.Id.ToString("N") + runtime.UndoPlan(added.Entry).State : "";

    /// <summary>"Added by Claude · 10:41 · Undo", or null when no agent added the task (or it was undone).</summary>
    public static Control? AddedByLine(AgentRuntime? runtime, string taskId, Action? undone = null)
    {
        if (runtime?.AddedBy(taskId) is not { } added) return null;
        var available = runtime.UndoPlan(added.Entry).IsAvailable;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = FluentIcons.Common.Symbol.PlugConnected, FontSize = 12 }.Res(TemplatedControl.ForegroundProperty, "TextSecondary"));
        var text = Ui.Text(AgentLabels.AddedBy(added.Name, added.Entry.Time, TimeZoneInfo.Local) + (available ? " ·" : ""), "meta", wrap: false);
        text.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(text);
        if (available)
        {
            var undo = new Button { Content = "Undo", Padding = new Thickness(2, 0) };
            undo.Classes.Add("link");
            undo.Click += async (_, _) => { if ((await runtime.UndoAsync(added.Entry.Id)).Undone) undone?.Invoke(); };
            row.Children.Add(undo);
        }
        return row;
    }

    // ---- The two questions ----

    /// <summary>The body of a question window. Don’t Allow is the default button, and Escape means no.</summary>
    public static Control PromptView(AgentPromptContent content, Action<bool> answer)
    {
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        stack.Children.Add(Ui.Text(content.Title, "inspectorTitle"));
        stack.Children.Add(Ui.Text(content.Message, "secondary"));
        if (content.Code is { } code)
        {
            var badge = new TextBlock { Text = code, FontFamily = Mono, FontSize = 26, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
            badge.Res(TextBlock.ForegroundProperty, "TextPrimary");
            var caption = Ui.Note("Check that this is the code shown in Settings ▸ Agents."); caption.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 10), Child = new StackPanel { Spacing = 4, Children = { badge, caption } } }.Res(Border.BackgroundProperty, "ChipFill"));
        }
        var deny = Ui.Action(content.DenyTitle, () => answer(false), "primary");
        deny.IsDefault = true;
        var allow = Ui.Action(content.AllowTitle, () => answer(true));
        stack.Children.Add(Buttons(allow, deny));
        return stack;
    }
}
