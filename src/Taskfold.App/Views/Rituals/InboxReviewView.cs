using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.Core;

namespace Taskfold.App.Views.Rituals;

/// <summary>
/// Review Inbox: one task at a time. Choose a home, schedule it, park it for Someday, finish it, delete it or keep it here.
/// Keys: P project, T today, M tomorrow, S someday, Space complete, Delete delete, Right keep. Decisions are undoable.
/// </summary>
public sealed class InboxReviewView : RitualView
{
    static readonly Guid Generation = Guid.NewGuid();
    InboxReviewRequest _request;
    readonly Dictionary<string, InboxReviewDecision> _decisions = new();
    readonly Dictionary<string, string> _kinds = new();
    string? _feedback;
    string? _lastId;
    bool _lastWrote;
    Button? _projectButton, _scheduleButton;

    public InboxReviewView(InboxReviewBatch batch = InboxReviewBatch.Five)
    {
        _request = Capture(batch, null);
        Start();
    }

    static InboxReviewRequest Capture(InboxReviewBatch batch, ISet<string>? excluding)
        => new(new WorkspaceBinding(RitualData.Account, Generation), RitualData.Tasks.Where(RitualData.Editable).ToList(), batch, excluding: excluding);

    List<JsonObject> Remaining => _request.Remaining(RitualData.Tasks, _decisions);
    JsonObject? Current => Remaining.FirstOrDefault();
    int InboxCount => RitualData.Tasks.Count(InboxReviewRequest.Eligible);
    int Reviewed => _request.Ids.Count(id => _decisions.ContainsKey(id));

    protected override Control Build()
    {
        var current = Current;
        var header = Kit.Header("Review inbox", null, Close, current is null ? "Done" : "Close");
        var body = Kit.Stack(18);
        if (current is not null)
        {
            body.Children.Add(Progress());
            body.Children.Add(Card(current));
            body.Children.Add(Actions(current));
        }
        else body.Children.Add(Summary());
        if (_feedback is not null) body.Children.Add(Kit.Note(_feedback));
        if (_lastId is not null && RitualData.Actions.CanUndo | !_lastWrote)
            body.Children.Add(Kit.Btn("Undo last decision", UndoLast, "quiet", Symbol.ArrowUndo));
        return Kit.Frame(header, body, null, 640);
    }

    Control Progress()
    {
        var settled = _request.Ids.Count - Remaining.Count;
        return Kit.Stack(8,
            Kit.Text($"{Reviewed} reviewed · {Remaining.Count} left", "sectionHeader"),
            Kit.Capsule((double)settled / Math.Max(1, _request.Ids.Count), false, 5),
            Kit.Note("Choose a home, finish it, or keep it here."));
    }

    Control Card(JsonObject task)
    {
        var title = Kit.Text(task.StrOr("title").Length == 0 ? "Untitled task" : task.StrOr("title"));
        title.FontSize = 20; title.FontWeight = Avalonia.Media.FontWeight.SemiBold;
        var stack = Kit.Stack(12, title);
        if (Row.Priority(task) < 4) stack.Children.Add(Line(Symbol.Flag, PriorityLabel.Long(Row.Priority(task)), "Crimson"));
        if (TaskPlanner.PlannedDay(task, RitualData.Zone) is { Length: > 0 } day)
        {
            var clock = task.StrOr("due_time");
            stack.Children.Add(Line(Symbol.Calendar, "Planned " + RitualData.ShortDay(day) + (clock.Length > 0 ? " · " + clock : "")));
        }
        if (task.StrOr("deadline_date") is { Length: > 0 } deadline) stack.Children.Add(Line(Symbol.Flag, "Deadline " + RitualData.ShortDay(deadline)));
        if (Row.DurationMinutes(task) is { } minutes) stack.Children.Add(Line(Symbol.Hourglass, $"{minutes} min estimate"));
        if (task.StrOr("description") is { Length: > 0 } note) { var t = Kit.Secondary(note); t.MaxLines = 8; t.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis; stack.Children.Add(t); }
        return Kit.Card(stack, 22, "Cell", 18);
    }

    static Control Line(Symbol icon, string text, string ink = "TextSecondary") => Kit.Row(8, Kit.Icon(icon, 14, ink), Kit.Text(text, "note").Ink(ink));

    Control Actions(JsonObject task)
    {
        var projects = Projects();
        var move = ActionButton("Move to project", Symbol.Folder, "P", true);
        move.IsEnabled = projects.Count > 0;
        move.Flyout = Menu(projects.Select(p => (p.StrOr("name"), (Action)(() => MoveTo(task, p)), false)));
        _projectButton = move;
        var schedule = ActionButton("Schedule", Symbol.Calendar, "T today · M tomorrow", false);
        var today = RitualData.Today;
        var saturday = today.AddDays((6 - (int)today.DayOfWeek + 7) % 7 is 0 ? 7 : (6 - (int)today.DayOfWeek + 7) % 7);
        var monday = today.AddDays((8 - (int)today.DayOfWeek) % 7 is 0 ? 7 : (8 - (int)today.DayOfWeek) % 7);
        schedule.Flyout = Menu(new (string, Action, bool)[]
        {
            ("Today", () => ScheduleTo(task, today), false), ("Tomorrow", () => ScheduleTo(task, today.AddDays(1)), false),
            ("This weekend · " + RitualData.ShortDay(Civil.Key(saturday)), () => ScheduleTo(task, saturday), false),
            ("Next week · " + RitualData.ShortDay(Civil.Key(monday)), () => ScheduleTo(task, monday), false),
        });
        _scheduleButton = schedule;
        var stack = Kit.Stack(8, move, schedule,
            ActionButton("Someday", Symbol.WeatherMoon, "S", false, RitualData.CanSomeday(task), () => Decide(task, InboxReviewDecision.Moved, "Moved to Someday", "someday", () => RitualData.ToSomeday([task]), true)),
            ActionButton("Complete", Symbol.CheckmarkCircle, "Space", false, true, () => Decide(task, InboxReviewDecision.Completed, $"Completed “{task.StrOr("title")}”", "completed", async () => { await RitualData.Actions.ToggleAsync(task); return true; }, true)),
            ActionButton("Delete", Symbol.Delete, "Del", false, true, () => Decide(task, InboxReviewDecision.Moved, "Deleted “" + task.StrOr("title") + "”", "deleted", () => RitualData.Actions.DeleteAsync([task]).ContinueWith(_ => true), true)),
            ActionButton("Keep in Inbox", Symbol.MailInbox, "→", false, true, () => Keep(task)),
            Kit.Link("Edit details", () => { Close(); Taskfold.App.Services.Shell.OpenTask?.Invoke(task.Id()); }));
        return stack;
    }

    Button ActionButton(string title, Symbol icon, string key, bool primary, bool enabled = true, Action? click = null)
    {
        var ink = primary ? "OnAccent" : "TextPrimary";
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var i = Kit.Icon(icon, 17, ink); i.Margin = new Thickness(0, 0, 10, 0);
        var t = Kit.Text(title).Ink(ink); t.VerticalAlignment = VerticalAlignment.Center; t.FontWeight = Avalonia.Media.FontWeight.Medium;
        var k = Kit.Text(key, "badge").Ink(ink); k.Opacity = 0.65; k.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(i); Grid.SetColumn(t, 1); grid.Children.Add(t); Grid.SetColumn(k, 2); grid.Children.Add(k);
        var b = new Button { Content = grid, IsEnabled = enabled, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 44, Padding = new Thickness(14, 8), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(0) };
        b.Dyn(Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, primary ? "AccentFill" : "ChipFill");
        if (click is not null) b.Click += (_, _) => click();
        return b;
    }

    static MenuFlyout Menu(IEnumerable<(string Title, Action Run, bool Checked)> items)
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var (title, run, _) in items)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => run();
            flyout.Items.Add(item);
        }
        return flyout;
    }

    static List<JsonObject> Projects()
    {
        var all = RitualData.Rows("projects").ToList();
        var archived = WeeklyReview.ArchivedIds(all);
        return OrganizationOrder.Sorted(all.Where(p => !archived.Contains(p.Id()) && p.IsNull("team_id"))).ToList();
    }

    // ---- Decisions ----

    JsonObject? Actionable(JsonObject shown)
    {
        var live = _request.Actionable(shown, RitualData.Tasks, RitualData.Account, Generation);
        if (live is null) { _feedback = "This task changed. Review its current contents before deciding."; Rebuild(); }
        return live;
    }

    void MoveTo(JsonObject shown, JsonObject project)
    {
        if (Actionable(shown) is not { } row) return;
        try
        {
            var edit = RowEdit.Patch(row, InboxReviewRequest.Move(row, project.Id()).Fields);
            Decide(shown, InboxReviewDecision.Moved, "Moved to " + project.StrOr("name"), "moved", () => RitualData.RunAsync([edit], "Move inbox task"), true);
        }
        catch (PlannerFailureException e) { _feedback = e.Message; Rebuild(); }
    }

    void ScheduleTo(JsonObject shown, DateOnly day)
        => Decide(shown, InboxReviewDecision.Moved, "Scheduled for " + RitualData.ShortDay(Civil.Key(day)), "scheduled", () => RitualData.ToDay([shown], day, "Scheduled for " + RitualData.ShortDay(Civil.Key(day))), true);

    void Keep(JsonObject shown)
    {
        if (Actionable(shown) is null) return;
        _decisions[shown.Id()] = InboxReviewDecision.Kept; _kinds[shown.Id()] = "kept"; _feedback = "Kept in Inbox"; _lastId = shown.Id(); _lastWrote = false;
        Rebuild();
    }

    void Decide(JsonObject shown, InboxReviewDecision decision, string message, string kind, Func<System.Threading.Tasks.Task<bool>> write, bool writes)
    {
        if (Actionable(shown) is null) return;
        Do(async () =>
        {
            if (!await write()) { _feedback = "Your decision could not be saved. Try again."; return; }
            _decisions[shown.Id()] = decision; _kinds[shown.Id()] = kind; _feedback = message; _lastId = shown.Id(); _lastWrote = writes;
        });
    }

    void UndoLast()
    {
        var id = _lastId; var wrote = _lastWrote;
        if (id is null) return;
        Do(async () =>
        {
            if (wrote) await RitualData.Actions.UndoAsync();
            _decisions.Remove(id); _kinds.Remove(id); _lastId = null; _feedback = "Decision undone";
        });
    }

    Control Summary()
    {
        var count = InboxCount;
        var stack = Kit.Stack(12,
            Kit.Icon(count == 0 ? Symbol.MailInbox : Symbol.CheckmarkCircle, 40, "Accent"),
            Kit.Text(count == 0 ? "Inbox is clear" : "Review finished", "emptyTitle"),
            Kit.Secondary(count == 0 ? "A little room for what comes next." : $"{count} open {(count == 1 ? "task remains" : "tasks remain")} in Inbox."));
        if (_kinds.Count > 0)
            stack.Children.Add(Kit.Text(string.Join(" · ", _kinds.Values.GroupBy(v => v).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}")), "note"));
        if (count > 0 && InboxReviewRequest.Candidates(RitualData.Tasks).Count > 0)
        {
            var more = InboxReviewRequest.Candidates(RitualData.Tasks).Any(t => !_decisions.ContainsKey(t.Id()));
            stack.Children.Add(Kit.Btn(more ? "Review more" : "Review again", () =>
            {
                _request = Capture(_request.Batch, more ? _decisions.Keys.ToHashSet() : null);
                if (!more) { _decisions.Clear(); _kinds.Clear(); }
                _lastId = null; _feedback = null; Rebuild();
            }, "primary", Symbol.MailInbox));
        }
        return Kit.Card(stack, 24);
    }

    protected override void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Source is TextBox || e.KeyModifiers != KeyModifiers.None || Current is not { } task) return;
        switch (e.Key)
        {
            case Key.P: _projectButton?.Flyout?.ShowAt(_projectButton); break;
            case Key.T: ScheduleTo(task, RitualData.Today); break;
            case Key.M: ScheduleTo(task, RitualData.Today.AddDays(1)); break;
            case Key.S when RitualData.CanSomeday(task): Decide(task, InboxReviewDecision.Moved, "Moved to Someday", "someday", () => RitualData.ToSomeday([task]), true); break;
            case Key.Space: Decide(task, InboxReviewDecision.Completed, $"Completed “{task.StrOr("title")}”", "completed", async () => { await RitualData.Actions.ToggleAsync(task); return true; }, true); break;
            case Key.Delete: Decide(task, InboxReviewDecision.Moved, "Deleted “" + task.StrOr("title") + "”", "deleted", () => RitualData.Actions.DeleteAsync([task]).ContinueWith(_ => true), true); break;
            case Key.Right or Key.K: Keep(task); break;
            default: return;
        }
        e.Handled = true;
    }
}
