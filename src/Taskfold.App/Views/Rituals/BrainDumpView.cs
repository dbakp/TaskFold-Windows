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
/// Brain Dump (Ctrl+Alt+B): a messy paragraph becomes a reviewed list of tasks. The text is split on this device with simple
/// rules (lines, bullets, numbers, semicolons, "and then"), every phrase is read by the ordinary Quick Add parser, and nothing
/// is saved until "Add N tasks", which is one undo group.
/// </summary>
public sealed class BrainDumpView : RitualView
{
    readonly string _project;
    string _text;
    List<BrainDumpReviewRow> _rows = new();
    bool _reviewing, _applied;
    int _omitted;
    string? _error;
    Button? _sort;

    public const string SampleText = "Call Anna tomorrow p1\n- Send the invoice to the Acme team friday\n- Book the dentist; buy flowers for mum\n3. Plan the offsite agenda and then email the venue\nWater the plants every monday\nPick up the parcel";

    /// <param name="initialText">Text to start with.</param>
    /// <param name="review">Sort straight away (previews and tests).</param>
    public BrainDumpView(string initialText = "", bool review = false, string project = "")
    {
        _project = project; _text = initialText;
        if (review) Sort();
        Start();
    }

    internal string Destination => RitualData.Project(_project)?.StrOr("name") ?? "Inbox";

    BrainDumpParsed Parsed(string text)
        => BrainDump.Parse(text, RitualData.Account, Quick, t => TaskPlanner.PlannedDay(t, RitualData.Zone), RitualData.TodayKey, _project, RitualData.Instant);

    BrainDumpEntry Quick(string text, JsonObject draft)
    {
        var context = RitualData.Actions.EntryContext(_project);
        context.Planning = true;
        var entry = new QuickEntry(text, RitualData.Instant, RitualData.Zone, null, context, draft);
        var task = entry.Applying(draft);
        if (entry.Title.Length > 0 || entry.Tokens.Count > 0) task["title"] = entry.Title;
        var slot = entry.Planning switch { PlanningSlot.Evening => BrainDumpSlot.Evening, PlanningSlot.Someday => BrainDumpSlot.Someday, _ => (BrainDumpSlot?)null };
        return new BrainDumpEntry(task, entry.Tokens.Select(t => new BrainDumpToken(t.Group, t.Label)).ToList(), entry.Warnings, slot);
    }

    string? InputProblem
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_text)) return null;
            try { BrainDump.Input(_text); return null; } catch (BrainDumpFailure e) { return e.Message; }
        }
    }

    void Sort()
    {
        _error = null;
        try
        {
            var split = BrainDump.Split(BrainDump.Input(_text));
            _rows = split.Phrases.Select(p => new BrainDumpReviewRow(p)).ToList();
            _omitted = split.Omitted;
            _reviewing = true;
        }
        catch (BrainDumpFailure e) { _error = e.Message; }
    }

    int Addable => BrainDumpReview.Items(_rows, Parsed).Count;

    protected override Control Build()
    {
        var header = Kit.Header("Brain dump", null, Close, "Cancel");
        var body = _reviewing ? Review() : Input();
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        if (_reviewing) footer.Children.Add(Kit.Link("Edit original text", () => { _reviewing = false; _rows = new(); _omitted = 0; Rebuild(); }));
        else footer.Children.Add(Kit.Btn("Dictate", () => ShowOver(new Voice.VoiceDraftView(_text, combined => _text = combined)), "quiet", Symbol.Mic));
        var primary = _reviewing
            ? Kit.Btn(BrainDump.Summary(Addable), Add, "primary", enabled: !_applied && Addable > 0)
            : Kit.Btn("Sort into tasks", () => { Sort(); Rebuild(); }, "primary", null, !string.IsNullOrWhiteSpace(_text) && InputProblem is null);
        Grid.SetColumn(primary, 2); footer.Children.Add(primary);
        _sort = _reviewing ? null : primary;
        return Kit.Frame(header, body, footer, 640);
    }

    Control Input()
    {
        var box = new TextBox { Text = _text, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MinHeight = 220, Watermark = "Speak or paste a messy paragraph…" };
        var counter = Kit.Text($"{_text.Length} of {BrainDump.MaximumInputCharacters}", "meta");
        var problem = Kit.Text(InputProblem ?? "", "meta").Ink("Danger");
        box.TextChanged += (_, _) =>
        {
            _text = box.Text ?? "";
            counter.Text = $"{_text.Length} of {BrainDump.MaximumInputCharacters}";
            counter.Ink(_text.Length > BrainDump.MaximumInputCharacters ? "Danger" : "TextSecondary");
            problem.Text = InputProblem ?? "";
            // The footer button was built for the text as it was; keep it in step while typing.
            if (_sort is not null) _sort.IsEnabled = !string.IsNullOrWhiteSpace(_text) && InputProblem is null;
        };
        counter.Ink("TextSecondary");
        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        foot.Children.Add(problem); Grid.SetColumn(counter, 1); foot.Children.Add(counter);
        var stack = Kit.Stack(14,
            Kit.Pill(Kit.Row(6, Kit.Icon(Symbol.LockClosed, 12, "TextSecondary"), Kit.Text("Sorted on this device", "chip").Ink("TextSecondary"))),
            Kit.Text("Paste or type a messy paragraph. It’s sorted into separate tasks on this device, and you review every one before anything is added.", "note"),
            box, foot);
        if (_error is not null) stack.Children.Add(Kit.Text(_error, "meta").Ink("Danger"));
        Avalonia.Threading.Dispatcher.UIThread.Post(() => box.Focus(), Avalonia.Threading.DispatcherPriority.Background);
        return stack;
    }

    Control Review()
    {
        var stack = Kit.Stack(14,
            Kit.Pill(Kit.Row(6, Kit.Icon(Symbol.LockClosed, 12, "TextSecondary"), Kit.Text("Sorted on this device", "chip").Ink("TextSecondary"))),
            Kit.Text("Edit a task, switch it off or move it. Dates, priorities and projects are read from each line the way Quick Add reads them.", "note"),
            Kit.Text($"{_rows.Count} proposed {(_rows.Count == 1 ? "task" : "tasks")} · adds to {Destination}", "sectionHeader"));
        for (var i = 0; i < _rows.Count; i++) stack.Children.Add(ReviewRow(_rows[i], i + 1));
        if (_omitted > 0) stack.Children.Add(Kit.Text($"{_omitted} more {(_omitted == 1 ? "item was" : "items were")} left out to keep the list to {BrainDump.MaximumTasks}.", "meta").Ink("TextSecondary"));
        if (_error is not null) stack.Children.Add(Kit.Text(_error, "meta").Ink("Danger"));
        return stack;
    }

    Control ReviewRow(BrainDumpReviewRow row, int position)
    {
        var item = Parsed(row.Text);
        var check = Kit.RoundCheck(row.Included, () => { row.Included = !row.Included; Rebuild(); });
        check.VerticalAlignment = VerticalAlignment.Top;
        var edit = new TextBox { Text = row.Text, AcceptsReturn = false, BorderThickness = new Thickness(0), Background = Avalonia.Media.Brushes.Transparent, Padding = new Thickness(4, 6), VerticalAlignment = VerticalAlignment.Top };
        if (!row.Included) edit.Opacity = 0.5;
        edit.TextChanged += (_, _) => row.Text = edit.Text ?? "";
        edit.LostFocus += (_, _) => Rebuild();
        edit.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Rebuild(); e.Handled = true; } };
        var menu = Kit.MenuButton(Kit.Icon(Symbol.MoreHorizontal, 16), new (string, Action, bool)[]
        {
            ("Move up", () => { BrainDumpReview.Move(row.Id, -1, _rows); Rebuild(); }, false),
            ("Move down", () => { BrainDumpReview.Move(row.Id, 1, _rows); Rebuild(); }, false),
            ("Remove", () => { _rows.Remove(row); Rebuild(); }, false),
        });
        menu.VerticalAlignment = VerticalAlignment.Top;
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        top.Children.Add(check); Grid.SetColumn(edit, 1); top.Children.Add(edit); Grid.SetColumn(menu, 2); top.Children.Add(menu);
        var stack = Kit.Stack(6, top);
        if (row.Included)
        {
            var chips = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(34, 0, 0, 0) };
            foreach (var chip in item.Chips) chips.Children.Add(ChipView(chip));
            if (!item.IsValid) { var warn = Kit.Text("Add a title", "chip").Ink("Danger"); warn.Margin = new Thickness(0, 4); chips.Children.Add(warn); }
            if (chips.Children.Count > 0) stack.Children.Add(chips);
            foreach (var warning in item.Warnings) { var w = Kit.Text(warning, "meta").Ink("TextSecondary"); w.Margin = new Thickness(34, 0, 0, 0); stack.Children.Add(w); }
        }
        else { var skip = Kit.Text("Won’t be added", "meta").Ink("TextSecondary"); skip.Margin = new Thickness(34, 0, 0, 0); stack.Children.Add(skip); }
        return Kit.Card(stack, 10, "Cell", 12);
    }

    static Control ChipView(BrainDumpChip chip)
    {
        var (symbol, ink, tint) = chip.Group switch
        {
            "priority" => (Symbol.Flag, "Crimson", "CrimsonTint"),
            "project_id" or "section_id" => (chip.Group == "project_id" ? Symbol.Folder : Symbol.Folder, "TextPrimary", "ChipFill"),
            "planning" => (Symbol.WeatherMoon, "TextPrimary", "ChipFill"),
            "labels" => (Symbol.Tag, "TextSecondary", "ChipFill"),
            "due_time" => (Symbol.Clock, "Accent", "AccentTint"),
            "recurrence" => (Symbol.ArrowRepeatAll, "Accent", "AccentTint"),
            "deadline_date" => (Symbol.Flag, "TextSecondary", "ChipFill"),
            "duration_minutes" => (Symbol.Hourglass, "TextSecondary", "ChipFill"),
            "assigned_to" => (Symbol.Person, "TextSecondary", "ChipFill"),
            "reminder_specs" => (Symbol.Alert, "TextSecondary", "ChipFill"),
            _ => (Symbol.Calendar, "Accent", "AccentTint"),
        };
        var pill = Kit.Pill(Kit.Row(5, Kit.Icon(symbol, 12, ink), Kit.Text(chip.Label, "chip").Ink(ink)), tint);
        pill.Margin = new Thickness(0, 0, 6, 4);
        return pill;
    }

    void Add()
    {
        if (_applied) return;
        var items = BrainDumpReview.Items(_rows, Parsed);
        if (items.Count == 0) return;
        _applied = true;
        Do(async () =>
        {
            var zone = RitualData.Zone;
            var rows = new List<(JsonObject Row, BrainDumpSlot? Slot)>();
            foreach (var line in items)
            {
                var row = line.Task.Clone();
                MutationCapture.FillTaskDefaults(row);
                foreach (var (k, v) in TaskPlanning.Fields(row.Clone(), null, zone)) row[k] = v?.DeepClone();
                rows.Add((row, line.Planning));
            }
            var edits = rows.Select(r => RowEdit.Insert(r.Row)).ToList();
            if (!await RitualData.RunAsync(edits, "Brain dump")) { _applied = false; _error = "Your tasks could not be saved. Try again."; return; }
            var slots = rows.Where(r => r.Slot is not null).Select(r => (r.Row, r.Slot!.Value)).ToList();
            if (slots.Count > 0)
            {
                var filing = BrainDump.Filing(slots, RitualData.Tasks, RitualData.Rows("view_orders"), (task, slot, tasks, state) =>
                    Planning.FilingNewTask(task, slot == BrainDumpSlot.Evening ? PlanningSlot.Evening : PlanningSlot.Someday, tasks, state, RitualData.Account, RitualData.TodayKey, zone).Select(e => e.ToMutation()));
                await RitualData.Actions.SendAsync(filing);
            }
            Toast(BrainDump.Summary(items.Count).Replace("Add", "Added"));
            Close();
        });
    }
}
