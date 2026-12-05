using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of FilterAssistanceTests, AbsoluteFilterDescriptionTests and FilterReviewSummaryTests.</summary>
public class FilterAssistanceTests
{
    static FilterContext Context() => new()
    {
        Projects = { R.Named("project-a", "Work", ("user_id", "owner")) }, Labels = { R.Named("label-a", "Focus") }, UserId = "owner", Collaborators = new(),
    };
    static JsonObject Row(string id, params (string, JsonNode?)[] f) => R.O([("id", id), .. f]);
    static bool Same(FilterRule a, FilterRule b) => Rec.Same(a.Document(), b.Document());

    [Fact]
    public void GeneratedGrammarUsesOrdinaryMatchingWithoutChangingTasks()
    {
        var c = Context(); var p = new FilterSuggestion("(today OR overdue) AND p1 AND open", c);
        var tasks = new[] { Row("today", ("due_date", "2026-11-05"), ("priority", 1)), Row("old", ("due_date", "2026-11-04"), ("priority", 1)), Row("later", ("due_date", "2026-11-06"), ("priority", 1)), Row("done", ("due_date", "2026-11-05"), ("priority", 1), ("completed", true)) };
        Assert.Equal(new[] { "today", "old" }, R.Ids(tasks.Where(t => p.Rule.ResultMatches(t, c, "2026-11-05", "UTC"))));
        Assert.True(Same(p.Rule, p.Revalidated(c).Rule));
    }

    [Fact]
    public void PriorityComparisonsMatchCanonicalPredicatesAndRejectOtherNumbers()
    {
        for (int level = 1; level <= 4; level++)
        {
            var canonical = new FilterSuggestion("p" + level, Context());
            foreach (var spelling in new[] { "priority=" + level, "priority:" + level, "PRIORITY=" + level, "priority " + level })
                Assert.True(Same(new FilterSuggestion(spelling, Context()).Rule, canonical.Rule), spelling);
        }
        foreach (var expression in new[] { "priority=0", "priority=5", "priority=-1", "priority=1.0", "priority=11", "priority=", "priority=1x", "priority 0", "priority 5", "priority 11", "priority", "\"priority=1\"" })
            Assert.Throws<FilterFailure>(() => new FilterSuggestion(expression, Context()));
        var c = Context(); var query = new FilterSuggestion("(today OR overdue) AND priority=1 AND open", c);
        Assert.True(query.Rule.ResultMatches(R.O(("due_date", "2032-04-04"), ("priority", 1)), c, "2032-04-05", "UTC"));
        Assert.False(query.Rule.ResultMatches(R.O(("due_date", "2032-04-04"), ("priority", 3)), c, "2032-04-05", "UTC"));
    }

    [Fact]
    public void KnownFieldPrefixesCanOmitColonWithoutChangingTheirStoredMeaning()
    {
        foreach (var (words, colon) in new[] { ("deadline today", "deadline:today"), ("project Work", "project:Work"), ("project-tree Work", "project-tree:Work"), ("date tomorrow", "date:tomorrow"), ("date before tomorrow", "date before:tomorrow"), ("time after 14:00", "time after:14:00"), ("created today", "created:today"), ("project matching W*", "project matching:W*"), ("label Focus", "label:Focus"), ("search \"priority 1\"", "search:\"priority 1\"") })
            Assert.True(Same(new FilterSuggestion(words, Context()).Rule, new FilterSuggestion(colon, Context()).Rule), words);
        foreach (var input in new[] { "project AND open", "deadline OR today", "search", "date before", "\"deadline today\"" })
            Assert.Throws<FilterFailure>(() => new FilterSuggestion(input, Context()));
    }

    [Fact]
    public void PlannedAndScheduledDateQualifiersRetainTheOriginalPlannedMeaning()
    {
        foreach (var day in new[] { "today", "overdue" })
        {
            var canonical = new FilterSuggestion(day, Context());
            foreach (var q in new[] { "planned", "scheduled" }) Assert.True(Same(new FilterSuggestion(q + " " + day, Context()).Rule, canonical.Rule));
        }
        var (c, today, rows, _) = Fixture();
        var proposal = new FilterSuggestion("open AND priority 1 AND (planned today OR overdue)", c);
        Assert.Equal(new[] { "today", "old" }, R.Ids(rows.Where(r => proposal.Rule.ResultMatches(r, c, today, "UTC"))));
        var literal = new FilterSuggestion("search:\"planned today priority 1\"", c);
        Assert.True(literal.Rule.ResultMatches(R.O(("title", "planned today priority 1"), ("priority", 4)), c, today, "UTC"));
        Assert.Throws<FilterFailure>(() => new FilterSuggestion("\"planned today\"", c));
    }

    [Fact]
    public void PriorityComparisonInsideQuotedTargetsAndSearchStaysLiteral()
    {
        var c = Context(); c.Projects.Add(R.Named("literal", "priority=1"));
        var project = new FilterSuggestion("project:\"priority=1\"", c);
        Assert.True(project.Rule.ResultMatches(R.O(("project_id", "literal"), ("priority", 4)), c, "2032-04-05", "UTC"));
        var search = new FilterSuggestion("search:\"priority=1\"", c);
        Assert.True(search.Rule.ResultMatches(R.O(("title", "Check priority=1"), ("priority", 4)), c, "2032-04-05", "UTC"));
        Assert.False(search.Rule.ResultMatches(R.O(("title", "Other work"), ("priority", 1)), c, "2032-04-05", "UTC"));
    }

    [Fact]
    public void MalformedOrOversizedOutputNeverBecomesAFilter()
    {
        foreach (var input in new[] { "", "today AND", "SELECT * FROM tasks", "```today```", "open\0", new string('x', 4001) }) Assert.Throws<FilterFailure>(() => new FilterSuggestion(input, Context()));
        _ = new FilterSuggestion("today\nAND\topen", Context());
    }

    [Fact]
    public void ProjectNameCannotRetargetToDifferentIdentity()
    {
        var c = Context(); var p = new FilterSuggestion("project:Work", c);
        var changed = Context(); changed.Projects[0]["id"] = "project-b";
        Assert.Throws<FilterFailure>(() => p.Revalidated(changed));
        changed = Context(); changed.Projects.Add(R.Named("other", "Work"));
        Assert.Throws<FilterFailure>(() => p.Revalidated(changed));
        changed = Context(); changed.Projects = new();
        Assert.Throws<FilterFailure>(() => p.Revalidated(changed));
    }

    [Fact]
    public void DuplicateIDsAndUnavailableProjectsRefusePreview()
    {
        var c = Context(); c.Projects.Add(c.Projects[0].Clone());
        Assert.Throws<FilterFailure>(() => new FilterSuggestion("project:project-a", c));
        c = Context(); c.Projects[0]["is_archived"] = true;
        Assert.Throws<FilterFailure>(() => new FilterSuggestion("project:project-a", c));
    }

    [Fact]
    public void WildcardScopesRequireNewPreviewWhenTheirTargetsChange()
    {
        var c = Context(); var p = new FilterSuggestion("#W*", c);
        var unrelated = Context(); unrelated.Projects.Add(R.Named("other", "Home"));
        p.Revalidated(unrelated);
        var changed = Context(); changed.Projects.Add(R.Named("other", "Workshop"));
        Assert.Throws<FilterFailure>(() => p.Revalidated(changed));
        changed = Context(); changed.Projects[0]["name"] = "Workshop";
        Assert.Throws<FilterFailure>(() => p.Revalidated(changed));
    }

    [Fact]
    public void PatternAvailabilityAndSectionParentChangesRequireReview()
    {
        var c = Context();
        var project = new FilterSuggestion("#W*", c);
        var changed = Context(); changed.Projects[0]["is_archived"] = true;
        Assert.Throws<FilterFailure>(() => project.Revalidated(changed));
        c.Sections = [R.Named("section", "Design", ("project_id", "project-a"))];
        var section = new FilterSuggestion("/D*", c);
        changed = Context(); changed.Sections = [R.Named("section", "Design", ("project_id", "other-project"))];
        Assert.Throws<FilterFailure>(() => section.Revalidated(changed));
    }

    [Fact]
    public void DescendantScopeAndLabelIdentityStayBound()
    {
        var c = Context(); c.Projects.Add(R.Named("child", "Child", ("parent_id", "project-a")));
        var tree = new FilterSuggestion("project-tree:Work", c);
        var changed = Context(); changed.Projects.Add(R.Named("child", "Child", ("parent_id", null)));
        Assert.Throws<FilterFailure>(() => tree.Revalidated(changed));
        var label = new FilterSuggestion("label:Focus", c);
        changed = Context(); changed.Labels[0]["id"] = "replacement";
        Assert.Throws<FilterFailure>(() => label.Revalidated(changed));
    }

    [Fact]
    public void KnownPeopleOnlyAndScopedRenameRefusal()
    {
        const string id = "11111111-1111-4111-8111-111111111111";
        var c = Context();
        Assert.Throws<FilterFailure>(() => new FilterSuggestion("assignee:" + id, c));
        c.People = [R.O(("id", id), ("display_name", "Amy"), ("project_id", "project-a"))];
        var p = new FilterSuggestion("assignee:Amy", c);
        var changed = Context(); changed.People = [R.O(("id", id), ("display_name", "Amy"), ("project_id", "other-project"))];
        Assert.Throws<FilterFailure>(() => p.Revalidated(changed));
        changed = Context(); changed.People = [R.O(("id", id), ("display_name", "A different person"), ("project_id", "project-a"))];
        Assert.Throws<FilterFailure>(() => p.Revalidated(changed));
        _ = new FilterSuggestion("assignee:me", c);
    }

    [Fact]
    public void PeopleReadsAreRequestedOnlyForDirectoryDependentQueries()
    {
        var c = Context();
        foreach (var query in new[] { "today AND p1", "inbox", "assigned", "assignee:me", "assignee:unassigned" }) Assert.False(new FilterSuggestion(query, c).NeedsPeopleDirectory, query);
        Assert.True(new FilterSuggestion("assignee:A*", c).NeedsPeopleDirectory);
        var e = Assert.Throws<FilterFailure>(() => new FilterSuggestion("assignee:Amy", c));
        Assert.True(e.NeedsPeopleDirectory);
    }

    [Fact]
    public void KnownEmailWithFallbackNameRemainsAnExactTarget()
    {
        var c = Context();
        c.People = [R.O(("id", "11111111-1111-4111-8111-111111111111"), ("display_name", "amy@example.test"), ("email", "amy@example.test"), ("display_name_is_fallback", true), ("project_id", "project-a"))];
        var p = new FilterSuggestion("assignee:amy@example.test", c);
        Assert.True(p.NeedsPeopleDirectory);
        p.Revalidated(c);
        var changed = Context(); changed.People = [R.O(("id", "22222222-2222-4222-8222-222222222222"), ("display_name", "amy@example.test"), ("email", "amy@example.test"), ("display_name_is_fallback", true), ("project_id", "project-a"))];
        Assert.Throws<FilterFailure>(() => p.Revalidated(changed));
    }

    [Fact]
    public void RelativeDatePreferencesStayReviewed()
    {
        var c = Context(); var p = new FilterSuggestion("date:\"next week\"", c);
        var changed = Context(); changed.DatePreferences = new FilterDatePreferences(3);
        Assert.Throws<FilterFailure>(() => p.Revalidated(changed));
        new FilterSuggestion("p1", c).Revalidated(changed);
    }

    [Fact]
    public void AsyncInputFenceDistinguishesHydrationAndExactAuthoredChanges()
    {
        var c = Context();
        Assert.True(FilterSuggestion.SameInputs(c, c));
        var changed = Context(); changed.Collaborators = null;
        Assert.False(FilterSuggestion.SameInputs(c, changed));
        changed = Context(); changed.Projects[0]["extension"] = true;
        Assert.False(FilterSuggestion.SameInputs(c, changed));
        changed = Context(); changed.UserId = "other";
        Assert.False(FilterSuggestion.SameInputs(c, changed));
    }

    [Fact]
    public void CancelledAndSupersededRunsCannotReturn()
    {
        var run = new FilterAssistanceRun("");
        var old = run.Begin()!.Value; run.Stop(); Assert.False(run.Accepts(old));
        var current = run.Begin()!.Value; Assert.False(run.Accepts(old)); Assert.True(run.Accepts(current));
        run.Close(); Assert.False(run.Accepts(current)); Assert.Null(run.Begin());
    }

    // ---- Local description oracle (the system model is not ported) ----

    static (FilterContext, string, List<JsonObject>, List<(string Goal, string[] Expected, string Correct, string Incorrect)>) Fixture()
    {
        var today = "2032-04-05"; var c = Context();
        c.Projects.Add(R.Named("child-project", "Workshop", ("parent_id", "project-a"), ("user_id", "owner")));
        var rows = new List<JsonObject>
        {
            Row("today", ("project_id", "project-a"), ("due_date", today), ("deadline_date", "2032-04-06"), ("priority", 1)),
            Row("old", ("project_id", "project-a"), ("due_date", "2032-04-04"), ("priority", 1)),
            Row("deadline", ("project_id", "project-a"), ("due_date", "2032-04-06"), ("deadline_date", today), ("priority", 1)),
            Row("low", ("due_date", today), ("priority", 3)),
            Row("done", ("project_id", "project-a"), ("due_date", today), ("priority", 1), ("completed", true)),
            Row("child-project-task", ("project_id", "child-project"), ("due_date", "2032-04-06"), ("priority", 1)),
            Row("old-low", ("due_date", "2032-04-04"), ("priority", 3)),
            Row("future-low", ("due_date", "2032-04-06"), ("priority", 3)),
            Row("done-low", ("due_date", today), ("priority", 3), ("completed", true)),
            Row("deadline-low", ("due_date", "2032-04-08"), ("deadline_date", "2032-04-06"), ("priority", 3)),
            Row("deadline-done", ("due_date", "2032-04-08"), ("deadline_date", "2032-04-06"), ("priority", 1), ("completed", true)),
        };
        var cases = new List<(string, string[], string, string)>
        {
            ("Show open priority 1 tasks planned today or overdue", ["today", "old"], "(today OR overdue) AND p1 AND open", "today OR overdue OR p1"),
            ("Show tasks with a deadline today", ["deadline"], "deadline:today", "today"),
            ("Show unfinished tasks in project Work", ["today", "old", "deadline"], "project:\"Work\" AND open", "project-tree:\"Work\" AND open"),
            ("Find unfinished priority 3 tasks planned for today", ["low"], "today AND p3 AND open", "today AND p1 AND open"),
            ("Find open work in project Work, including its subprojects", ["today", "old", "deadline", "child-project-task"], "project-tree:\"Work\" AND open", "project:\"Work\" AND open"),
            ("Find unfinished priority 3 tasks planned for tomorrow", ["future-low"], "date:tomorrow AND p3 AND open", "date:tomorrow AND p1 AND open"),
            ("Show completed priority 3 tasks", ["done-low"], "completed AND p3", "open AND p3"),
            ("Find open priority 1 tasks planned tomorrow in project Work and its child projects", ["deadline", "child-project-task"], "date:tomorrow AND p1 AND project-tree:Work AND open", "date:tomorrow AND p1 AND project:Work AND open"),
            ("Show open tasks in project Work, excluding those planned today", ["old", "deadline"], "project:Work AND open AND NOT today", "project:Work AND open AND today"),
            ("Show open tasks planned today with priority 1 or priority 3", ["today", "low"], "today AND (p1 OR p3) AND open", "today AND p1 AND open"),
            ("Find open priority 1 tasks with a deadline tomorrow", ["today"], "deadline:tomorrow AND p1 AND open", "date:tomorrow AND p1 AND open"),
            ("Show open tasks planned before today", ["old", "old-low"], "date before:today AND open", "deadline before:today AND open"),
        };
        return (c, today, rows, cases);
    }

    [Fact]
    public void QualityOracleDistinguishesPlannedDateDeadlineAndExactProject()
    {
        var (c, today, rows, cases) = Fixture();
        foreach (var (goal, expected, correct, incorrect) in cases)
        {
            var intended = new FilterSuggestion(correct, c); var wrong = new FilterSuggestion(incorrect, c);
            Assert.Equal(expected, R.Ids(rows.Where(r => intended.Rule.ResultMatches(r, c, today, "UTC"))));
            Assert.NotEqual(expected, R.Ids(rows.Where(r => wrong.Rule.ResultMatches(r, c, today, "UTC"))));
        }
    }

    [Fact]
    public void LocalDescriptionsMatchFullSemanticOracleWithoutInference()
    {
        var (c, today, rows, cases) = Fixture();
        foreach (var (goal, expected, _, _) in cases)
        {
            var text = LocalFilterDescription.Expression(goal);
            Assert.NotNull(text);
            var suggestion = new FilterSuggestion(text!, c);
            Assert.Equal(expected, R.Ids(rows.Where(r => suggestion.Rule.ResultMatches(r, c, today, "UTC"))));
        }
    }

    [Fact]
    public void CompleteParaphrasesStayLocalAndPreserveEveryCondition()
    {
        var (c, today, rows, _) = Fixture();
        foreach (var (goal, expected) in new[] { ("Only the highest priority unfinished tasks scheduled for the current day or earlier", new[] { "today", "old" }), ("Anything unfinished under Work, also looking in nested projects", new[] { "today", "old", "deadline", "child-project-task" }), ("Finished items marked priority three", new[] { "done-low" }) })
        {
            var text = LocalFilterDescription.Expression(goal); Assert.NotNull(text);
            var suggestion = new FilterSuggestion(text!, c);
            Assert.Equal(expected, R.Ids(rows.Where(r => suggestion.Rule.ResultMatches(r, c, today, "UTC"))));
        }
    }

    [Fact]
    public void LocalDescriptionRefusesUnknownOrAmbiguousWording()
    {
        foreach (var goal in new[] { "", "Make me a sandwich", "Open tasks or completed tasks", "Open tasks planned after 2032-04-04 approximately", "tasks with priority 7", "Tasks in project", "Tasks containing unquoted", "Tasks assigned by unassigned", "Open tasks with an estimate of 3 weeks" })
            Assert.Null(LocalFilterDescription.Expression(goal));
        Assert.Equal("open", LocalFilterDescription.Expression("unfinished"));
        Assert.Equal("(open AND p1)", LocalFilterDescription.Expression("Please show me open tasks with priority 1."));
        Assert.Equal("inbox", LocalFilterDescription.Expression("in the inbox"));
        Assert.Equal("(NOT no estimate AND NOT duration<=59)", LocalFilterDescription.Expression("with an estimate of at least one hour")); // single atom keeps its own grouping
        Assert.Equal("assigned-by:me", LocalFilterDescription.Expression("assigned by me"));
        Assert.Equal("assignee:\"Amy\"", LocalFilterDescription.Expression("assigned to Amy"));
        Assert.Equal("label:\"Focus\"", LocalFilterDescription.Expression("with label Focus"));
        Assert.Equal("section:\"Design\"", LocalFilterDescription.Expression("in section Design"));
        Assert.Equal("duration<=30", LocalFilterDescription.Expression("estimated at most 30 minutes"));
        Assert.Equal("duration<=29", LocalFilterDescription.Expression("estimated under 30 minutes"));
        Assert.Null(LocalFilterDescription.Expression("estimated at least 200 hours"));
        Assert.Equal("(date:\"today\" OR overdue)", LocalFilterDescription.Expression("planned today or earlier"));
        Assert.Equal("overdue", LocalFilterDescription.Expression("planned overdue"));
    }

    // ---- Absolute dates ----

    static FilterContext AbsoluteContext() => new() { Projects = { R.Named("work", "Work", ("user_id", "owner")), R.Named("literal", "2032-04-05", ("user_id", "owner")) }, UserId = "owner", Collaborators = new() };
    static List<JsonObject> AbsoluteRows() => [
        Row("planned", ("due_date", "2032-04-05"), ("deadline_date", "2032-04-06"), ("priority", 1), ("project_id", "work")),
        Row("deadline", ("due_date", "2032-04-04"), ("deadline_date", "2032-04-05")),
        Row("later", ("due_date", "2032-04-06"), ("deadline_date", "2032-04-08"), ("priority", 3)),
        Row("missing"), Row("done", ("due_date", "2032-04-05"), ("completed", true))];
    static List<string> AbsMatches(string goal, List<JsonObject>? rows = null)
    {
        var c = AbsoluteContext();
        var text = LocalFilterDescription.Expression(goal); Assert.NotNull(text);
        var value = new FilterSuggestion(text!, c);
        return R.Ids((rows ?? AbsoluteRows()).Where(r => value.Rule.ResultMatches(r, c, "2040-01-01", "UTC")));
    }

    [Fact]
    public void ExactPlannedAndDeadlineDatesStayDistinctAndAbsolute()
    {
        Assert.Equal(new[] { "planned" }, AbsMatches("Open tasks planned on 2032-04-05"));
        Assert.Equal(new[] { "deadline" }, AbsMatches("Tasks with a deadline on 2032-04-05"));
        Assert.Equal(new[] { "done" }, AbsMatches("Completed tasks scheduled for 2032-04-05."));
        var expression = LocalFilterDescription.Expression("Tasks planned on 2032-04-05")!;
        Assert.True(Same(new FilterSuggestion("date:\"2032-04-05\"", AbsoluteContext()).Rule, new FilterSuggestion(expression, AbsoluteContext()).Rule));
    }

    [Fact]
    public void BeforeAndAfterAreStrictAndExcludeUndatedWork()
    {
        Assert.Equal(new[] { "deadline" }, AbsMatches("Tasks planned before 2032-04-05"));
        Assert.Equal(new[] { "later" }, AbsMatches("Tasks scheduled after 2032-04-05"));
        Assert.Equal(new[] { "deadline" }, AbsMatches("Tasks with a deadline before 2032-04-06"));
        Assert.Equal(new[] { "later" }, AbsMatches("Tasks with a deadline after 2032-04-06"));
    }

    [Fact]
    public void AbsoluteDatesComposeWithoutDroppingOtherConditions()
    {
        Assert.Equal(new[] { "planned" }, AbsMatches("Open priority 1 tasks planned after 2032-04-04 and with a deadline before 2032-04-07 and in project \"Work\""));
        Assert.Equal(new[] { "deadline", "later" }, AbsMatches("Open tasks planned on 2032-04-04 or 2032-04-06"));
        Assert.Equal(new[] { "deadline", "later", "missing" }, AbsMatches("Open tasks excluding those planned on 2032-04-05"));
        Assert.Null(LocalFilterDescription.Expression("Open tasks planned after 2032-04-04 approximately"));
    }

    [Fact]
    public void LeapDaysRequireExactCompleteAsciiGregorianDates()
    {
        foreach (var value in new[] { "2032-02-29", "2000-02-29", "2032-12-31", "2033-01-01" }) Assert.NotNull(LocalFilterDescription.Expression("Tasks planned on " + value));
        foreach (var value in new[] { "2031-02-29", "2100-02-29", "2032-04-31", "2032-00-01", "2032-13-01", "2032-01-00", "0000-01-01", "2032-4-05", "32-04-05", "2032/04/05", "٢٠٣٢-٠٤-٠٥", "2032-04-05T10:00:00Z", "2032-04-05UTC", "\"2032-04-05\"" })
        {
            Assert.Null(LocalFilterDescription.Expression("Tasks planned on " + value));
            Assert.Null(LocalFilterDescription.Expression("Tasks with a deadline after " + value));
        }
    }

    [Fact]
    public void QuotedDateLikeNamesAndSearchRemainLiteral()
    {
        var rows = new List<JsonObject> { Row("text", ("title", "Discuss 2032-04-05"), ("project_id", "literal")), Row("date", ("due_date", "2032-04-05")) };
        Assert.Equal(new[] { "text" }, AbsMatches("Tasks containing \"2032-04-05\"", rows));
        Assert.Equal(new[] { "text" }, AbsMatches("Tasks in project \"2032-04-05\"", rows));
    }

    // ---- Review summaries ----

    static readonly FilterContext Rc = new() { Projects = { R.Named("p", "Work") }, UserId = "owner", Collaborators = new() };
    static FilterRule Rule(string e) => new FilterSuggestion(e, Rc).Rule;

    [Fact]
    public void LongTaskSummaryExplainsTheGuardedLowerBound()
    {
        var text = LocalFilterDescription.Expression("Open tasks taking at least one hour")!;
        Assert.Equal("All of: (Unfinished tasks); (Estimate at least 1 hour)", Rule(text).ReviewSummary(Rc, false));
        var strict = LocalFilterDescription.Expression("Open tasks taking more than one hour")!;
        Assert.Equal("All of: (Unfinished tasks); (Estimate at least 61 minutes)", Rule(strict).ReviewSummary(Rc, false));
    }

    [Fact]
    public void AnUnguardedNegatedMaximumNeverPretendsMissingEstimatesAreLong()
    {
        var unguarded = Rule("NOT duration<=59"); var guarded = Rule("NOT no estimate AND NOT duration<=59");
        var unknown = R.O(("id", "missing")); var longTask = R.O(("id", "known"), ("duration_minutes", 60));
        Assert.True(unguarded.ResultMatches(unknown, Rc, "2032-04-05", "UTC"));
        Assert.False(guarded.ResultMatches(unknown, Rc, "2032-04-05", "UTC"));
        Assert.True(guarded.ResultMatches(longTask, Rc, "2032-04-05", "UTC"));
        Assert.Equal("Not: (Estimate at most 59 minutes)", unguarded.ReviewSummary(Rc, true));
        Assert.Equal("Estimate at least 1 hour", guarded.ReviewSummary(Rc, true));
        var different = FilterRule.And(FilterRule.Not(FilterRule.Pred("no_estimate", "")), FilterRule.Pred("duration_max", "59"));
        Assert.Equal("All of: (Has an estimate); (Estimate at most 59 minutes)", different.ReviewSummary(Rc, true));
    }

    [Fact]
    public void DefaultCompletionVisibilityBelongsToEachOrderedList()
    {
        var lists = FilterRule.Sections(FilterRule.Pred("completed", "true"), FilterRule.Pred("project", "p"));
        Assert.Equal("List 1: (Completed tasks); List 2: (Unfinished tasks only. In project “Work”)", lists.ReviewSummary(Rc, false));
        Assert.Equal("List 1: (Completed tasks); List 2: (In project “Work”)", lists.ReviewSummary(Rc, true));
        Assert.Equal("Unfinished tasks", FilterRule.Pred("all", "").ReviewSummary(Rc, false));
    }

    [Fact]
    public void BooleanAlternativesAndExclusionsStayExplicit()
    {
        var union = Rule("open AND (p1 OR p3) AND NOT today");
        Assert.Equal("All of: (Unfinished tasks); (Any of: (Priority 1); (Priority 3)); (Not: (Planned today))", union.ReviewSummary(Rc, false));
        Assert.NotEqual(union.ReviewSummary(Rc, false), Rule("open AND p1 AND p3 AND NOT today").ReviewSummary(Rc, false));
    }

    [Fact]
    public void DateSourcesAndStrictBoundariesAreDistinct()
    {
        foreach (var (field, title) in new[] { ("planned_before", "Planned before"), ("planned_after", "Planned after"), ("deadline_before_day", "Deadline before"), ("deadline_after", "Deadline after"), ("effective_due_on", "Effective due date on"), ("planned_time_before", "Planned time before"), ("created_after", "Created after") })
            Assert.Equal(title + " “tomorrow”", FilterRule.Pred(field, "tomorrow").ReviewSummary(Rc, true));
        Assert.Equal("Planned date in a 3-day window including today", FilterRule.Pred("planned_next_days", "3").ReviewSummary(Rc, true));
        Assert.Equal("Deadline in the previous 3 days, excluding today", FilterRule.Pred("deadline_past_days", "3").ReviewSummary(Rc, true));
    }

    [Fact]
    public void LiteralTargetsAndStoredExpressionsRemainExact()
    {
        foreach (var name in new[] { "Café", "Café", "Work OR all", "Work“ (priority 1)" })
        {
            var c = new FilterContext { Projects = { R.Named("p", name) }, UserId = "owner" };
            var exact = FilterRule.Pred("project", "p"); var tree = FilterRule.Pred("project_tree", "p");
            var before = FilterRule.CanonicalJson(tree.Document()); var expression = tree.Expression(c);
            Assert.Equal($"In project “{name}”", exact.ReviewSummary(c, true));
            Assert.Equal($"In project “{name}” and its subprojects", tree.ReviewSummary(c, true));
            Assert.Equal(before, FilterRule.CanonicalJson(tree.Document()));
            Assert.Equal(expression, tree.Expression(c));
        }
    }

    [Fact]
    public void PeopleUseAvailableNamesWithoutExposingStoredIdentifiers()
    {
        const string id = "a8100000-0000-4000-8000-000000000001";
        var c = new FilterContext { UserId = "owner", People = { R.O(("id", id), ("display_name", "Morgan")) } };
        Assert.Equal("Assigned to Morgan", FilterRule.Pred("assignee", id).ReviewSummary(c, true));
        Assert.DoesNotContain(id, FilterRule.Pred("assigned_by", id).ReviewSummary(c, true));
    }

    [Fact]
    public void StoredSelfReferencesRemainMeWithoutAPeopleDirectory()
    {
        const string id = "a8100000-0000-4000-8000-000000000001";
        var c = new FilterContext { UserId = id, Assignments = new AssignmentCatalog([]) };
        foreach (var (field, value, expected) in new[] { ("assignee", id, "Assigned to me"), ("assigned_by", id, "Assigned by me"), ("assigned_by", id.ToUpperInvariant(), "Assigned by me") })
        {
            var rule = FilterRule.Pred(field, value);
            rule.Validate(c);
            Assert.Equal(expected, rule.ReviewSummary(c, true));
            Assert.DoesNotContain(id, rule.ReviewSummary(c, true));
        }
    }

    [Fact]
    public void ExactAssigneeComparisonIsNotSilentlyNormalizedByItsSummary()
    {
        const string id = "a8100000-0000-4000-8000-000000000001";
        var c = new FilterContext { UserId = id };
        var rule = FilterRule.Pred("assignee", id.ToUpperInvariant());
        Assert.False(rule.ResultMatches(R.O(("id", "task"), ("assigned_to", id)), c, "2032-04-05", "UTC"));
        Assert.NotEqual("Assigned to me", rule.ReviewSummary(c, true));
    }

    [Fact]
    public void EveryCurrentPredicateHasAPlainLanguagePresentation()
    {
        foreach (var field in FilterRule.Fields)
        {
            var value = field == "duration_max" ? "30" : field == "completed" ? "false" : "1";
            var summary = FilterRule.Pred(field, value).ReviewSummary(Rc, true);
            Assert.False(summary.StartsWith("Condition “"), field);
            Assert.NotEmpty(summary);
        }
    }

    [Fact]
    public void UnknownPresentationKeepsBothFieldAndValue()
        => Assert.Equal("Condition “future-condition”: “preserve this value”", FilterRule.Pred("future-condition", "preserve this value").ReviewSummary(Rc, true));
}
