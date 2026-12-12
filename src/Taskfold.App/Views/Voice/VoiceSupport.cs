using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;

namespace Taskfold.App.Views.Voice;

/// <summary>What the voice screens share: reading a spoken phrase with Quick Add, and saving the reviewed tasks.</summary>
static class VoiceSupport
{
    /// <summary>The workspace dictation is bound to (this app has one open workspace at a time).</summary>
    public static BrainDumpWorkspace Workspace => new(RitualData.Account, Guid.Empty);

    /// <summary>One phrase as Quick Add reads it, with planning words on. Nothing is written.</summary>
    public static BrainDumpParsed Parse(string text, string project)
        => BrainDump.Parse(text, RitualData.Account, Quick(project), t => TaskPlanner.PlannedDay(t, RitualData.Zone), RitualData.TodayKey, project, RitualData.Instant);

    static BrainDumpQuickEntry Quick(string project) => (text, draft) =>
    {
        var context = RitualData.Actions.EntryContext(project);
        context.Planning = true;
        var entry = new QuickEntry(text, RitualData.Instant, RitualData.Zone, null, context, draft);
        var task = entry.Applying(draft);
        if (entry.Title.Length > 0 || entry.Tokens.Count > 0) task["title"] = entry.Title;
        var slot = entry.Planning switch { PlanningSlot.Evening => BrainDumpSlot.Evening, PlanningSlot.Someday => BrainDumpSlot.Someday, _ => (BrainDumpSlot?)null };
        return new BrainDumpEntry(task, entry.Tokens.Select(t => new BrainDumpToken(t.Group, t.Label, t.Start, t.Length)).ToList(), entry.Warnings, slot);
    };

    /// <summary>Saves the reviewed lines as one undo group, then files the ones planned for This Evening or Someday. False when the save failed.</summary>
    public static async Task<bool> AddAsync(IReadOnlyList<BrainDumpLine> items, string label)
    {
        if (items.Count == 0) return false;
        var zone = RitualData.Zone;
        var rows = new List<(JsonObject Row, BrainDumpSlot? Slot)>();
        foreach (var line in items)
        {
            var row = line.Task.Clone();
            MutationCapture.FillTaskDefaults(row);
            foreach (var (k, v) in TaskPlanning.Fields(row.Clone(), null, zone)) row[k] = v?.DeepClone();
            rows.Add((row, line.Planning));
        }
        if (!await RitualData.RunAsync(rows.Select(r => RowEdit.Insert(r.Row)).ToList(), label)) return false;
        var slots = rows.Where(r => r.Slot is not null).Select(r => (r.Row, r.Slot!.Value)).ToList();
        if (slots.Count > 0)
        {
            var filing = BrainDump.Filing(slots, RitualData.Tasks, RitualData.Rows("view_orders"), (task, slot, tasks, state) =>
                Planning.FilingNewTask(task, slot == BrainDumpSlot.Evening ? PlanningSlot.Evening : PlanningSlot.Someday, tasks, state, RitualData.Account, RitualData.TodayKey, zone).Select(e => e.ToMutation()));
            await RitualData.Actions.SendAsync(filing);
        }
        return true;
    }
}
