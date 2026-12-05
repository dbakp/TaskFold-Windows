using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

/// <summary>
/// Port of TaskBreakdownTests.swift. Skipped: the two engine tests that need the on-device model / Swift task
/// cancellation (testCancelledGenerationStops..., testActualOnDeviceEngine...).
/// </summary>
public class TaskBreakdownTests
{
    static readonly WorkspaceBinding Workspace = new("owner", Guid.NewGuid());
    static readonly Guid Session = Guid.NewGuid();

    static JsonObject Source() => new()
    {
        ["id"] = "task", ["title"] = "Prepare a picnic", ["project_id"] = "chosen-project", ["due_date"] = "2026-11-06",
        ["description"] = "Private original é",
        ["future"] = new JsonObject { ["opaque"] = new JsonArray(JsonValue.Create(-0.0), "keep") },
        ["subtasks"] = new JsonArray(new JsonObject { ["id"] = "existing", ["title"] = "Existing work", ["completed"] = true, ["extension"] = new JsonObject { ["keep"] = true } }),
    };
    static TaskBreakdownRequest Request(JsonObject? row = null, int depth = 0) => new(Workspace, Session, row ?? Source(), depth);

    [Fact]
    public void LiteralTitlesAreReturnedTrimmedAndWithoutChangingOriginalMetadata()
    {
        var original = Source(); var r = Request(original);
        var checkedTitles = r.Applying([" Call @Alice #Finance tomorrow p1 ", "Pack food"], original, Workspace, Session);
        Assert.Equal(["Call @Alice #Finance tomorrow p1", "Pack food"], checkedTitles);
        Assert.True(TaskBreakdownRequest.ExactJson(original, Source()));
    }

    [Fact]
    public void RejectsAnyChangedDraftBeforeApplying()
    {
        var original = Source(); var r = Request(original);
        foreach (var field in new[] { "id", "title", "project_id", "due_date", "description", "subtasks", "future", "completed" })
        {
            var changed = original.Clone(); changed[field] = "changed";
            Assert.Throws<BreakdownFailureException>(() => r.Applying(["One step"], changed, Workspace, Session));
        }
        var added = original.Clone(); added["new_field"] = true;
        Assert.Throws<BreakdownFailureException>(() => r.Applying(["One step"], added, Workspace, Session));
    }

    [Fact]
    public void ExactUnicodeSourceBindingAndWorkspaceIncarnation()
    {
        var original = Source(); original["title"] = "Café";
        var r = Request(original);
        var changed = original.Clone(); changed["title"] = "Café";
        Assert.Throws<BreakdownFailureException>(() => r.Applying(["One step"], changed, Workspace, Session));
        foreach (var w in new[] { new WorkspaceBinding("other", Workspace.Generation), new WorkspaceBinding("owner", Guid.NewGuid()) })
            Assert.Throws<BreakdownFailureException>(() => r.Applying(["One step"], original, w, Session));
        Assert.Throws<BreakdownFailureException>(() => r.Applying(["One step"], original, Workspace, Guid.NewGuid()));
    }

    [Fact]
    public void TitleValidationRejectsBlankMultilineControlsDuplicatesAndOversize()
    {
        var cases = new List<string[]>
        {
            Array.Empty<string>(), new[] { "" }, new[] { "  " }, new[] { "a\nb" }, new[] { "a\tb" }, new[] { "a\u2028b" }, new[] { "a\u2029b" }, new[] { "a\0b" },
            new[] { "A", "a" }, new[] { "Cafe\u0301", "Caf\u00e9" }, new[] { new string('x', 301) },
            new[] { string.Concat(Enumerable.Repeat("👩‍👧‍👦", 100)) }, Enumerable.Repeat("x", 13).ToArray(),
        };
        foreach (var titles in cases) Assert.Throws<BreakdownFailureException>(() => TaskBreakdownRequest.Titles(titles));
        Assert.Equal(12, TaskBreakdownRequest.Titles(Enumerable.Range(1, 12).Select(i => $"Step {i}").ToList()).Count);
        Assert.Equal(["Pack food"], TaskBreakdownRequest.Titles(["  Pack food  "]));
    }

    [Fact]
    public void GoalBoundsAndOriginalPreservationAfterValidationFailure()
    {
        Assert.Equal("Picnic", TaskBreakdownRequest.Goal("  Picnic\n "));
        foreach (var goal in new[] { " ", "x\0y", new string('é', 1001) }) Assert.Throws<BreakdownFailureException>(() => TaskBreakdownRequest.Goal(goal));
        var original = Source(); var r = Request(original);
        Assert.Throws<BreakdownFailureException>(() => r.Applying(["Good step", ""], original, Workspace, Session));
        Assert.True(TaskBreakdownRequest.ExactJson(original, r.Source));
        Assert.Single(original.Arr("subtasks")!);
    }

    [Fact]
    public void UnavailableSourceAndDepthRefuseOpening()
    {
        foreach (var field in new[] { "completed", "is_heading" })
        {
            var row = Source(); row[field] = true;
            Assert.Throws<BreakdownFailureException>(() => Request(row));
        }
        Assert.Throws<BreakdownFailureException>(() => Request(depth: -1));
        Assert.Throws<BreakdownFailureException>(() => Request(depth: TaskBreakdownRequest.MaximumAncestors));
        var r = Request(depth: TaskBreakdownRequest.MaximumAncestors - 1);
        Assert.Equal(["Last level"], r.Applying(["Last level"], Source(), Workspace, Session));
    }

    [Fact]
    public void ApplyingIntoAChangedDraftIsRefused()
    {
        var r = Request(); var draft = Source();
        Assert.Equal(["One step"], r.Applying(["One step"], draft, Workspace, Session));
        draft["title"] = "Edited meanwhile";
        Assert.Throws<BreakdownFailureException>(() => r.Applying(["One step"], draft, Workspace, Session));
    }

    [Fact]
    public void CancelSupersedeAndLateAccountResultsAreIgnored()
    {
        var run = new TaskBreakdownSession(Request());
        var old = run.Begin(Workspace, Session)!.Value;
        run.Stop();
        Assert.Null(run.Receive(["Old"], old, Workspace, Session));
        var current = run.Begin(Workspace, Session)!.Value;
        Assert.Null(run.Receive(["Old"], old, Workspace, Session));
        Assert.Null(run.Receive(["Wrong account"], current, new WorkspaceBinding("other", Workspace.Generation), Session));
        Assert.Null(run.Receive(["Wrong session"], current, Workspace, Guid.NewGuid()));
        Assert.Throws<BreakdownFailureException>(() => run.Receive([""], current, Workspace, Session));
        Assert.Equal(["Reviewed"], run.Receive(["Reviewed"], current, Workspace, Session));
        Assert.Null(run.Receive(["Twice"], current, Workspace, Session));
        run.Close();
        Assert.Null(run.Begin(Workspace, Session));
    }

    [Fact]
    public void ReviewOrderKeepsEditsInclusionAndIdentityWithTheirStep()
    {
        var steps = new[] { "Inspect", "Review", "Publish" }.Select(t => new TaskBreakdownReview.Step(t)).ToList();
        var ids = steps.Select(s => s.Id).ToList();
        steps[1].Title = "Review the final layout"; steps[1].Included = false;
        Assert.Equal(1, TaskBreakdownReview.Move(ids[2], -1, steps));
        Assert.Equal(0, TaskBreakdownReview.Move(ids[2], -1, steps));
        Assert.Equal([ids[2], ids[0], ids[1]], steps.Select(s => s.Id));
        Assert.Equal(["Publish", "Inspect", "Review the final layout"], steps.Select(s => s.Title));
        Assert.Equal(["Publish", "Inspect"], steps.Where(s => s.Included).Select(s => s.Title));
        Assert.Equal(1, TaskBreakdownReview.Move(ids[2], 1, steps));
        Assert.Equal([ids[0], ids[2], ids[1]], steps.Select(s => s.Id));
    }

    [Fact]
    public void OldOrOutOfBoundsReviewControlsNeverMoveAnotherStep()
    {
        var steps = new[] { "Inspect", "Publish" }.Select(t => new TaskBreakdownReview.Step(t)).ToList();
        var ids = steps.Select(s => s.Id).ToList();
        foreach (var (id, offset) in new[] { (ids[0], -1), (ids[1], 1), (Guid.NewGuid(), 1), (ids[0], 0), (ids[0], int.MinValue), (ids[0], int.MaxValue) })
        {
            Assert.Null(TaskBreakdownReview.Move(id, offset, steps));
            Assert.Equal(ids, steps.Select(s => s.Id));
        }
        var removed = steps[0]; steps.RemoveAt(0); var remaining = steps.Select(s => s.Id).ToList();
        Assert.Null(TaskBreakdownReview.Move(removed.Id, 1, steps)); Assert.Equal(remaining, steps.Select(s => s.Id));
        steps = new[] { "New result", "Other result" }.Select(t => new TaskBreakdownReview.Step(t)).ToList();
        var replacement = steps.Select(s => s.Id).ToList();
        Assert.Null(TaskBreakdownReview.Move(ids[1], 1, steps)); Assert.Equal(replacement, steps.Select(s => s.Id));
    }

    [Fact]
    public void ReviewedOrderAppendsLiteralStepsWithoutChangingExistingWork()
    {
        var original = Source(); var r = Request(original);
        var steps = new[] { "Inspect", "Review", "Publish" }.Select(t => new TaskBreakdownReview.Step(t)).ToList();
        steps[1].Included = false;
        var publish = steps[2].Id;
        TaskBreakdownReview.Move(publish, -1, steps); TaskBreakdownReview.Move(publish, -1, steps);
        steps[0].Title = "Publish #work tomorrow p1";
        var titles = r.Applying(steps.Where(s => s.Included).Select(s => s.Title).ToList(), original, Workspace, Session);
        Assert.Equal(["Publish #work tomorrow p1", "Inspect"], titles);
        Assert.True(TaskBreakdownRequest.ExactJson(original, r.Source));
        var changed = original.Clone(); changed["priority"] = 1;
        Assert.Throws<BreakdownFailureException>(() => r.Applying(steps.Where(s => s.Included).Select(s => s.Title).ToList(), changed, Workspace, Session));
    }
}
