using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.TT;

namespace Taskfold.Core.Tests;

/// <summary>
/// Port of the pure parts of TaskKindTests.swift, plus the list count label (HeadingDeliveryTests) and the authoring gate
/// (HeadingPortabilityTests). Not ported: widget, selection-plan, projection, gesture, Todoist conversion and EditHistory tests,
/// and the Snapshot-based ones (adapted below to <see cref="TaskKindRules.Permits"/>/<see cref="TaskTree.Apply"/>).
/// </summary>
public class TaskKindTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-24T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    static JsonObject Task() { var row = NewTask(Guid.NewGuid().ToString().ToLowerInvariant()); row["title"] = "* Keep this literal title"; return row; }
    static JsonObject Heading() { var row = Task(); row["is_heading"] = true; return row; }
    static RowEdit PatchOf(JsonObject row, JsonObject fields) => CompletionRevision.Patch(row, fields);
    static RowEdit Post(JsonObject row) => new() { RecordId = row.Id(), Method = "POST", Fields = row.Clone() };

    [Fact]
    public void LegacyNilNullAndFalseRemainOrdinaryAndAsteriskIsLiteral()
    {
        var row = Task(); Assert.Equal(TaskKind.Task, Row.Kind(row)); Assert.True(Row.MayComplete(row)); Assert.StartsWith("* ", Row.Title(row));
        row["is_heading"] = null; Assert.Equal(TaskKind.Task, Row.Kind(row));
        row["is_heading"] = false; Assert.Equal(TaskKind.Task, Row.Kind(row));
        row["is_heading"] = "true"; Assert.Equal(TaskKind.Unsupported, Row.Kind(row)); Assert.False(Row.MayComplete(row));
    }

    [Fact]
    public void HeadingCannotCompleteReopenOrGenerateARecurringSuccessor()
    {
        var row = Heading(); row["is_recurring"] = true; row["recurrence_pattern"] = Obj(("type", "daily")); row["due_date"] = "2026-10-24";
        Assert.Empty(TaskCompletion.Complete(row, [row], Now, TimeZoneInfo.Utc)); Assert.Empty(TaskCompletion.Toggle(row, [row], Now, TimeZoneInfo.Utc));
        row["completed"] = true; Assert.Empty(TaskCompletion.Toggle(row, [row], Now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void ExplicitConversionKeepsEveryOtherFieldAndCapturesCompletionAuthority()
    {
        var row = Task(); row["opaque_future"] = Obj(("kept", true)); row["description"] = "Full notes";
        row["attachments"] = Arr(Obj(("name", "brief"))); row["completion_version"] = 7;
        var change = TaskKindRules.Change(row, true)!;
        SameRow(Obj(("is_heading", true)), change.Fields);
        SameNode(Row.Flag(false), change.Baseline!["completed"]); Assert.Null(change.Baseline["completed_at"]);
        SameNode(Num(7), change.Baseline["completion_version"]); SameNode(row["task_generation"], change.Baseline["task_generation"]);
        var expected = row.Clone(); expected["is_heading"] = true; expected["completion_version"] = 8;
        SameRow(expected, CompletionRevision.Applying(change.Fields, row));
    }

    [Fact]
    public void RepeatedTypeChoiceIsNoOpAndCompletedTaskNeedsReopening()
    {
        Assert.Null(TaskKindRules.Change(Task(), false)); Assert.Null(TaskKindRules.Change(Heading(), true));
        var row = Task(); row["completed"] = true; Assert.Throws<TaskRuleException>(() => TaskKindRules.Change(row, true));
        row["is_heading"] = true; Assert.NotNull(TaskKindRules.Change(row, false));
    }

    [Fact]
    public void MalformedTypeOrMissingIncarnationCannotGainAnAction()
    {
        var row = Task(); row["is_heading"] = 1; Assert.Throws<TaskRuleException>(() => TaskKindRules.Change(row, true));
        Assert.Empty(TaskCompletion.Toggle(row, [row], Now, TimeZoneInfo.Utc));
        row = Task(); row.Remove("task_generation"); Assert.Throws<TaskRuleException>(() => TaskKindRules.Change(row, true));
        row = Task(); row["id"] = "synthetic-child-path"; Assert.Throws<TaskRuleException>(() => TaskKindRules.Change(row, true));
    }

    [Fact]
    public void StaleCompletedTimestampIsExplicitlyClearedDuringConversion()
    {
        var row = Task(); row["completed_at"] = "2026-10-20T10:00:00Z";
        var change = TaskKindRules.Change(row, true)!;
        Assert.Null(change.Fields["completed_at"]); Assert.True(change.Fields.ContainsKey("completed_at"));
        SameNode(row["completed_at"], change.Baseline!["completed_at"]);
        Assert.True(TaskKindRules.Permits(change, row));
    }

    // Adapted: the Swift test applies patches to a Snapshot and expects it unchanged; the gate itself is Permits.
    [Fact]
    public void LocalWritesRefuseOldCompletionOfAHeading()
    {
        var row = Heading();
        Assert.False(TaskKindRules.Permits(PatchOf(row, Obj(("completed", true))), row));
        Assert.False(TaskKindRules.Permits(PatchOf(row, Obj(("completed_at", "2026-10-20T10:00:00Z"))), row));
    }

    [Fact]
    public void HeadingMetadataChangesRemainAvailableAndOpaqueContainersSurvive()
    {
        var row = Heading();
        var fields = Obj(("title", "Project notes"), ("description", "Full instructions"), ("due_date", "2026-10-28"), ("subtasks", Obj(("future_shape", "kept"))));
        var change = PatchOf(row, fields);
        Assert.True(TaskKindRules.Permits(change, row));
        var after = TaskTree.Apply([change], [row])[0];
        Assert.Equal(TaskKind.Heading, Row.Kind(after)); SameNode(fields["subtasks"], after["subtasks"]);
        Assert.Equal("Full instructions", after.StrOr("description")); Assert.Equal("2026-10-28", after.StrOr("due_date"));
    }

    [Fact]
    public void CreationRejectsCompletedHeadingButPreservesAnOrdinaryLegacyContainer()
    {
        var row = Heading(); row["completed"] = true;
        Assert.False(TaskKindRules.Permits(Post(row), null));
        row = Task(); row["subtasks"] = Obj(("future_shape", "kept")); Assert.True(TaskKindRules.Permits(Post(row), null));
    }

    [Fact]
    public void KindHistoryAdvancesCompletionRevisionButOrdinaryNilToFalseDoesNot()
    {
        var row = Task();
        var same = CompletionRevision.Applying(Obj(("is_heading", false)), row); SameNode(row["completion_version"], same["completion_version"]);
        var heading = CompletionRevision.Applying(Obj(("is_heading", true)), row); SameNode(Num(1), heading["completion_version"]);
        var returned = CompletionRevision.Applying(Obj(("is_heading", false)), heading); SameNode(Num(2), returned["completion_version"]);
    }

    [Fact]
    public void OldWholeRowWriterCannotDropTheHeadingFlagOrOverwriteAnUnknownType()
    {
        var row = Heading(); Assert.False(TaskKindRules.Permits(PatchOf(row, Obj(("is_heading", null), ("completed", true))), row));
        var future = Task(); future["is_heading"] = "future-kind";
        Assert.False(TaskKindRules.Permits(PatchOf(future, Obj(("is_heading", true))), future));
        Assert.True(TaskKindRules.Permits(PatchOf(future, Obj(("description", "Keep my note"))), future));
    }

    [Fact]
    public void DraftChoicePreservesAllDetailsAndWorksForEmbeddedChildren()
    {
        var original = Task(); original.Remove("task_generation");
        original["description"] = "Full notes"; original["opaque"] = Obj(("keep", true));
        var edited = TaskKindRules.Setting(original, true);
        Assert.Equal(original.Id(), edited.Id()); SameNode(original["description"], edited["description"]); SameNode(original["opaque"], edited["opaque"]);
        SameNode(Row.Flag(true), edited["is_heading"]); SameNode(Row.Flag(false), edited["completed"]); Assert.Null(edited["completed_at"]);
        var restored = TaskKindRules.Setting(edited, false); SameNode(Row.Flag(false), restored["is_heading"]); SameNode(original["opaque"], restored["opaque"]);
    }

    [Fact]
    public void DraftChoiceRejectsCompletedAndUnsupportedKindsWithoutChangingSource()
    {
        var original = Task(); original["completed"] = true;
        Assert.Throws<TaskRuleException>(() => TaskKindRules.Setting(original, true)); Assert.True(Row.Completed(original)); Assert.True(original.IsNull("is_heading"));
        original["is_heading"] = 1; Assert.Throws<TaskRuleException>(() => TaskKindRules.Setting(original, false));
    }

    [Fact]
    public void TypeEditAdmitsUnrelatedConcurrentDetailsButFencesCompletionCyclesAndReplacement()
    {
        var original = Task(); var edited = TaskKindRules.Setting(original, true);
        var current = original.Clone(); current["description"] = "Other device notes"; current["due_date"] = "2026-10-30";
        TaskKindRules.ValidateTypeEdit(original, edited, current);
        current["completion_version"] = 2;
        Assert.Throws<TaskRuleException>(() => TaskKindRules.ValidateTypeEdit(original, edited, current));
        current = original.Clone(); current["is_heading"] = true;
        Assert.Throws<TaskRuleException>(() => TaskKindRules.ValidateTypeEdit(original, edited, current));
        current = original.Clone(); current["task_generation"] = Guid.NewGuid().ToString().ToLowerInvariant();
        Assert.Throws<TaskRuleException>(() => TaskKindRules.ValidateTypeEdit(original, edited, current));
    }

    [Fact]
    public void MalformedCompletionTimestampsCannotCompareAsTwoMissingDates()
    {
        var original = Task(); original["completed_at"] = "unsupported-old-value";
        var edited = TaskKindRules.Setting(original, true);
        var current = original.Clone(); current["completed_at"] = "unsupported-new-value";
        Assert.Throws<TaskRuleException>(() => TaskKindRules.ValidateTypeEdit(original, edited, current));
    }

    // Adapted: PinnedNotes.edit is not ported; the converting patch from Change carries the same captured fence.
    [Fact]
    public void CompoundHeadingEditKeepsItsCapturedCompletionFence()
    {
        var original = Task();
        var command = TaskKindRules.Change(original, true)!;
        TaskKindRules.ValidateCapturedTypeEdit(command, original);
        var current = original.Clone(); current["completion_version"] = 2;
        Assert.Throws<TaskRuleException>(() => TaskKindRules.ValidateCapturedTypeEdit(command, current));
        var incomplete = TaskKindRules.Change(original, true)!; incomplete.Baseline!.Remove("completed_at");
        Assert.Throws<TaskRuleException>(() => TaskKindRules.ValidateCapturedTypeEdit(incomplete, original));
        var metadata = PatchOf(original, Obj(("description", "Unrelated notes")));
        TaskKindRules.ValidateCapturedTypeEdit(metadata, current);
    }

    [Fact]
    public void UnknownAndNonFiniteRevisionCannotAuthorizeTypeEditing()
    {
        JsonNode?[] versions = ["0", Num(-1), Num(0.5), JsonValue.Create(double.PositiveInfinity), JsonValue.Create(double.NaN), Num(9_007_199_254_740_991)];
        foreach (var version in versions)
        {
            var original = Task(); original["completion_version"] = version?.DeepClone();
            var edited = TaskKindRules.Setting(original, true);
            Assert.Throws<TaskRuleException>(() => TaskKindRules.ValidateTypeEdit(original, edited, original));
        }
    }

    // HeadingDeliveryTests.testDisplayedCountsSeparateTypesWithoutExpandingOrDoubleCountingChildren
    [Fact]
    public void DisplayedCountsSeparateTypesWithoutExpandingOrDoubleCountingChildren()
    {
        var ordinary = Task(); var header = Heading(); var unknown = Task(); unknown["is_heading"] = "future";
        ordinary["subtasks"] = Arr(header.Clone(), Task());
        Assert.Equal("0", TaskKindRules.ListCountLabel([]));
        Assert.Equal("1", TaskKindRules.ListCountLabel([ordinary]));
        Assert.Equal("0 tasks · 1 heading", TaskKindRules.ListCountLabel([header]));
        Assert.Equal("1 task · 1 heading · 1 unsupported item", TaskKindRules.ListCountLabel([ordinary, header, unknown]));
        Assert.Equal("0 tasks · 2 headings", TaskKindRules.ListCountLabel([header, header]));
    }

    // HeadingPortabilityTests.testAuthoringGateAllowsExistingMetadataButRejectsIntroducedOrConvertedTypes
    [Fact]
    public void AuthoringGateAllowsExistingMetadataButRejectsIntroducedOrConvertedTypes()
    {
        var source = Heading(); source["subtasks"] = Arr(Heading());
        var metadata = Patch(source.Id(), Obj(("description", "Updated")));
        Assert.False(TaskKindRules.RequiresAuthoring(metadata, source));
        var change = TaskKindRules.Change(source, false)!; Assert.True(TaskKindRules.RequiresAuthoring(change, source));
        Assert.False(TaskKindRules.RequiresAuthoring(Delete(source.Id()), source));
        Assert.True(TaskKindRules.RequiresAuthoring(Post(source), null));
        Assert.False(TaskKindRules.RequiresAuthoring(Post(Task()), null));
        Assert.True(TaskKindRules.ContainsTypeMetadata([source])); Assert.False(TaskKindRules.ContainsTypeMetadata([Task()]));
    }
}
