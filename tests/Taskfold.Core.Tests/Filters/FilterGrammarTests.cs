using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of the grammar, boolean, search, assignment, name-pattern and grouping sections of FilterTests.swift.</summary>
public class FilterGrammarTests : FilterTestBase
{
    const string Me = "11111111-1111-4111-8111-111111111111", Other = "22222222-2222-4222-8222-222222222222";

    [Fact]
    public void QueryHeadingsUseAvailablePeopleWithoutRetargetingStoredIdentity()
    {
        var rule = FilterRule.Sections(FilterRule.Pred("assignee", Other), FilterRule.Pred("assignee", "others"), FilterRule.Pred("assigned", ""));
        var ctx = new FilterContext { People = { R.O(("id", Other), ("display_name", "Alex Smith")) } };
        List<TaskGrouping.Group> Groups(FilterContext c) => TaskGrouping.QueryGroups([], rule, "none", c, "2026-10-07", "UTC");
        var before = Groups(ctx);
        Assert.Equal(new[] { "1 · Assigned to Alex Smith", "2 · Assigned to others", "3 · Assigned tasks" }, before.Select(g => g.Name));
        ctx.People[0]["display_name"] = "Alex Renamed";
        Assert.Equal("1 · Assigned to Alex Renamed", Groups(ctx)[0].Name);
        Assert.Equal(before.Select(g => g.Id), Groups(ctx).Select(g => g.Id));
        Assert.Equal("1 · Assigned to unavailable collaborator", Groups(new FilterContext())[0].Name);
        Assert.Equal(rule, FilterRule.FromDocument(rule.Document()));
        Assert.Equal("assignee:" + Other + ", assignee:others, assigned", rule.Expression(ctx));
    }

    [Fact]
    public void SeparateQueriesParseInOrderWithQuotedCommasAndBooleanPrecedence()
    {
        var rule = Parse("search:\"One, two\", (p1 OR p2) & !assigned, date:tomorrow");
        Assert.Equal(FilterRule.Sections(FilterRule.Pred("search", "One, two"), FilterRule.And(FilterRule.Or(FilterRule.Pred("priority", "1"), FilterRule.Pred("priority", "2")), FilterRule.Not(FilterRule.Pred("assigned", ""))), FilterRule.Pred("planned_on", "tomorrow")), rule);
        RoundTrips(rule);
        foreach (var bad in new[] { ", today", "today,", "today,,overdue", "(today, overdue)", "NOT (today, overdue)", "today AND , p1", string.Join(",", Enumerable.Repeat("all", 21)) }) Fails(bad);
        Parse(string.Join(",", Enumerable.Repeat("all", 20)));
        foreach (var invalid in new[] { FilterRule.Sections(), FilterRule.Sections(FilterRule.Pred("all", "")), FilterRule.And(rule), FilterRule.Not(rule), FilterRule.Sections(rule, FilterRule.Pred("all", "")) })
            Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(invalid.Document()));
        Assert.Empty(Parse("date:today, date:tomorrow").CaptureDefaults(Ctx, "2026-10-07"));
        var capture = Parse("#Work & p1, #Work & p2").CaptureDefaults(Ctx, "2026-10-07");
        Assert.Equal("work-id", capture["project_id"]!.GetValue<string>()); Assert.Single(capture);
    }

    [Fact]
    public void SeparateQueryGroupsRetainOverlapEmptyListsStableKeysAndCompletionScope()
    {
        var rows = new[] { Task("open", ("priority", 1)), Task("done", ("priority", 1), ("completed", true)), Task("other", ("priority", 2)) };
        var rule = Parse("all, p1, completed, search:nothing, p1");
        var groups = TaskGrouping.QueryGroups(rows, rule, "none", Ctx, "2026-10-07", "UTC");
        Assert.Equal(new[] { new[] { "open", "other" }, new[] { "open" }, new[] { "done" }, Array.Empty<string>(), new[] { "open" } }, groups.Select(g => R.Ids(g.Tasks).ToArray()).ToArray());
        Assert.Equal(new[] { "1 · all", "2 · p1", "3 · completed", "4 · search:\"nothing\"", "5 · p1" }, groups.Select(g => g.Name));
        Assert.Equal(5, groups.Select(g => g.Id).Distinct().Count());
        var reordered = Parse("completed, p1, all, search:nothing, p1");
        var changed = TaskGrouping.QueryGroups(rows, reordered, "none", Ctx, "2026-10-07", "UTC");
        Assert.Equal(groups[2].Id, changed[0].Id); Assert.Equal(groups[0].Id, changed[2].Id);
        var included = TaskGrouping.QueryGroups(rows, rule, "none", Ctx, "2026-10-07", "UTC", includeCompleted: true);
        Assert.Equal(new[] { "open", "done" }, R.Ids(included[1].Tasks));
        Assert.Equal(5, TaskGrouping.QueryGroups([], rule, "priority", Ctx, "2026-10-07", "UTC").Count);
        var projectRule = Parse("#Work, inbox");
        var renamed = new FilterContext { Projects = { R.Named("work-id", "Renamed") } };
        Assert.Equal(TaskGrouping.QueryGroups([], projectRule, "none", renamed, "2026-10-07", "UTC").Select(g => g.Id), TaskGrouping.QueryGroups([], projectRule, "none", Ctx, "2026-10-07", "UTC").Select(g => g.Id));
    }

    [Fact]
    public void QuerySectionKeysAreContentAddressedAndOrdinalsDisambiguateDuplicates()
    {
        var rule = Parse("p1, p2, p1");
        var keys = rule.QuerySectionKeys;
        Assert.Equal(3, keys.Count);
        Assert.All(keys, k => Assert.Matches("^query:[0-9a-f]{64}:[0-9]+$", k));
        Assert.EndsWith(":0", keys[0]); Assert.EndsWith(":0", keys[1]); Assert.EndsWith(":1", keys[2]);
        Assert.Equal(keys[0][..^2], keys[2][..^2]);
        Assert.NotEqual(keys[0][..^2], keys[1][..^2]);
        Assert.Empty(Parse("p1").QuerySectionKeys);
        // Canonical JSON: keys sorted, slashes escaped like Foundation's sorted-keys encoder.
        Assert.Equal("{\"field\":\"priority\",\"op\":\"predicate\",\"value\":\"1\"}", FilterRule.CanonicalJson(FilterRule.Pred("priority", "1").ToJson()));
        Assert.Equal("{\"a\":\"x\\/y\\\"\\n\"}", FilterRule.CanonicalJson(new JsonObject { ["a"] = "x/y\"\n" }));
    }

    [Fact]
    public void SeparateQueryUnionKeepsIndependentSafeQueryWhenIdentityIsMissing()
    {
        var rows = new[] { Task("open", ("priority", 1)), Task("done", ("priority", 1), ("completed", true)) };
        var rule = Parse("p1, all, completed");
        Assert.Equal(new[] { "open", "done" }, R.Ids(rows.Where(r => rule.ResultMatches(r, Ctx, "2026-10-07", "UTC", true))));
        Assert.Equal(new[] { "open", "done" }, R.Ids(rows.Where(r => rule.ResultMatches(r, Ctx, "2026-10-07", "UTC"))));
        var noIdentity = Parse("NOT assignee:me, all");
        Assert.True(noIdentity.Matches(rows[0], "2026-10-07", "", [], "UTC"));
    }

    [Fact]
    public void AssignmentStatesAndMissingIdentityFailClosed()
    {
        var c = new FilterContext { UserId = Me };
        FilterRule Rule(string s) => Parse(s, c);
        var assigned = Rule("assigned"); var others = Rule("assigned to: others");
        var rows = new[] { Task("mine", ("assigned_to", Me)), Task("other", ("assigned_to", Other)), Task("none") };
        foreach (var (r, ids) in new[] { (assigned, new[] { "mine", "other" }), (others, new[] { "other" }), (FilterRule.Not(assigned), new[] { "none" }), (FilterRule.Not(others), new[] { "mine", "none" }) })
        {
            Assert.Equal(ids, R.Ids(rows.Where(t => r.Matches(t, "2026-10-07", Me, [], "UTC"))));
            Assert.Equal(r, FilterRule.FromDocument(r.Document()));
            Assert.Equal(r, Rule(r.Expression(c)));
            Assert.Empty(r.CaptureDefaults(c, "2026-10-07"));
        }
        foreach (var input in new[] { "assignee:me", "assigned to:others", "NOT assignee:me", "all OR assignee:others" })
            Assert.False(Rule(input).Matches(rows[2], "2026-10-07", "", [], "UTC"));
        Assert.Throws<FilterFailure>(() => FilterRule.FromJson(new JsonObject { ["op"] = "predicate", ["field"] = "assigned", ["value"] = "yes" }));
    }

    [Fact]
    public void NamedAssigneesResolveExactAcceptedCatalogAndRetainIdentity()
    {
        var id = Other;
        var c = new FilterContext
        {
            UserId = Me,
            People = { R.O(("id", id), ("display_name", "Alex Smith"), ("email", "alex@example.test")), R.O(("id", id), ("display_name", "Alex Smith")), R.O(("id", Me), ("display_name", "My Name")) },
        };
        foreach (var input in new[] { "assigned to:\"alex smith\"", "assigned to:alex@example.test", "assignee:\"Alex Smith\"", "assignee:" + id })
        {
            var r = Parse(input, c);
            Assert.Equal(FilterRule.Pred("assignee", id), r);
            Assert.Equal(r, Parse(r.Expression(c), new FilterContext { UserId = Me }));
        }
        Assert.Equal(FilterRule.Pred("assignee", "me"), Parse("assigned to:\"My Name\"", c));
        foreach (var input in new[] { "assigned to:\"Alex\"", "assigned to:\"Alex*\"", "assigned by:me", "assigned to:nobody", "assigned to:" }) Fails(input, c);
        c.People.Add(R.O(("id", "33333333-3333-4333-8333-333333333333"), ("display_name", "Alex Smith")));
        var ambiguous = Assert.Throws<FilterFailure>(() => Parse("assigned to:\"Alex Smith\"", c));
        Assert.True(ambiguous.NeedsPeopleDirectory);
        Assert.Equal(FilterRule.Pred("assignee", id), Parse("assigned to:alex@example.test", c));
    }

    [Fact]
    public void AssignedByUsesProvenanceCatalogAndFailsClosedWithoutIt()
    {
        string actor = "33333333-3333-4333-8333-333333333333", task1 = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", ev = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee", rowId = "rrrrrrrr-0000-4000-8000-000000000000".Replace("rrrrrrrr", "bbbbbbbb");
        JsonObject Row(string origin, JsonNode? actorId) => R.O(("id", rowId), ("task_id", task1), ("task_generation", AssignmentCatalog.LegacyGeneration), ("node_key", ""), ("node_path", new JsonArray()), ("event_id", ev),
            ("assignee_id", Me), ("active", true), ("origin", origin), ("actor_id", actorId), ("assigned_at", "2026-10-01T10:00:00Z"));
        var task = R.O(("id", task1), ("title", "t"), ("assigned_to", Me));
        var catalog = new AssignmentCatalog([Row("recorded", actor)]);
        var c = new FilterContext { UserId = Me, Assignments = catalog, People = { R.O(("id", actor), ("display_name", "Pat")) } };
        Assert.Equal("known", catalog.Resolution(task).Kind);
        Assert.True(Parse("assigned-by:" + actor, c).Matches(task, "2026-10-07", Me, [], "UTC", assignments: catalog));
        Assert.False(Parse("assigned-by:others", c).Matches(R.O(("id", task1), ("assigned_to", Me)), "2026-10-07", Me, [], "UTC", assignments: new AssignmentCatalog([Row("recorded", Me)])));
        Assert.True(Parse("assigned-by:others", c).Matches(task, "2026-10-07", Me, [], "UTC", assignments: catalog));
        Assert.False(Parse("assigned-by:unknown", c).Matches(task, "2026-10-07", Me, [], "UTC", assignments: catalog));
        var legacy = new AssignmentCatalog([Row("legacy", actor)]);
        Assert.True(Parse("assigned-by:unknown", c).Matches(task, "2026-10-07", Me, [], "UTC", assignments: legacy));
        var deleted = new AssignmentCatalog([Row("recorded", null)]);
        Assert.True(Parse("assigned-by:unknown", c).Matches(task, "2026-10-07", Me, [], "UTC", assignments: deleted));
        var pending = new AssignmentCatalog([Row("pending", actor)]);
        Assert.False(Parse("assigned-by:unknown", c).Matches(task, "2026-10-07", Me, [], "UTC", assignments: pending));
        Assert.False(Parse("NOT assigned-by:unknown", c).Matches(task, "2026-10-07", Me, [], "UTC", assignments: pending)); // unknown stays unknown under NOT
        Assert.False(Parse("assigned-by:me", c).Matches(task, "2026-10-07", Me, [], "UTC")); // no catalog: fail closed
        Assert.Throws<FilterFailure>(() => Parse("assigned-by:me", new FilterContext { UserId = Me }));
        Assert.Equal(AssignmentUnknown.Unavailable, new AssignmentCatalog(null).Resolution(task).Reason);
        Assert.Equal("unassigned", catalog.Resolution(R.O(("id", task1))).Kind);
        Assert.Equal("Assigned by Pat", Parse("assigned-by:" + actor, c).SectionTitle(c));
        Assert.Equal("Assigned by unavailable collaborator", Parse("assigned-by:" + actor, c).SectionTitle(new FilterContext()));
    }

    [Fact]
    public void NamePatternsAnchorFoldEscapeAndBoundWork()
    {
        foreach (var (name, pattern, expected) in new[] { ("Network", "*Work", true), ("Artwork admin", "*Work", false), ("HOMEoffice", "home*", true), ("Café meeting", "cafe*", true), ("Admin Work Calls", "*Work*", true), ("Urgent", "urgent*", true), ("Work*", "Work\\*", true), ("Working", "Work\\*", false), ("a\\b", "a\\\\b", true), ("abcd", "a**d", true), ("ab", "a?", false) })
            Assert.Equal(expected, FilterNamePattern.Matches(name, pattern));
        foreach (var value in new[] { "", " \n ", "abc\nxyz", new string('*', 121), "bad\\q", "bad\\" }) Assert.Throws<FilterFailure>(() => FilterNamePattern.Canonical(value));
        Assert.False(FilterNamePattern.Matches(new string('x', 401), "*"));
        Assert.False(FilterNamePattern.Matches(new string('a', 399) + "b", string.Concat(Enumerable.Repeat("*a", 59)) + "c"));
    }

    [Fact]
    public void NamePatternParserSeparatesLiteralIDsAndDynamicPatterns()
    {
        var literal = new FilterContext { Projects = { R.Named("literal", "Work*") }, Labels = { R.Named("star", "home*") } };
        foreach (var (input, field, value) in new[] { ("#*Work", "project_name", "*Work"), ("%home*", "label_name", "home*"), ("@home*", "label_name", "home*"), ("/*Work*", "section_name", "*Work*"), ("/Meetings", "section_name", "Meetings"), ("project matching:\"*Work Admin*\"", "project_name", "*Work Admin*"), ("label matching:\"AND*\"", "label_name", "AND*") })
        {
            var rule = Parse(input);
            Assert.Equal(FilterRule.Pred(field, value), rule);
            RoundTrips(rule);
            Assert.Empty(rule.CaptureDefaults(Ctx, "2026-10-07"));
        }
        Assert.Equal(FilterRule.Pred("project", "literal"), Parse("#\"Work*\"", literal));
        Assert.Equal(FilterRule.Pred("label", "star"), Parse("%\"home*\"", literal));
        Assert.Equal(FilterRule.Pred("project_tree", "work-id"), Parse("##Work"));
        foreach (var field in FilterNamePattern.Expressions.Keys)
            foreach (var value in new JsonNode?[] { null, 1, "" })
                Assert.Throws<FilterFailure>(() => FilterRule.FromJson(new JsonObject { ["op"] = "predicate", ["field"] = field, ["value"] = value?.DeepClone() }));
    }

    [Fact]
    public void NamePatternsRespectCatalogIdentityLegacyLabelsAndMissingReferencesUnderNegation()
    {
        var projects = new[] { new FilterReference("p", "Network") }; var sections = new[] { new FilterReference("s", "Work Calls") }; var labels = new[] { new FilterReference("l", "Homeoffice") };
        var row = Task("work", ("project_id", "p"), ("section_id", "s"), ("labels", R.A("l")));
        bool Check(string input, JsonObject t, FilterReference[]? p = null, FilterReference[]? s = null, FilterReference[]? l = null)
            => Parse(input).Matches(t, "2026-10-07", "owner", l ?? labels, "UTC", p ?? projects, s ?? sections);
        Assert.True(Check("#*Work & /*Calls & %home*", row));
        var legacy = row.Clone(); legacy["labels"] = R.A("Homeoffice"); Assert.True(Check("%home*", legacy));
        Assert.False(Check("!#*Work", row, []));
        Assert.False(Check("!/*", row, projects, []));
        Assert.False(Check("!%home*", row, projects, sections, []));
        Assert.False(Check("!#*Work | all", row, []));
    }

    [Fact]
    public void CommonFilterCorpusAndOperatorPrecedence()
    {
        var rows = new[] { Task("overdue", ("due_date", "2026-10-04")), Task("today", ("due_date", "2026-10-05"), ("priority", 1)), Task("later", ("due_date", "2026-10-06"), ("project_id", "work-id"), ("priority", 1)), Task("plain"), Task("waiting", ("labels", R.A("waiting"))) };
        foreach (var (expression, expected) in new[] { ("today OR overdue", new[] { "overdue", "today" }), ("project:Work AND p1", new[] { "later" }), ("no date AND NOT label:\"waiting\"", new[] { "plain" }), ("overdue OR today AND p1", new[] { "overdue", "today" }), ("(overdue OR today) AND p1", new[] { "today" }), ("next 2 days", new[] { "today", "later" }) })
        {
            var rule = Parse(expression);
            Assert.Equal(expected, R.Ids(rows.Where(r => Matches(rule, r))));
        }
    }

    [Fact]
    public void StableTargetsSurviveRenameAndRejectDeletionIncludingNegation()
    {
        var rule = Parse("project:Work AND NOT label:waiting");
        var renamed = new FilterContext { Projects = { R.Named("work-id", "Renamed") }, Labels = Ctx.Labels };
        rule.Validate(renamed); Assert.Equal(rule, Parse(rule.Expression(renamed), renamed));
        Assert.Throws<FilterFailure>(() => rule.Validate(new FilterContext { Projects = renamed.Projects }));
        Assert.Throws<FilterFailure>(() => FilterRule.Not(FilterRule.Pred("project", "missing")).Validate(Ctx));
    }

    [Fact]
    public void QuotedTargetsAndDuplicateNamesRoundTripWithoutRetargeting()
    {
        var weird = R.Named("weird-id", "Work \"A\" & (B)");
        var c = new FilterContext { Projects = { weird, R.Named("first", "Same"), R.Named("second", "Same") } };
        foreach (var id in new[] { "weird-id", "first", "second" }) { var rule = FilterRule.Pred("project", id); Assert.Equal(rule, Parse(rule.Expression(c), c)); }
        Fails("project:Same", c);
    }

    [Fact]
    public void MalformedExpressionsAndUntrustedDocumentsStayInvalid()
    {
        foreach (var expression in new[] { "", "today tomorrow", "today OR", "NOT", "(today", "today)", "p0", "next 0 days", "duration<=0", "deadline:2026-02-30", "assignee:nobody", "project:\"unclosed" }) Fails(expression);
        foreach (var document in new JsonNode[] { new JsonObject(), new JsonObject { ["version"] = 2, ["root"] = FilterRule.Pred("all", "").ToJson() }, new JsonObject { ["version"] = 1, ["root"] = new JsonObject { ["op"] = "all" } } })
            Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(document));
        Assert.Throws<FilterFailure>(() => FilterRule.FromJson(new JsonObject { ["op"] = "and", ["children"] = new JsonArray() }));
        Assert.Throws<FilterFailure>(() => FilterRule.FromJson(FilterRule.Pred("assignee", "not-an-id").ToJson()));
        Fails(string.Concat(Enumerable.Repeat("NOT ", 25)) + "today");
        Fails(new string('x', 4001));
        Fails(string.Join(" ", Enumerable.Repeat("all", 301)));
    }

    [Fact]
    public void DeadlinesAreIndependentAndUnknownEstimatesDoNotFitSmallWindow()
    {
        var row = Task("report", ("due_date", "2026-10-08"), ("deadline_date", "2026-10-05"), ("duration_minutes", 25));
        Assert.True(Matches(Parse("deadline:today AND duration<=25"), row));
        Assert.False(Matches(Parse("today"), row)); Assert.False(Matches(Parse("duration<=10"), row));
        Assert.False(Matches(Parse("duration<=25"), Task("unknown")));
        Assert.True(Matches(Parse("no estimate AND no deadline"), Task("unknown")));
        Assert.True(Matches(Parse("deadline:next7"), row));
    }

    [Fact]
    public void AssignmentUsesCurrentAccountAndCompletionHasExplicitOptIn()
    {
        Assert.True(Matches(Parse("assignee:me"), Task("mine", ("assigned_to", "owner"))));
        Assert.False(Matches(Parse("assignee:me"), Task("other", ("assigned_to", "other"))));
        Assert.True(Matches(Parse("assignee:unassigned"), Task("none")));
        Assert.True(Parse("completed OR today").IncludesCompletion);
        Assert.False(Parse("today").IncludesCompletion);
        var rule = Parse("completed");
        Assert.Equal(new[] { "done" }, R.Ids(new[] { Task("done", ("completed", true)), Task("open") }.Where(r => rule.ResultMatches(r, Ctx, "2026-10-05", "UTC"))));
        Assert.Equal(new[] { "open" }, R.Ids(new[] { Task("done", ("completed", true)), Task("open") }.Where(r => Parse("all").ResultMatches(r, Ctx, "2026-10-05", "UTC"))));
    }

    [Fact]
    public void FixedPlanFiltersFollowLocalDayWhileFloatingDatesStayPut()
    {
        var fixedTask = Task("fixed", ("due_date", "2026-10-05"), ("due_time", "00:30"), ("time_zone", "Europe/Copenhagen"), ("scheduled_at", "2026-10-04T22:30:00Z"));
        var rule = Parse("today");
        Assert.True(Matches(rule, fixedTask)); Assert.False(Matches(rule, fixedTask, zone: "America/New_York"));
        Assert.True(Matches(rule, Task("floating", ("due_date", "2026-10-05"), ("due_time", "00:30")), zone: "America/New_York"));
    }

    [Fact]
    public void CaptureDefaultsStayConservativeAcrossBooleanConditions()
    {
        var work = Parse("project:Work AND p1 AND today AND label:waiting");
        var defaults = work.CaptureDefaults(Ctx, "2026-10-05");
        Assert.Equal("work-id", defaults["project_id"]!.GetValue<string>()); Assert.Equal(1, defaults["priority"]!.GetValue<int>());
        Assert.Equal("2026-10-05", defaults["due_date"]!.GetValue<string>()); Assert.Equal("waiting", defaults["labels"]![0]!.GetValue<string>());
        Assert.Empty(Parse("today OR overdue").CaptureDefaults(Ctx, "2026-10-05"));
        Assert.False(Parse("duration<=25 AND next 7 days").CaptureDefaults(Ctx, "2026-10-05").ContainsKey("duration_minutes"));
        Assert.False(Parse("p1 AND p2").CaptureDefaults(Ctx, "2026-10-05").ContainsKey("priority"));
        var branch = Parse("(project:Work AND today) OR (project:Work AND overdue)").CaptureDefaults(Ctx, "2026-10-05");
        Assert.Single(branch); Assert.Equal("work-id", branch["project_id"]!.GetValue<string>());
        var section = Parse("section:\"Next steps\"").CaptureDefaults(Ctx, "2026-10-05");
        Assert.Equal("section-id", section["section_id"]!.GetValue<string>());
        Assert.Null(Parse("inbox").CaptureDefaults(Ctx, "2026-10-05")["project_id"]);
        Assert.Null(Parse("no date").CaptureDefaults(Ctx, "2026-10-05")["due_date"]);
        Assert.Equal("2026-10-09", Parse("due:2026-10-09").CaptureDefaults(Ctx, "2026-10-05")["due_date"]!.GetValue<string>());
        Assert.Equal("2026-10-05", Parse("deadline:today").CaptureDefaults(Ctx, "2026-10-05")["deadline_date"]!.GetValue<string>());
        var labels = Parse("label:waiting AND label:waiting").CaptureDefaults(Ctx, "2026-10-05");
        Assert.Single((JsonArray)labels["labels"]!);
    }

    [Fact]
    public void GroupingHasStableIDsAcrossProjectRenameAndUnknownDates()
    {
        var rows = new[] { Task("one", ("project_id", "work-id")), Task("two") };
        var before = TaskGrouping.Groups(rows, "project", Ctx.Projects);
        var after = TaskGrouping.Groups(rows, "project", [R.Named("work-id", "Renamed")]);
        Assert.Equal(before.Select(g => g.Id), after.Select(g => g.Id));
        Assert.Equal("Renamed", after.First(g => g.Id == "project:work-id").Name);
        Assert.Equal("No deadline", TaskGrouping.Groups(rows, "deadline", []).First().Name);
        Assert.Equal(new[] { "project:work-id", "project:none" }, before.Select(g => g.Id));
        Assert.Equal("Inbox", before[1].Name);
        var priority = TaskGrouping.Groups([Task("a", ("priority", 1)), Task("b")], "priority", []);
        Assert.Equal(new[] { "Priority 1", "No priority" }, priority.Select(g => g.Name));
        var dated = TaskGrouping.Groups([Task("a", ("due_date", "2026-10-06")), Task("b"), Task("c", ("due_date", "2026-10-05"))], "date", [], "UTC");
        Assert.Equal(new[] { "2026-10-05", "2026-10-06", "Unscheduled" }, dated.Select(g => g.Name));
        Assert.Equal("Tasks", TaskGrouping.Groups(rows, "none", [])[0].Name);
        Assert.Equal("Unavailable project", TaskGrouping.Groups([Task("x", ("project_id", "gone"))], "project", [])[0].Name);
    }

    [Fact]
    public void KeywordSearchUsesEveryWordAcrossTitleAndDescriptionWithInvariantFolding()
    {
        var rule = Parse("search: EMAIL cafe");
        var row = Task("Cafe meeting", ("description", "Send the email agenda"));
        Assert.True(Matches(rule, row));
        row["title"] = "CAFÉ MEETING"; Assert.True(Matches(rule, row));
        row["description"] = "Email goes here"; Assert.True(Matches(Parse("search: café email"), row));
        Assert.False(Matches(Parse("search: email missing"), row));
        row["description"] = ""; row["comments"] = new JsonArray(new JsonObject { ["text"] = "email" });
        Assert.False(Matches(rule, row));
        Assert.True(Matches(Parse("search: http"), Task("Read https://example.com")));
        Assert.False(Matches(FilterRule.Pred("search", "\u0301"), Task("Any title")));
        Assert.False(Matches(FilterRule.Pred("search", "email \u0301"), Task("Send email")));
    }

    [Fact]
    public void SearchQuotedOperatorWordsAndPunctuationKeepTheirLiteralMeaning()
    {
        foreach (var value in new[] { "AND OR NOT", "& | ! ( )", "quote \" and \\ path", "meeting,today", "send\nemail" })
        {
            var rule = FilterRule.Pred("search", value);
            Assert.Equal(rule, Parse(rule.Expression(Ctx)));
            Assert.True(Matches(rule, Task(value)), value);
        }
        foreach (var value in new[] { "\u0301", "email \u0301" })
        {
            var rule = FilterRule.Pred("search", value);
            Assert.Equal(rule, Parse(rule.Expression(Ctx)));
            Assert.False(Matches(rule, Task("Send email")));
        }
        Assert.Equal(FilterRule.Pred("search", "email \u0301"), Parse("search: email \u0301"));
        Assert.Equal(FilterRule.And(FilterRule.Pred("search", "AND"), FilterRule.Pred("no_labels", "")), Parse("search: \"AND\" & no labels"));
        Assert.Equal(FilterRule.Or(FilterRule.Pred("search", "OR"), FilterRule.Pred("recurring", "")), Parse("search:\"OR\" OR recurring"));
        Assert.Equal(FilterRule.Or(FilterRule.And(FilterRule.Pred("search", "send email"), FilterRule.Pred("priority", "1")), FilterRule.Pred("recurring", "")), Parse("search: send email & p1 | recurring"));
    }

    [Fact]
    public void SearchRejectsEmptyOverlongAndMalformedQueriesWithoutMergingSections()
    {
        foreach (var expression in new[] { "search:", "search:\"\"", "search: & today", "search: AND", "search:" + new string('x', 401), "search:\"unterminated" }) Fails(expression);
        Parse("search:" + new string('x', 400));
        Assert.Throws<FilterFailure>(() => FilterRule.FromJson(FilterRule.Pred("search", " \n\t").ToJson()));
        Assert.Throws<FilterFailure>(() => FilterRule.FromJson(FilterRule.Pred("search", string.Concat(Enumerable.Repeat("e\u0301", 201))).ToJson()));
        Assert.Throws<FilterFailure>(() => FilterRule.FromJson(new JsonObject { ["op"] = "predicate", ["field"] = "search", ["value"] = 1 }));
        Assert.Equal(FilterRule.Sections(FilterRule.Pred("today", ""), FilterRule.Pred("overdue", "")), Parse("today, overdue"));
    }

    [Fact]
    public void TimeLabelsAndRecurrenceAreIndependentMetadataConditions()
    {
        var plain = Task("plain"); var allDay = Task("day", ("due_date", "2026-10-05")); var timed = Task("timed", ("due_date", "2026-10-05"), ("due_time", "00:00:00"));
        var labelled = Task("labelled", ("labels", R.A("waiting-id"))); var repeating = Task("repeat", ("is_recurring", true), ("recurrence_pattern", new JsonObject { ["type"] = "daily" }));
        Assert.True(Matches(Parse("no time"), plain)); Assert.True(Matches(Parse("no time"), allDay)); Assert.False(Matches(Parse("no time"), timed));
        Assert.True(Matches(Parse("no labels"), plain)); Assert.False(Matches(Parse("no labels"), labelled));
        Assert.False(Matches(Parse("recurring"), plain)); Assert.True(Matches(Parse("recurring"), repeating));
        Assert.True(Matches(Parse("!recurring & !no time"), timed));
        Assert.False(Matches(Parse("!recurring"), repeating));
        foreach (var field in new[] { "recurring", "no_time", "no_labels" })
            foreach (var value in new JsonNode?[] { "unexpected", 1, false, null, new JsonObject(), new JsonArray() })
                Assert.Throws<FilterFailure>(() => FilterRule.FromJson(new JsonObject { ["op"] = "predicate", ["field"] = field, ["value"] = value?.DeepClone() }));
        Assert.Equal(FilterRule.Pred("priority", "4"), Parse("no priority"));
    }

    [Fact]
    public void ProjectAndLabelShorthandsKeepStableTargetsIncludingQuotedNames()
    {
        Assert.Equal(Parse("project:Work AND label:waiting"), Parse("#Work & %waiting"));
        Assert.Equal(Parse("project:Work AND label:waiting"), Parse("#Work & @waiting"));
        Assert.Equal(FilterRule.Pred("inbox", ""), Parse("#Inbox"));
        var weird = R.Named("weird", "A & B, OR");
        var c = new FilterContext { Projects = { weird }, Labels = { weird } };
        Assert.Equal(FilterRule.Or(FilterRule.Pred("project", "weird"), FilterRule.Pred("label", "weird")), Parse("#\"A & B, OR\" | %\"A & B, OR\"", c));
        var leading = R.Named("leading-mark", "\u0301Name");
        var lc = new FilterContext { Projects = { leading }, Labels = { leading } };
        foreach (var (prefix, field) in new[] { ("#", "project"), ("%", "label"), ("@", "label") })
        {
            var rule = Parse(prefix + "\"" + "\u0301Name" + "\"", lc);
            Assert.Equal(FilterRule.Pred(field, "leading-mark"), rule);
            Assert.Equal(rule, Parse(rule.Expression(lc), lc));
        }
        var r2 = Parse("#Work & !%waiting");
        var renamed = new FilterContext { Projects = { R.Named("work-id", "Renamed") }, Labels = Ctx.Labels };
        r2.Validate(renamed); Assert.Equal(r2, Parse(r2.Expression(renamed), renamed));
        Assert.Throws<FilterFailure>(() => r2.Validate(new FilterContext { Projects = renamed.Projects }));
        foreach (var expression in new[] { "#missing", "%missing", "#", "%", "@" }) Fails(expression);
    }

    [Fact]
    public void NewConditionsRoundTripWithoutInventingCaptureSettings()
    {
        var rule = Parse("search:\"send email\" & no time & no labels & recurring & #Work");
        RoundTrips(rule);
        var d = rule.CaptureDefaults(Ctx, "2026-10-05"); Assert.Single(d); Assert.Equal("work-id", d["project_id"]!.GetValue<string>());
        Assert.Empty(Parse("no time OR recurring").CaptureDefaults(Ctx, "2026-10-05"));
        Assert.Throws<FilterFailure>(() => FilterRule.FromDocument(new JsonObject { ["version"] = 1, ["root"] = FilterRule.Pred("future_field", "").ToJson() }));
    }

    [Fact]
    public void PriorityNumberAndKeywordForms()
    {
        foreach (var (input, p) in new[] { ("p1", "1"), ("P4", "4"), ("priority 2", "2"), ("priority=3", "3"), ("priority:1", "1"), ("no priority", "4") })
            Assert.Equal(FilterRule.Pred("priority", p), Parse(input));
        foreach (var bad in new[] { "priority", "priority 5", "priority 0", "priority=9", "priority=12", "p5", "priority 11" }) Fails(bad);
        Assert.Equal(FilterRule.Pred("completed", "true"), Parse("completed")); Assert.Equal(FilterRule.Pred("completed", "false"), Parse("OPEN"));
        Assert.Equal(FilterRule.Pred("today", ""), Parse("planned today")); Assert.Equal(FilterRule.Pred("overdue", ""), Parse("scheduled overdue"));
        Assert.Equal(FilterRule.Pred("duration_max", "30"), Parse("duration<=30"));
        Assert.Equal(FilterRule.Pred("no_estimate", ""), Parse("no estimate"));
        Assert.Equal(FilterRule.Pred("no_deadline", ""), Parse("no deadline"));
        Assert.Equal(FilterRule.Pred("deadline_overdue", ""), Parse("deadline:overdue"));
        Assert.Equal(FilterRule.Pred("deadline_before", "2026-10-08"), Parse("deadline-before:2026-10-08"));
        Assert.Equal(FilterRule.Pred("section", "section-id"), Parse("section:\"Next steps\""));
        Assert.Equal(FilterRule.Pred("section_name", "Next*"), Parse("/Next*"));
        Fails("\"all\""); // a quoted keyword is a target, not a condition
        Fails("bogus"); Fails("duration<=abc"); Fails("next abc days");
    }
}
