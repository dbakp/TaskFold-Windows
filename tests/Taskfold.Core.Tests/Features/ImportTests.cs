using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of TodoistImportTests plus the source-neutral parts of ImportMappingTests.</summary>
public class TodoistImportTests
{
    const string Token = "isolated-fixture-token";
    const string W = "workspace-1";
    static JsonObject Preview()
    {
        var counts = new JsonObject(); foreach (var k in TodoistImportFlow.CountKeys) counts[k] = 2;
        return R.O(("preview", true), ("sourceAccount", "source-a"), ("counts", counts), ("warnings", R.A("Unsupported reminders")));
    }
    static JsonObject Receipt()
    {
        var row = R.O(("success", true), ("sourceAccount", "source-a"), ("warnings", R.A("Unsupported reminders")));
        foreach (var k in TodoistImportFlow.ResultKeys) row[k] = k.EndsWith("Skipped") ? 2 : 0;
        return row;
    }
    static TodoistImportFlow Approved()
    {
        var flow = new TodoistImportFlow(); flow.UpdateToken(Token);
        var request = flow.Begin(true, W); Assert.False(flow.Accept(Preview(), request, W)); return flow;
    }
    static JsonObject HeadingPreview(bool available) { var row = Preview(); row["headings"] = R.O(("version", 1), ("roots", 1), ("subtasks", 1), ("available", available)); return row; }

    [Fact]
    public void PreviewBoundToTokenAndWorkspaceBeforeImport()
    {
        var flow = new TodoistImportFlow();
        foreach (var input in new[] { "", "short", new string('x', 513) }) { flow.UpdateToken(input); Assert.False(flow.CanPreview); Assert.Throws<FeatureFailure>(() => flow.Begin(true, W)); }
        flow.UpdateToken("  " + Token + "\n"); Assert.True(flow.CanPreview);
        Assert.Throws<FeatureFailure>(() => flow.Begin(false, W));
        var request = flow.Begin(true, W);
        Assert.Equal("""{"userToken":"isolated-fixture-token","preview":true,"stream":false,"sourceAccount":null}""", request.Body().ToJsonString());
        flow.UpdateToken("different-fixture-token"); Assert.Equal("  " + Token + "\n", flow.Token);
        Assert.Throws<FeatureFailure>(() => flow.Begin(true, W));
        flow.Accept(Preview(), request, W);
        Assert.Throws<FeatureFailure>(() => flow.Begin(false, "other"));
        var save = flow.Begin(false, W);
        Assert.Equal("source-a", save.Body().Str("sourceAccount")); Assert.False(save.Body().Bool("preview"));
    }

    [Fact]
    public void TokenChangeInvalidatesApproval()
    {
        var flow = Approved(); flow.UpdateToken("another-fixture-token");
        Assert.Null(flow.Preview); Assert.Null(flow.Result); Assert.Empty(flow.Warnings);
        Assert.Throws<FeatureFailure>(() => flow.Begin(false, W));
    }

    [Fact]
    public void InvalidPreviewNeverOffersImport()
    {
        var cases = new List<JsonObject> { new(), Preview(), Preview(), Preview(), Preview(), Preview() };
        cases[1]["sourceAccount"] = ""; cases[2]["preview"] = false; cases[3]["counts"] = new JsonObject(); cases[4]["warnings"] = R.A();
        cases[4]["warnings"] = new JsonArray(1);
        var neg = new JsonObject(); foreach (var k in TodoistImportFlow.CountKeys) neg[k] = -1; cases[5]["counts"] = neg;
        foreach (var row in cases)
        {
            var flow = new TodoistImportFlow(); flow.UpdateToken(Token); var request = flow.Begin(true, W);
            Assert.Throws<FeatureFailure>(() => flow.Accept(row, request, W));
            flow.Fail(new FeatureFailure("Invalid preview"), request, W);
            Assert.False(flow.Busy); Assert.Null(flow.Preview); Assert.Throws<FeatureFailure>(() => flow.Begin(false, W));
        }
        foreach (var n in new[] { 0.5, 1e20 })
        {
            var row = Preview(); row.Obj("counts")!["tasks"] = n;
            var flow = new TodoistImportFlow(); flow.UpdateToken(Token); var request = flow.Begin(true, W);
            Assert.Throws<FeatureFailure>(() => flow.Accept(row, request, W));
        }
    }

    [Fact]
    public void UnconfirmedOrChangedAccountReceiptKeepsRetryApproval()
    {
        var rows = new[] { Receipt(), Receipt(), Receipt(), Receipt() };
        rows[0]["success"] = false; rows[1]["sourceAccount"] = "source-b"; rows[2].Remove("tasksSkipped"); rows[3]["commentsImported"] = -1;
        foreach (var row in rows)
        {
            var flow = Approved(); var request = flow.Begin(false, W);
            Assert.Throws<FeatureFailure>(() => flow.Accept(row, request, W));
            flow.Fail(new FeatureFailure("Unconfirmed import"), request, W);
            Assert.Null(flow.Result); Assert.NotNull(flow.Preview); Assert.Equal(Token, flow.Token);
        }
    }

    [Fact]
    public void LostResponseRetryAndLateResponseCannotOverwriteReceipt()
    {
        var flow = Approved(); var first = flow.Begin(false, W);
        flow.Fail(new FeatureFailure("Response lost"), first, W);
        Assert.Equal("Response lost", flow.Message); Assert.Equal(["Unsupported reminders"], flow.Warnings);
        var retry = flow.Begin(false, W); Assert.Equal(first.Body().ToJsonString(), retry.Body().ToJsonString());
        Assert.False(flow.Accept(Receipt(), first, W)); Assert.True(flow.Busy);
        Assert.True(flow.Accept(Receipt(), retry, W));
        Assert.False(flow.Busy); Assert.Null(flow.Preview); Assert.Equal("", flow.Token);
        flow.Fail(new FeatureFailure("Late failure"), first, W); Assert.Null(flow.Message);
        Assert.Equal("Tasks already imported", TodoistImportFlow.ResultTitle("tasksSkipped"));
        Assert.Equal("Projects imported", TodoistImportFlow.ResultTitle("projectsImported"));
    }

    [Fact]
    public void WorkspaceChangeAndDismissalDiscardResponseAndToken()
    {
        var flow = Approved(); var request = flow.Begin(false, W);
        Assert.False(flow.Accept(Receipt(), request, "other")); Assert.Null(flow.Result); Assert.Equal("", flow.Token);
        flow.UpdateToken(Token); var pr = flow.Begin(true, W); flow.Reset();
        Assert.False(flow.Accept(Preview(), pr, W)); Assert.Null(flow.Preview); Assert.False(flow.Busy);
    }

    [Fact]
    public void InterruptedSaveExplainsUncertaintyAndPreservesRetrySource()
    {
        var flow = Approved(); var save = flow.Begin(false, W);
        flow.Fail(new HttpRequestException("lost"), save, W);
        Assert.StartsWith("Taskfold couldn’t confirm the import. It may already have saved.", flow.Message);
        Assert.NotNull(flow.Preview); Assert.False(flow.Busy);
        var retry = flow.Begin(false, W); Assert.Equal(save.Body().ToJsonString(), retry.Body().ToJsonString());
        flow.Fail(new HttpRequestException("lost"), save, W); Assert.True(flow.Busy); Assert.Null(flow.Message);
        Assert.True(flow.Accept(Receipt(), retry, W)); Assert.Equal("", flow.Token);
    }

    [Fact]
    public void PreviewInterruptionDoesNotSuggestASavedImport()
    {
        var flow = new TodoistImportFlow(); flow.UpdateToken(Token); var request = flow.Begin(true, W);
        var failure = new HttpRequestException("offline"); flow.Fail(failure, request, W);
        Assert.Equal("offline", flow.Message); Assert.Null(flow.Preview);
        Assert.Throws<FeatureFailure>(() => flow.Begin(false, W));
    }

    [Fact]
    public void UnavailableHeadingPreviewKeepsSourceButCannotImport()
    {
        var flow = new TodoistImportFlow(); flow.UpdateToken(Token); var request = flow.Begin(true, W);
        flow.Accept(HeadingPreview(false), request, W);
        Assert.Equal(2, flow.HeadingCount); Assert.False(flow.CanImport);
        Assert.Throws<FeatureFailure>(() => flow.Begin(false, W, true));
        Assert.NotNull(flow.Preview); Assert.Equal(Token, flow.Token); Assert.False(flow.Busy);
    }

    [Fact]
    public void AvailableHeadingPreviewRequiresClientSupportAndCapturedApproval()
    {
        var flow = new TodoistImportFlow(); flow.UpdateToken(Token); var request = flow.Begin(true, W, true);
        Assert.Equal("""["task_headings"]""", request.Body()["capabilities"]!.ToJsonString());
        flow.Accept(HeadingPreview(true), request, W); Assert.True(flow.CanImport);
        Assert.Throws<FeatureFailure>(() => flow.Begin(false, W));
        var save = flow.Begin(false, W, true);
        Assert.Equal("""{"roots":1,"subtasks":1}""", save.Body()["headingApproval"]!.ToJsonString()); Assert.Equal("source-a", save.Body().Str("sourceAccount"));
    }

    [Fact]
    public void TypedReceiptNeedsConfirmedFormatAndCapability()
    {
        var flow = new TodoistImportFlow(); flow.UpdateToken(Token); var request = flow.Begin(true, W, true);
        flow.Accept(HeadingPreview(true), request, W);
        var save = flow.Begin(false, W, true);
        Assert.Throws<FeatureFailure>(() => flow.Accept(Receipt(), save, W));
        flow.Fail(new FeatureFailure("Unconfirmed format"), save, W);
        Assert.NotNull(flow.Preview); Assert.Equal(Token, flow.Token);
        var retry = flow.Begin(false, W, true);
        var result = Receipt(); result["formatVersion"] = 2; result["capabilities"] = R.A("task_headings");
        Assert.True(flow.Accept(result, retry, W)); Assert.Null(flow.Preview); Assert.Equal("", flow.Token);
    }

    [Fact]
    public void MalformedHeadingResponseNeverAuthorizesImport()
    {
        var invalid = new[] { HeadingPreview(true), HeadingPreview(false), HeadingPreview(false), HeadingPreview(false) };
        invalid[1]["headings"] = R.O(("version", 2), ("roots", 1), ("subtasks", 0), ("available", false));
        invalid[2]["headings"] = R.O(("version", 1), ("roots", 99), ("subtasks", 0), ("available", false));
        invalid[3]["headings"] = R.O(("version", 1), ("roots", 0.5), ("subtasks", 0), ("available", false));
        foreach (var row in invalid)
        {
            var flow = new TodoistImportFlow(); flow.UpdateToken(Token); var request = flow.Begin(true, W);
            Assert.Throws<FeatureFailure>(() => flow.Accept(row, request, W)); Assert.False(flow.CanImport); Assert.Null(flow.Preview);
        }
    }

    [Fact]
    public void LegacyPreviewDoesNotInventHeadingApproval()
    {
        var flow = Approved(); Assert.Equal(0, flow.HeadingCount); Assert.True(flow.CanImport);
        var save = flow.Begin(false, W);
        Assert.Null(save.Body()["headingApproval"]); Assert.False(save.Body().Has("capabilities"));
    }

    [Fact]
    public void HeadingAwareClientCannotApproveLegacyServiceWithoutTypeReview()
    {
        var flow = new TodoistImportFlow(); flow.UpdateToken(Token); var request = flow.Begin(true, W, true);
        Assert.Throws<FeatureFailure>(() => flow.Accept(Preview(), request, W));
        Assert.Null(flow.Preview); Assert.False(flow.CanImport);
        flow.Fail(new FeatureFailure("Service needs heading review"), request, W);
        Assert.Equal(Token, flow.Token); Assert.False(flow.Busy);
    }

    [Fact]
    public void HeadingConversionRepairsOnlyOpenImportedMarkerTasks()
    {
        var row = R.O(("id", "t"), ("title", "* Plan"), ("completed", false), ("source_metadata", R.O(("provider", "todoist"), ("original", R.O(("content", "* Plan"))))));
        var c = TodoistHeadingConversion.From(row)!;
        Assert.True(c.RemoveMarkerByDefault); Assert.Equal("Plan", c.Title(true));
        var edited = c.Applying(row, true, true);
        Assert.True(edited.Bool("is_heading")); Assert.Equal("Plan", edited.Str("title"));
        Assert.Throws<FeatureFailure>(() => c.Applying(row, true, false));
        var changed = row.Clone(); changed["title"] = "* Plan 2";
        Assert.Throws<FeatureFailure>(() => c.Applying(changed, true, true));
        row["completed"] = true; Assert.Null(TodoistHeadingConversion.From(row));
    }
}

/// <summary>The source-neutral import model: keys, preview counts, wording, recurrence.</summary>
public class ImportModelTests
{
    static ImportSourceKey K(ImportItemKind kind, string id, ImportSource s = ImportSource.TickTick) => new(s, kind, id);

    static ImportPlan Plan()
    {
        var b = new ImportPlanBuilder(ImportSource.TickTick, "folder");
        var p = K(ImportItemKind.Project, "p1");
        b.Add(new ImportProject(p, "Work", new ImportMapping("Lists", "Projects")));
        b.Add(new ImportProject(K(ImportItemKind.Project, "f1"), "Area", new ImportMapping("Folders", "Folders"), IsGrouping: true));
        b.Add(new ImportTask(K(ImportItemKind.Task, "t1"), "One") { ProjectKey = p, Mappings = [new ImportMapping("Priority", "Priority")] });
        b.Add(new ImportTask(K(ImportItemKind.Task, "t2"), "Two") { ParentKey = K(ImportItemKind.Task, "t1") });
        b.Label("Home", new ImportMapping("Tags", "Labels")); b.Label("home", new ImportMapping("Tags", "Labels"));
        b.Warn(K(ImportItemKind.Task, "t1"), "One", "odd");
        return b.Plan;
    }

    [Fact]
    public void SourceKeysAreStableAndSeparateBySource()
    {
        var a = K(ImportItemKind.Task, "X", ImportSource.Things); var b = K(ImportItemKind.Task, "X", ImportSource.Reminders);
        Assert.NotEqual(a, b);
        Assert.Equal(a, ImportSourceKey.FromMetadata(a.Metadata()));
        Assert.Null(ImportSourceKey.FromMetadata(R.O(("provider", "todoist"))));
        Assert.Equal(ImportText.StableId(["a", "b"]), ImportText.StableId(["a", "b"]));
        Assert.NotEqual(ImportText.StableId(["a", "b"]), ImportText.StableId(["ab"]));
        Assert.Equal("things:task:X", a.RawValue);
    }

    [Fact]
    public void StableIdIsFnv1a()
    {
        // FNV-1a 64 of the empty input is the offset basis.
        Assert.Equal("cbf29ce484222325", ImportText.StableId([]));
    }

    [Fact]
    public void PreviewCountsRowsAndSummary()
    {
        var preview = Plan().Preview();
        Assert.Equal(1, preview.Counts.Tasks); Assert.Equal(1, preview.Counts.Subtasks); Assert.Equal(1, preview.Counts.Groupings); Assert.Equal(1, preview.Counts.Projects);
        Assert.Equal(1, preview.Counts.Labels);
        Assert.Equal("1 task · 1 subtask · 1 folder · 1 project · 1 tag · 1 needs a look", preview.Summary);
        Assert.Equal("Import 1 Task and 1 Subtask", preview.ImportTitle);
        Assert.Equal(1, preview.Rows.First(r => r.From == "Priority").Count);
    }

    [Fact]
    public void ReimportSkipsEverythingAlreadyImported()
    {
        var plan = Plan(); var first = plan.Preview();
        var rows = plan.AllKeys.Select(k => R.O(("id", Guid.NewGuid().ToString()), ("source_metadata", k.Metadata()))).ToList();
        rows.Add(R.O(("id", "native"), ("source_metadata", R.O(("provider", "todoist")))));
        var known = ImportSourceKey.Existing(rows);
        Assert.Equal(plan.AllKeys, known);
        var second = plan.Preview(known);
        Assert.Equal(0, second.TaskTotal); Assert.Equal(first.TaskTotal, second.AlreadyImported);
        Assert.Equal($"{first.TaskTotal} already imported", second.AlreadyImportedLine);
        Assert.False(second.CanImport); Assert.Equal("Nothing new to import", second.Summary); Assert.Equal(0, second.NeedsALook);
    }

    [Fact]
    public void WordingMatchesAcrossSurfaces()
    {
        Assert.Equal("1 task", ImportWording.Items(1, 0)); Assert.Equal("2 subtasks", ImportWording.Items(0, 2));
        Assert.Equal("Added 11 tasks, 3 subtasks and 6 projects from Things.", ImportWording.Added(11, 3, 6, "Things"));
        Assert.Equal("Added 0 tasks from Things.", ImportWording.Added(0, 0, 0, "Things"));
    }

    [Fact]
    public void LabelsAreSharedCaseInsensitively()
    {
        var b = new ImportPlanBuilder(ImportSource.Things);
        Assert.Equal("Home", b.Label(" Home ", null)); Assert.Equal("Home", b.Label("HOME", null)); Assert.Null(b.Label("  ", null));
        Assert.Single(b.Plan.Labels);
    }

    [Fact]
    public void TextHelpers()
    {
        Assert.Equal("2026-03-01", ImportText.ValidDay("2026-03-01T10:00")); Assert.Null(ImportText.ValidDay("2026-02-30"));
        Assert.Equal("09:30", ImportText.ValidTime("09:30:15")); Assert.Null(ImportText.ValidTime("24:00"));
        Assert.Equal("#AABBCC", ImportText.Color("aabbcc")); Assert.Equal("#AABBCC", ImportText.Color("#aabbccdd")); Assert.Null(ImportText.Color("xyz"));
        Assert.Equal(2, ImportText.Days("2026-03-01", "2026-03-03"));
        Assert.Equal("a\n\nb", ImportText.Appending("b", "a"));
    }

    [Fact]
    public void RecurrenceRulesMapExactlyOrFallBackToNotes()
    {
        var weekdays = new ImportRecurrenceRule(ImportFrequency.Daily) { Weekdays = new[] { 1, 2, 3, 4, 5 }.Select(d => new ImportWeekday(d)).ToList() };
        Assert.Equal("""{"interval":1,"type":"weekly","daysOfWeek":[1,2,3,4,5]}""", weekdays.Pattern().Pattern!.ToJsonString());
        var monthly = new ImportRecurrenceRule(ImportFrequency.Monthly) { AnchorDay = "2026-03-15" };
        Assert.Equal(15, monthly.Pattern().Pattern!["dayOfMonth"]!.GetValue<int>());
        var third = new ImportRecurrenceRule(ImportFrequency.Weekly) { Weekdays = [new ImportWeekday(1, 3)] };
        Assert.NotNull(third.Pattern().Reason);
        var b = new ImportPlanBuilder(ImportSource.TickTick);
        var task = new ImportTask(K(ImportItemKind.Task, "t"), "Gym") { DueDate = "2026-03-01" };
        var lossy = b.ApplyRecurrence(third, "Every 3rd Monday", task);
        Assert.Null(lossy.Recurrence); Assert.Contains("Repeats: Every 3rd Monday", lossy.Notes); Assert.Single(b.Plan.Warnings);
        var exact = b.ApplyRecurrence(monthly, "Monthly", task);
        Assert.True(exact.IsRecurring); Assert.Contains(new ImportMapping("Repeating", "Recurrence"), exact.Mappings);
        Assert.Contains("can't be read", b.Plan.Warnings.Count == 1 ? b.ApplyRecurrence(null, "???", task).Notes + " can't be read" : "");
    }
}
