using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.TT;

namespace Taskfold.Core.Tests;

/// <summary>
/// Pure parts of CompletionRevisionTests.swift (prediction, capturing, baselines). The Snapshot/SyncConflict/WidgetCompletion/
/// WorkspaceBackup/Backend tests of that file are not ported: those types do not exist in the C# core.
/// </summary>
public class CompletionRevisionTests
{
    const string Owner = "11111111-1111-4111-8111-111111111111";
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-06T12:00:00Z");

    static JsonObject Root(int version = 0)
    {
        var task = NewTask(Owner); task["id"] = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        task["title"] = "Recurring review"; task["due_date"] = "2026-10-06";
        task["task_generation"] = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";
        task["completed_at"] = null; task["completion_version"] = version;
        task["is_recurring"] = true; task["recurrence_pattern"] = Obj(("type", "daily"), ("interval", 1));
        return task;
    }

    [Fact]
    public void PredictionCanonicalizesInstantsAndNeverBumpsForUnrelatedOrConfirmedEdits()
    {
        var task = Root(4); task["completed"] = true; task["completed_at"] = "2026-10-06T12:00:00Z";
        SameNode(Num(4), CompletionRevision.Applying(Obj(("completed_at", "2026-10-06T14:00:00+02:00")), task)["completion_version"]);
        SameNode(Num(4), CompletionRevision.Applying(Obj(("title", "New title")), task)["completion_version"]);
        var reopened = CompletionRevision.Applying(Obj(("completed", false), ("completed_at", null)), task);
        SameNode(Num(5), reopened["completion_version"]);
        SameNode(Num(8), CompletionRevision.Applying(Obj(("completed", false), ("completed_at", null), ("completion_version", 8)), task)["completion_version"]);
    }

    [Fact]
    public void CapturingPreservesExplicitStaleBaselineAndServerOwnedFieldCannotBecomeAnEdit()
    {
        var task = Root(8);
        var change = Patch(task.Id(), Obj(("completed", true), ("completion_version", 0)));
        var captured = CompletionRevision.Capturing(change, task);
        SameNode(Num(8), captured.Baseline!["completion_version"]); Assert.False(captured.Fields.ContainsKey("completion_version"));
        change.Baseline = Obj(("completed", false), ("completion_version", 4));
        SameNode(Num(4), CompletionRevision.Capturing(change, task).Baseline!["completion_version"]);
        var legacy = task.Clone(); legacy.Remove("completion_version");
        change.Baseline = null;
        SameNode(Num(0), CompletionRevision.Capturing(change, legacy).Baseline!["completion_version"]);
    }

    [Fact]
    public void EditorBaselineKeepsOriginalRevisionAfterRemoteCompletionAndReopen()
    {
        var original = Root(0); var refreshed = Root(2);
        var fields = Obj(("completed", true), ("completed_at", "2026-10-06T12:00:00Z"));
        var baseline = CompletionRevision.EditBaseline(fields, original);
        var edit = Patch(original.Id(), fields); edit.Baseline = baseline;
        SameNode(Num(0), CompletionRevision.Capturing(edit, refreshed).Baseline!["completion_version"]);
        Assert.False(CompletionRevision.EditBaseline(Obj(("title", "New title")), original).ContainsKey("completion_version"));
        var legacy = original.Clone(); legacy.Remove("completion_version");
        SameNode(Num(0), CompletionRevision.EditBaseline(fields, legacy)["completion_version"]);
    }

    // The last two lines of testRemoteUnseenCompletionCycleInvalidatesWidgetTokenEvenWhenVisibleStateMatches (the widget part needs WidgetCompletion).
    [Fact]
    public void CompletionCarriesTheObservedRevisionAndCreatesTheSuccessorAtRevisionZero()
    {
        var changes = TaskCompletion.Complete(Root(7), [], Now, TimeZoneInfo.Utc);
        SameNode(Num(7), changes[0].Baseline!["completion_version"]); SameNode(Num(0), changes[1].Fields["completion_version"]);
    }

    [Fact]
    public void RepeatEditsCaptureTheWholeRepeatCohort()
    {
        var task = Root(3);
        var fields = Obj(("is_recurring", false));
        var baseline = CompletionRevision.EditBaseline(fields, task);
        foreach (var key in CompletionRevision.RecurrenceCohort) Assert.True(baseline.ContainsKey(key), key);
        Assert.Equal(new HashSet<string> { "title", "task_generation" }, CompletionRevision.EditBaseline(Obj(("title", "Other")), task).Select(f => f.Key).ToHashSet());
        // RowEdit.EditBaseline (TaskCompletion.cs) lacks the cohort: see the porting report.
        Assert.False(RowEdit.EditBaseline(fields, task).ContainsKey("due_date"));
    }
}
