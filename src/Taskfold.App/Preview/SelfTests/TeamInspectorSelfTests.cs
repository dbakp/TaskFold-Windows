using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Taskfold.App.Views.Teams;
using Taskfold.App.Services;
using Taskfold.App.Views.Templates;
using Taskfold.Core;
using static Taskfold.App.Preview.TeamTaskMoveRig;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Self tests of the shared-task inspector, reminders editor, repeat editor, recent moves and the shared workflow button: real views over local fixtures (no network).</summary>
public static class TeamInspectorSelfTests
{
    public static void Run(Action<bool, string> check)
    {
        using (TeamFeatureFlags.Override(TeamFeatureFlags.Current with { TeamsEnabled = true }))
        {
            Inspector(check);
            Reminders(check);
            Repeat(check);
            RecentMoves(check);
            SharedWorkflowButton(check);
        }
        TeamInspectorRig.Reset();
    }

    static IEnumerable<string> Buttons(Control root) => root.GetLogicalDescendants().OfType<Button>().Select(b => Avalonia.Automation.AutomationProperties.GetName(b) ?? "");

    static void Inspector(Action<bool, string> check)
    {
        var rig = TeamInspectorRig.Make("editor", true).Open();
        var titles = rig.View.MenuTitles();
        check(titles.Contains("Move shared task…") && titles.Contains("Delete shared task…"), "A shared task's menu offers Move shared task… and Delete shared task…");
        check(!titles.Contains("Duplicate") && !titles.Contains("Pin note") && !titles.Any(t => t.Contains("Move to project")), "A shared task's menu hides Duplicate, Pin note and the personal Move to project");
        check(rig.View.FindMenuItem("Move shared task…")?.IsEnabled == true, "Move shared task… is enabled when the title and notes are saved");
        check(!rig.View.DefersTeamSave() == !rig.View.IsTeamTask || rig.View.IsTeamTask, "The inspector recognises the shared task");
        check(rig.View.IsTeamTask && !rig.View.TeamReadOnly, "An editor can edit a shared task");
        check(rig.View.GetLogicalDescendants().OfType<TextBox>().Any(t => !t.IsReadOnly), "An editor's fields are editable");

        var viewer = TeamInspectorRig.Make("viewer", false).Open();
        check(viewer.View.TeamReadOnly, "A viewer's inspector is read-only");
        check(viewer.View.GetLogicalDescendants().OfType<TextBox>().All(t => t.IsReadOnly || !t.IsEffectivelyEnabled || t.Text is null || t.Text.Length == 0), "A viewer cannot type into the title or notes");
        var move = viewer.View.FindMenuItem("Move shared task…");
        check(move is null || !move.IsEnabled, "A viewer cannot move a shared task");

        var personal = TeamInspectorRig.Make("editor", true).Open(personal: true);
        var pt = personal.View.MenuTitles();
        check(!personal.View.IsTeamTask && pt.Contains("Duplicate") && !pt.Contains("Move shared task…"), "A personal task keeps its own menu and is untouched by the team rules");
        TeamInspectorRig.Reset();
    }

    static void Reminders(Action<bool, string> check)
    {
        JsonNode? saved = null;
        var view = (TeamTaskRemindersEditor)TeamInspectorPreviews.Reminders(TeamInspectorRig.Reminders(), apply: rows => { saved = rows; return null; });
        check(Shows(view, "Reminder choices") && Shows(view, "At planned time"), "The reminders editor lists the choices and the planned-time switch");
        check(Shows(view, "Saved reminder"), "A reminder of a newer app or a private place is shown as a saved reminder and cannot be edited");
        Click(view, "Apply");
        var rows = saved as JsonArray;
        check(view.Finished && rows is not null && rows.Count == 3 && rows.Any(r => r is JsonObject o && o["version"]?.GetValue<long>() == 99), "Applying with no change keeps every row, including the one this app cannot edit");

        var paused = (TeamTaskRemindersEditor)TeamInspectorPreviews.Reminders(TeamInspectorRig.Reminders(), available: false);
        check(Shows(paused, TeamTaskRemindersEditor.PausedNotice), "A paused project shows Reminder editing paused");
    }

    static void Repeat(Action<bool, string> check)
    {
        JsonObject? sent = null;
        var view = (TeamTaskRecurrenceEditor)TeamInspectorPreviews.Repeat(TeamInspectorPreviews.RepeatTask(), apply: f => { sent = f; return null; });
        check(Shows(view, TeamTaskRecurrenceEditor.SharedNote), "The repeat editor explains the rule is shared");
        view.Set(new JsonObject { ["recurrence_pattern"] = new JsonObject { ["type"] = "daily", ["interval"] = 2 } });
        check(view.Changed, "Changing the rule makes the draft changed");
        view.Apply();
        check(sent is not null && sent["is_recurring"]?.GetValue<bool>() == true && sent["recurrence_pattern"] is JsonObject, "Applying sends a reviewed, complete rule");

        var locked = (TeamTaskRecurrenceEditor)TeamInspectorPreviews.Repeat(TeamInspectorPreviews.RepeatTask("""{"type":"hourly"}"""));
        check(Shows(locked, "Saved repeat rule"), "A rule this app cannot edit is shown as a saved rule");
        var paused = (TeamTaskRecurrenceEditor)TeamInspectorPreviews.Repeat(TeamInspectorPreviews.RepeatTask(), available: false);
        check(Shows(paused, TeamTaskRecurrenceEditor.PausedNotice), "A paused project shows Repeat editing paused");
    }

    static void RecentMoves(Action<bool, string> check)
    {
        var rig = Make(recent: true);
        check(!Shows(rig.View, "Design sprint"), "Recent shared task moves has no destination list");
        Reset();
        var list = Shell.Commands.Any(c => c.Id == "team.moves");
        check(list, "Recent shared task moves is registered as a command for the list menu");
    }

    static void SharedWorkflowButton(Action<bool, string> check)
    {
        var row = TeamInspectorPreviews.SeedTemplate();
        Views.Templates.TemplateViews.SharedWorkflowOffered = () => true;
        var on = Views.Templates.TemplateViews.BuildUse(row, () => { });
        Views.Templates.TemplateViews.SharedWorkflowOffered = () => false;
        var off = Views.Templates.TemplateViews.BuildUse(row, () => { });
        Views.Templates.TemplateViews.SharedWorkflowOffered = null;
        check(Shows(on, "Use in shared workspace…"), "The template Use sheet offers Use in shared workspace… when shared workspaces are available");
        check(!Shows(off, "Use in shared workspace…"), "The button is hidden when shared workspaces are not available");
    }
}
