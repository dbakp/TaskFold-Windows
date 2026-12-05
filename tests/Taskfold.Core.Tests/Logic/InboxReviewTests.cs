using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

/// <summary>
/// Port of the InboxReviewTests.swift cases that need only task rows. Skipped (need Store, Snapshot/EditHistory,
/// TaskAssignment, widget snapshot/links or TaskCache): the durable-contract move/undo test, the recurring
/// keep/complete Snapshot test, widget count, legacy snapshot, duplicate-id snapshot and widget link tests.
/// </summary>
public class InboxReviewTests
{
    const string Account = "owner";
    static WorkspaceBinding Binding => new(Account, Guid.NewGuid());

    static JsonObject Task(string id, string project = "", bool done = false, int priority = 4, string date = "")
        => new()
        {
            ["id"] = id, ["title"] = id, ["user_id"] = Account, ["project_id"] = project.Length == 0 ? null : project, ["completed"] = done,
            ["priority"] = priority, ["due_date"] = date.Length == 0 ? null : date,
        };

    [Fact]
    public void InboxMembershipIncludesPlannedFutureAndUndatedButNeverProjectsOrCompleted()
    {
        var rows = new[] { Task("undated"), Task("past", date: "2026-01-01"), Task("future", date: "2030-01-01"), Task("done", done: true), Task("gone-project", project: "missing-project") };
        var request = new InboxReviewRequest(Binding, rows, InboxReviewBatch.All);
        Assert.Equal(new HashSet<string> { "undated", "past", "future" }, request.Ids.ToHashSet());
    }

    [Fact]
    public void BatchSelectionAndManualPriorityBandsAreIndependent()
    {
        var rows = Enumerable.Range(0, 12).Select(i => Task($"row-{i}", priority: i == 11 ? 1 : 4)).ToList();
        var owner = Binding; var order = rows.AsEnumerable().Reverse().Select(r => r.Id()).ToList();
        var five = new InboxReviewRequest(owner, rows, InboxReviewBatch.Five, order);
        var ten = new InboxReviewRequest(owner, rows, InboxReviewBatch.Ten, order);
        var all = new InboxReviewRequest(owner, rows, InboxReviewBatch.All, order);
        Assert.Equal(["row-11", "row-10", "row-9", "row-8", "row-7"], five.Ids);
        Assert.Equal(10, ten.Ids.Count); Assert.Equal(12, all.Ids.Count);
        Assert.Equal(InboxReviewBatch.Five, five.Batch); Assert.Equal(InboxReviewBatch.Ten, ten.Batch); Assert.Equal(InboxReviewBatch.All, all.Batch);
        Assert.Equal(five.Ids, ten.Ids.Take(5).ToList()); Assert.NotEqual(five.Id, ten.Id);
    }

    [Fact]
    public void NextBatchSkipsKeptCardsAndIncludesNewArrivalsWithoutChangingTheChosenLimit()
    {
        var scope = Binding; var rows = Enumerable.Range(0, 12).Select(i => Task($"row-{i}")).ToList();
        var first = new InboxReviewRequest(scope, rows, InboxReviewBatch.Five);
        var reviewed = first.Ids.ToHashSet();
        var withNew = rows.Append(Task("new-arrival")).ToList();
        var next = new InboxReviewRequest(scope, withNew, first.Batch, excluding: reviewed);
        Assert.Equal(Enumerable.Range(5, 5).Select(i => $"row-{i}").ToList(), next.Ids); Assert.Equal(InboxReviewBatch.Five, next.Batch);
        var last = new InboxReviewRequest(scope, withNew, next.Batch, excluding: reviewed.Union(next.Ids).ToHashSet());
        Assert.Equal(["row-10", "row-11", "new-arrival"], last.Ids);
        Assert.Empty(new InboxReviewRequest(scope, rows, InboxReviewBatch.All, excluding: rows.Select(r => r.Id()).ToHashSet()).Ids);
    }

    [Fact]
    public void LiveRowsReplaceCapturedCardsWithoutResurrectingRemovedMovedCompletedOrNewWork()
    {
        var rows = new[] { Task("first"), Task("removed"), Task("moved"), Task("completed"), Task("kept") };
        var request = new InboxReviewRequest(Binding, rows, InboxReviewBatch.All);
        var first = rows[0].Clone(); first["title"] = "Latest shared title";
        var live = new[] { first, Task("moved", project: "project"), Task("completed", done: true), rows[4], Task("new-arrival") };
        var remaining = request.Remaining(live, new Dictionary<string, InboxReviewDecision> { ["kept"] = InboxReviewDecision.Kept });
        Assert.Equal(["first"], remaining.Select(r => r.Id()).ToList()); Assert.Equal("Latest shared title", remaining[0].Str("title"));
        Assert.Equal(5, request.Ids.Count);
        Assert.Empty(request.Remaining([], new Dictionary<string, InboxReviewDecision>()));
    }

    [Fact]
    public void WorkspaceBindingRejectsOtherAccountAndSameAccountNewIncarnation()
    {
        var scope = Binding;
        Assert.True(scope.Matches(Account, scope.Generation));
        Assert.False(scope.Matches("other", scope.Generation));
        Assert.False(scope.Matches(Account, Guid.NewGuid()));
        Assert.False(new WorkspaceBinding("", scope.Generation).Matches("", scope.Generation));
    }

    [Fact]
    public void ActionableCardsUseLatestContentsAndRejectObservedCompletionCyclesAndWorkspaceChanges()
    {
        var scope = Binding; var original = Task("one");
        var request = new InboxReviewRequest(scope, [original]);
        var edited = original.Clone(); edited["description"] = "Shared independent edit";
        Assert.Equal("Shared independent edit", request.Actionable(original, [edited], Account, scope.Generation)?.Str("description"));
        edited["completion_version"] = 2;
        Assert.Null(request.Actionable(original, [edited], Account, scope.Generation));
        Assert.Null(request.Actionable(original, [original], Account, Guid.NewGuid()));
        Assert.Null(request.Actionable(original, [], Account, scope.Generation));
    }

    [Fact]
    public void MoveChangesOnlyProjectAndSection()
    {
        var row = Task("move", date: "2026-10-25");
        row["due_time"] = "02:30"; row["time_zone"] = "Europe/Copenhagen"; row["deadline_date"] = "2026-10-27"; row["duration_minutes"] = 45;
        var move = InboxReviewRequest.Move(row, "project");
        Assert.Equal(new HashSet<string> { "project_id", "section_id" }, move.Fields.Select(kv => kv.Key).ToHashSet());
        Assert.Equal("project", move.Fields.Str("project_id")); Assert.True(move.Fields.IsNull("section_id"));
        Assert.Equal("move", move.RecordId); Assert.Equal("PATCH", move.Method);
        Assert.Throws<PlannerFailureException>(() => InboxReviewRequest.Move(Task("subtask:abc"), "project"));
        Assert.Throws<PlannerFailureException>(() => InboxReviewRequest.Move(Task("work:abc"), "project"));
    }

    [Fact]
    public void ReviewLinksRoundTripBatchAccountEscapingAndRejectMalformedRoutes()
    {
        var owner = "a b/?#% &ø";
        foreach (var batch in new[] { InboxReviewBatch.Five, InboxReviewBatch.Ten, InboxReviewBatch.All })
            Assert.Equal(new InboxReviewLink(owner, batch), InboxReviewLink.Parse(InboxReviewLink.Build(owner, batch)));
        foreach (var value in new[]
        {
            "taskfold://review/inbox", "https://review/inbox?account=owner&batch=5", "taskfold://review/inbox?account=&batch=5",
            "taskfold://review/inbox?account=owner&batch=0", "taskfold://review/inbox?account=owner&account=other&batch=5",
            "taskfold://review/inbox?account=owner&batch=5&extra=yes", "taskfold://review/inbox/extra?account=owner&batch=5",
            "taskfold://review/inbox?account=owner&batch=5#fragment",
        })
            Assert.Null(InboxReviewLink.Parse(new Uri(value)));
        Assert.Equal(new InboxReviewLink("owner", InboxReviewBatch.Ten), InboxReviewLink.Parse(new Uri("taskfold://review/inbox?account=owner&batch=10")));
    }
}
