using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Taskfold.App.Services;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Redo (the Mac's redoStack): Ctrl+Z then Ctrl+Y round trips, a new edit clearing redo, and the Edit menu entry.</summary>
internal static class RedoSelfTests
{
    public static void Run() => Group("redo", Redo);

    static void Redo()
    {
        var host = Filled();
        var window = Main(host, "all");
        var actions = TaskActions.Current;
        actions.ClearHistory();

        JsonObject T(string title) => Task(host, title)!;
        void Undo() { Press(window, Key.Z, KeyModifiers.Control); Pump(); }
        void Redo(bool shifted = false) { Press(window, shifted ? Key.Z : Key.Y, shifted ? KeyModifiers.Control | KeyModifiers.Shift : KeyModifiers.Control); Pump(); }

        Check(!actions.CanRedo, "nothing to redo at first");
        var redoCommand = Shell.Commands.First(c => c.Id == "edit.redo");
        Check(redoCommand.Menu == "Edit" && redoCommand.Enabled!() is false && redoCommand.DynamicTitle!() == "Redo", "Edit > Redo is off with nothing to redo");

        // Complete.
        Wait(actions.ToggleAsync(T("Water the plants"))); Pump();
        Check(T("Water the plants").Bool("completed"), "completed");
        Undo();
        Check(!T("Water the plants").Bool("completed") && actions.CanRedo, "Ctrl+Z reopens and arms redo");
        Check(redoCommand.Enabled!() && redoCommand.DynamicTitle!() == "Redo Completed “Water the plants”", "Edit > Redo is on and names the action (" + redoCommand.DynamicTitle!() + ")");
        Redo();
        Check(T("Water the plants").Bool("completed") && actions.CanUndo && !actions.CanRedo, "Ctrl+Y completes it again");
        Undo(); Redo(true);
        Check(T("Water the plants").Bool("completed"), "Ctrl+Shift+Z also redoes");
        Undo();
        Check(!T("Water the plants").Bool("completed"), "and it undoes again after a redo");

        // Delete (a parent with subtasks).
        var count = host.Rows("tasks").Count;
        Wait(actions.DeleteAsync([T("Review homepage copy")])); Pump();
        Check(host.Rows("tasks").Count == count - 3, "deleted with its subtasks");
        Undo();
        Check(host.Rows("tasks").Count == count, "Ctrl+Z restores them");
        Redo();
        Check(host.Rows("tasks").Count == count - 3 && Task(host, "Review homepage copy") is null, "Ctrl+Y deletes them again");
        Undo();
        Check(host.Rows("tasks").Count == count && Task(host, "Check alt text")?.Str("parent_id") == Task(host, "Review homepage copy")?.Id(), "undo after redo restores the tree");

        // Move.
        var original = T("Plan week menu").Str("project_id");
        Wait(actions.MoveAsync([T("Plan week menu")], null)); Pump();
        Check(T("Plan week menu").Str("project_id") is null, "moved to the Inbox");
        Undo();
        Check(T("Plan week menu").Str("project_id") == original, "Ctrl+Z moves it back");
        Redo();
        Check(T("Plan week menu").Str("project_id") is null, "Ctrl+Y moves it again");
        Undo();

        // Reschedule.
        var due = T("Plan week menu").Str("due_date");
        var day = Day(host, 3);
        Wait(actions.ScheduleAsync([T("Plan week menu")], host.Today.AddDays(3))); Pump();
        Check(T("Plan week menu").Str("due_date") == day, "rescheduled");
        Undo();
        Check(T("Plan week menu").Str("due_date") == due, "Ctrl+Z restores the date");
        Redo();
        Check(T("Plan week menu").Str("due_date") == day, "Ctrl+Y reschedules again");

        // A new edit clears redo; redo survives a sync-style change to the row (rebuilt against the current row).
        Undo();
        Check(actions.CanRedo, "redo is armed");
        Wait(actions.PriorityAsync([T("Plan week menu")], 2)); Pump();
        Check(!actions.CanRedo && !redoCommand.Enabled!(), "a new edit clears redo");
        Redo();
        Check(T("Plan week menu").Str("due_date") == due && T("Plan week menu").Int("priority") == 2, "Ctrl+Y with nothing to redo changes nothing");
        Wait(actions.ScheduleAsync([T("Plan week menu")], host.Today.AddDays(3))); Pump();
        Undo();
        Wait(actions.PatchAsync(T("Plan week menu"), new JsonObject { ["notes"] = "edited elsewhere" }, "Edited")); Pump();   // clears redo
        Check(!actions.CanRedo, "an unrelated edit also clears redo");
        Close(window);
    }
}
