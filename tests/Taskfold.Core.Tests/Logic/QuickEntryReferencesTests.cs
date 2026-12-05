using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.QT;

namespace Taskfold.Core.Tests;

public class QuickEntryReferencesTests
{
    static JsonObject R(string id, string name, string project = "") => J($$"""{"id":"{{id}}","name":"{{name}}","project_id":"{{project}}"}""");
    static JsonObject Person(string id, string name, string status = "accepted") => J($$"""{"id":"{{id}}","display_name":"{{name}}","status":"{{status}}"}""");
    static QuickEntryContext Ctx() => new()
    {
        Projects = [R("work", "Client Work"), R("home", "Home")],
        Sections = [R("next", "Next steps", "work"), R("home-next", "Next steps", "home")],
        Labels = [R("client-label", "Client notes")],
        Members = new() { ["work"] = [Person("alex", "Alex Morgan"), Person("self", "Morgan Lee")] },
        CurrentUser = "self",
    };
    static QuickEntry P(string text, QuickEntryContext? ctx = null, ISet<string>? disabled = null, string day = "2026-10-05")
        => new(text, Civil.WallTime(Civil.Parse(day)!.Value, 0, 0, TimeZoneInfo.Utc)!.Value, TimeZoneInfo.Utc, disabled, ctx ?? Ctx());
    static string[] Strs(JsonNode? n) => ((JsonArray)n!).Select(Row.TextOf).ToArray();

    [Fact]
    public void OfflineMemberSectionReferencesCarryIntoMoreOptions()
    {
        var ctx = new QuickEntryContext
        {
            Projects = [J("""{"id":"shared","user_id":"other-owner","name":"Section recovery QA 12 Oct"}""")],
            Sections = [J("""{"id":"offline-section","user_id":"member","project_id":"shared","name":"Offline launch section"}""")],
            CurrentUser = "member",
        };
        var parsed = new QuickEntry("Offline section task recovery proof #\"Section recovery QA 12 Oct\" /\"Offline launch section\" p2 ~45m", DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc, null, ctx);
        var expanded = parsed.Applying(new JsonObject());
        Assert.Equal("Offline section task recovery proof", expanded.StrOr("title"));
        Assert.Equal("shared", expanded.StrOr("project_id")); Assert.Equal("offline-section", expanded.StrOr("section_id"));
        Assert.Equal(45, expanded.Int("duration_minutes")); Assert.Equal(2, Row.Priority(expanded));
    }

    [Fact]
    public void QuotedReferencesAndPlanningResolveTogether()
    {
        var parsed = P("Draft proposal #\"Client Work\" /\"Next steps\" +Alex @\"Client notes\" tomorrow p2 ~25m {2026-10-09}");
        Assert.Equal("Draft proposal", parsed.Title);
        Assert.True(IsStr(Upd(parsed, "project_id"), "work")); Assert.True(IsStr(Upd(parsed, "section_id"), "next")); Assert.True(IsStr(Upd(parsed, "assigned_to"), "alex"));
        Assert.Equal(["Client notes"], Strs(Upd(parsed, "labels")));
        Assert.True(IsStr(Upd(parsed, "due_date"), "2026-10-06")); Assert.True(IsNum(Upd(parsed, "duration_minutes"), 25)); Assert.True(IsStr(Upd(parsed, "deadline_date"), "2026-10-09"));
        Assert.Empty(parsed.Warnings);
        Assert.Equal(["client-label"], Strs(parsed.Applying(NewTask("self"))["labels"]));
    }

    [Fact]
    public void UnknownExplicitTargetsCannotTurnIntoPlanningFields()
    {
        var parsed = new QuickEntry("Write #project:tomorrow /p1 +tomorrow", DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc, null, Ctx());
        Assert.Equal("Write #project:tomorrow /p1 +tomorrow", parsed.Title); Assert.Empty(parsed.Updates); Assert.NotEmpty(parsed.Warnings);
    }

    [Fact]
    public void ProjectLabelCollisionRequiresExplicitChoiceAndLegacyLabelsRemain()
    {
        var ctx = Ctx(); ctx.Labels.Add(R("home-label", "Home"));
        var collision = P("Tidy #Home", ctx);
        Assert.Equal("Tidy #Home", collision.Title); Assert.Empty(collision.Updates); Assert.Single(collision.Warnings);
        var explicitEntry = P("Tidy #project:Home @Home #errands %mail", ctx);
        Assert.Equal("Tidy", explicitEntry.Title); Assert.True(IsStr(Upd(explicitEntry, "project_id"), "home"));
        Assert.Equal(["Home", "errands", "mail"], Strs(Upd(explicitEntry, "labels")));
    }

    [Fact]
    public void AmbiguousOrMultipleProjectsNeverChooseFirst()
    {
        var ctx = Ctx(); ctx.Projects.Add(R("work-2", "Client Work"));
        var duplicate = P("Write #\"Client Work\" /\"Next steps\" +Alex", ctx);
        Assert.Empty(duplicate.Updates); Assert.NotEmpty(duplicate.Warnings);
        Assert.Empty(P("Write #\"Client Work\" #Home").Updates);
    }

    [Fact]
    public void SectionsAreScopedToTheSelectedProject()
    {
        var ctx = Ctx(); ctx.CurrentProject = "home";
        Assert.True(IsStr(Upd(P("Tidy /\"Next steps\"", ctx), "section_id"), "home-next"));
        var noProject = P("Tidy /\"Next steps\"");
        Assert.Null(Upd(noProject, "section_id")); Assert.NotEmpty(noProject.Warnings);
    }

    [Fact]
    public void AssigneesAreScopedAndAmbiguousNamesOrPendingInvitesStayLiteral()
    {
        var ctx = Ctx(); ctx.CurrentProject = "work";
        Assert.True(IsStr(Upd(P("Draft +me", ctx), "assigned_to"), "self"));
        ctx.Members["work"].Add(Person("alex-2", "Alex Chen"));
        ctx.Members["work"].Add(Person("pending", "Pat", "pending"));
        Assert.Null(Upd(P("Draft +Alex", ctx), "assigned_to"));
        Assert.True(IsStr(Upd(P("Draft +\"Alex Morgan\"", ctx), "assigned_to"), "alex"));
        Assert.Null(Upd(P("Draft +Pat", ctx), "assigned_to"));
        ctx.CurrentProject = "home";
        Assert.Null(Upd(P("Draft +Alex", ctx), "assigned_to"));
    }

    [Fact]
    public void DeclinedProjectAlsoKeepsDependentTargetsAndNeverBecomesALabel()
    {
        var input = "Draft #\"Client Work\" /\"Next steps\" +Alex tomorrow";
        var parsed = P(input, disabled: new HashSet<string> { "project_id" });
        Assert.Equal("Draft #\"Client Work\" /\"Next steps\" +Alex", parsed.Title);
        foreach (var k in new[] { "project_id", "section_id", "assigned_to", "labels" }) Assert.Null(Upd(parsed, k));
        Assert.True(IsStr(Upd(parsed, "due_date"), "2026-10-06"));
        var all = P(input, disabled: QuickEntry.Groups.ToHashSet());
        Assert.Equal(input, all.Title); Assert.Empty(all.Updates);
    }

    [Fact]
    public void EscapedAndQuotedLiteralsAndNonReferenceBoundaries()
    {
        var escaped = P("Write \\#\"Client Work\" \\/\"Next steps\" \\+Alex \\@\"Client notes\"");
        Assert.Equal("Write #\"Client Work\" /\"Next steps\" +Alex @\"Client notes\"", escaped.Title); Assert.Empty(escaped.Updates);
        Assert.Empty(P("Write \"#Home +Alex tomorrow p1\"").Updates);
        var literal = "Use https://example.com/#Home /tmp/file #Client/Next C++ mail+Alex@example.com";
        Assert.Equal(literal, P(literal).Title); Assert.Empty(P(literal).Updates);
        Assert.Equal("Look at", P("Look at").Title);
    }

    [Fact]
    public void MovingProjectsClearsOldAssignmentsAndMergesLabelsWithoutDuplicateIds()
    {
        var task = NewTask("self"); task["project_id"] = "home";
        task["section_id"] = "home-next"; task["assigned_to"] = "old"; task["deadline_date"] = "2026-10-09"; task["duration_minutes"] = 25;
        task["labels"] = new JsonArray("client-label", "keep");
        var result = P("Draft #\"Client Work\" /\"Next steps\" +Alex @\"client notes\"").Applying(task);
        Assert.Equal("work", result.StrOr("project_id")); Assert.Equal("next", result.StrOr("section_id")); Assert.Equal("alex", result.StrOr("assigned_to"));
        Assert.True(Row.Eq(result["labels"], task["labels"]));
        Assert.True(Row.SameField(result, task, "deadline_date")); Assert.True(Row.SameField(result, task, "duration_minutes"));
        var without = P("Draft #\"Client Work\"").Applying(task);
        Assert.Null(without["section_id"]); Assert.Null(without["assigned_to"]);
    }

    [Fact]
    public void DuplicateTokensHaveStableUniqueIdentifiers()
    {
        var parsed = P("Draft @mail @mail %mail #errands");
        Assert.Equal("Draft", parsed.Title); Assert.Equal(["mail", "errands"], Strs(Upd(parsed, "labels")));
        Assert.Equal(parsed.Tokens.Count, parsed.Tokens.Select(t => t.Id).Distinct().Count());
    }

    [Fact]
    public void LabelNormalizationIsStableAcrossRenameAndKeepsUnknownLegacyValues()
    {
        var labels = new List<JsonObject> { R("id-one", "Client notes"), R("id-two", "Other") };
        var input = new List<JsonNode?> { "Client notes", "id-one", "legacy", J("""{"old":true}""") };
        var normalized = TaskLabels.Normalized(input, labels);
        Assert.Equal(3, normalized.Count); Assert.Equal("id-one", Row.TextOf(normalized[0])); Assert.Equal("legacy", Row.TextOf(normalized[1])); Assert.True(Row.Eq(normalized[2], J("""{"old":true}""")));
        var renamed = labels.Select(l => l.Clone()).ToList(); renamed[0]["name"] = "Renamed";
        Assert.True(Row.Eq(ToArr(TaskLabels.Normalized(normalized, renamed)), ToArr(normalized)));
        Assert.True(Row.Eq(ToArr(TaskLabels.Normalized(normalized, [])), ToArr(normalized)));
        Assert.Equal("duplicate", Row.TextOf(TaskLabels.Normalized(["duplicate"], [R("a", "duplicate"), R("b", "duplicate")]).Single()));
    }
    static JsonArray ToArr(IEnumerable<JsonNode?> n) { var a = new JsonArray(); foreach (var x in n) a.Add(x?.DeepClone()); return a; }

    [Fact]
    public void LabelNamesAndIdsRemainDistinctDuringReferenceResolution()
    {
        var ctx = Ctx();
        Assert.Empty(P("Draft @client-label", ctx).Updates);
        ctx.Labels.Add(R("another", "client-label"));
        var task = NewTask("self"); task["labels"] = new JsonArray("client-label");
        var result = P("Draft @client-label", ctx).Applying(task);
        Assert.Equal(["client-label", "another"], Strs(result["labels"]));
    }

    [Fact]
    public void TokensRecordTheirSourceRangeInTheTypedText()
    {
        var input = "Draft tomorrow p2 ~25m";
        var parsed = P(input);
        foreach (var token in parsed.Tokens) Assert.Equal(token.Text, input.Substring(token.Start, token.Length));
        Assert.Contains(parsed.Tokens, t => t.Group == "due_date" && t.Start == 6);
    }
}

public class QuickEntryRemindersTests
{
    static readonly DateTimeOffset Now = Iso("2026-10-06T10:00:00Z");
    static QuickEntry P(string text, ISet<string>? disabled = null, JsonObject? task = null) => new(text, Now, Z(), disabled, null, task);
    static List<ReminderSpec> Specs(QuickEntry parsed, JsonObject? task = null)
        => ReminderSpec.Rows(parsed.Applying(task ?? new JsonObject())).Select(ReminderSpec.FromRow).Where(s => s is not null).Select(s => s!).ToList();

    [Fact]
    public void FromNowAndBeforeRemainIndependentOfTaskDateTime()
    {
        var parsed = P("Call tomorrow at 4pm !30m !30mb p1");
        Assert.Equal("Call", parsed.Title); Assert.True(IsStr(Upd(parsed, "due_time"), "16:00"));
        Assert.True(IsNum(Upd(parsed, "priority"), 1)); Assert.Equal(2, parsed.Tokens.Count(t => t.Group.StartsWith("reminder_specs")));
        var values = Specs(parsed);
        Assert.Equal(3, values.Count); Assert.Equal(ReminderSpec.PlannedId, values[0].Id);
        Assert.Equal(Now.AddSeconds(1800), values.First(v => v.Kind == "absolute").AbsoluteAt);
        Assert.Contains(values, v => v.Offset == -30);
        var task = parsed.Applying(new JsonObject());
        var before = DueReminder.Events([task], Z(), Now);
        task["due_date"] = "2026-10-09";
        var after = DueReminder.Events([task], Z(), Now);
        Assert.Equal(before.First(e => e.SpecId == values[1].Id).Date, after.First(e => e.SpecId == values[1].Id).Date);
        Assert.NotEqual(before.First(e => e.SpecId == values[2].Id).Date, after.First(e => e.SpecId == values[2].Id).Date);
    }

    [Fact]
    public void CompoundMinutesUnitsAfterAndZeroBefore()
    {
        var parsed = P("Call tomorrow !2h30m !1h before !45min after !0mb");
        Assert.Equal("Call", parsed.Title); Assert.Empty(parsed.Warnings);
        var values = Specs(parsed);
        Assert.Equal(4, values.Count); Assert.Single(values, v => v.Id == ReminderSpec.PlannedId);
        Assert.Equal(Now.AddSeconds(9000), values.First(v => v.Kind == "absolute").AbsoluteAt);
        Assert.Contains(values, v => v.Offset == -60); Assert.Contains(values, v => v.Offset == 45);
        Assert.Equal(Now.AddSeconds(86400), Specs(P("Call !1d")).Last().AbsoluteAt);
    }

    [Theory]
    [InlineData("!tomorrow 3pm")]
    [InlineData("!tmr at 15:00")]
    [InlineData("!2026-10-07 15:00")]
    [InlineData("!wed 3pm")]
    public void AbsoluteReminderDateNeverBecomesPlannedDateOrRecurrence(string syntax)
    {
        var parsed = P("Call " + syntax);
        Assert.Equal("Call", parsed.Title); Assert.Null(Upd(parsed, "due_date")); Assert.Null(Upd(parsed, "due_time")); Assert.Null(Upd(parsed, "is_recurring"));
        Assert.Equal(Iso("2026-10-07T13:00:00Z"), Specs(parsed).Last().AbsoluteAt);
    }

    [Fact]
    public void BareClockUsesNextOccurrenceAndLaterUsesElapsedTime()
    {
        Assert.Equal(Iso("2026-10-07T07:00:00Z"), Specs(P("Call !tomorrow")).Last().AbsoluteAt);
        Assert.Equal(Iso("2026-10-07T09:00:00Z"), Specs(P("Call !11am")).Last().AbsoluteAt);
        Assert.Equal(Iso("2026-10-06T16:00:00Z"), Specs(P("Call !6pm")).Last().AbsoluteAt);
        Assert.Equal(Now.AddSeconds(14400), Specs(P("Call !later")).Last().AbsoluteAt);
        Assert.Equal(Iso("2026-10-06T22:00:00Z"), Specs(P("Call !12am")).Last().AbsoluteAt);
    }

    [Fact]
    public void DeclineOneReminderProtectsItsTimeAndOtherRemindersRemain()
    {
        var text = "Call tomorrow at 4pm !30mb !tomorrow 9am";
        var declined = P(text).Tokens.Where(t => t.Group.StartsWith("reminder_specs")).ToList()[1].Group;
        var parsed = P(text, new HashSet<string> { declined });
        Assert.Equal("Call !tomorrow 9am", parsed.Title);
        Assert.True(IsStr(Upd(parsed, "due_time"), "16:00")); Assert.Equal(2, Specs(parsed).Count); Assert.Empty(parsed.Warnings);
        Assert.Equal("Call !tomorrow 9am", P("Call !tomorrow 9am", new HashSet<string> { declined }).Title);
        var all = P(text, new HashSet<string> { "reminder_specs" });
        Assert.Equal("Call !30mb !tomorrow 9am", all.Title); Assert.Null(Upd(all, "reminder_specs"));
    }

    [Fact]
    public void EscapingQuotesAndNonTokenBoundariesRemainLiteral()
    {
        var input = "Write \\!tomorrow \"!today 3pm\" URL https://host/!tomorrow email!30m";
        var parsed = P(input);
        Assert.Equal("Write !tomorrow \"!today 3pm\" URL https://host/!tomorrow email!30m", parsed.Title); Assert.Empty(parsed.Updates); Assert.Empty(parsed.Warnings);
    }

    [Theory]
    [InlineData("\\!tomorrow 3pm")]
    [InlineData("\\!MON 9AM")]
    [InlineData("\\!1h before")]
    [InlineData("\\!every sat 9am")]
    public void EscapedMultiwordReminderCannotBecomeTaskTime(string expression)
    {
        var parsed = P("Literal " + expression);
        Assert.Equal("Literal " + expression[1..], parsed.Title); Assert.Empty(parsed.Updates); Assert.Empty(parsed.Warnings);
    }

    [Fact]
    public void UnsupportedReminderRestoresNestedProtectedProse()
    {
        var input = "Call !every day \"tomorrow p1\" https://host/tomorrow !25:60";
        var parsed = P(input);
        Assert.Equal(input, parsed.Title); Assert.Empty(parsed.Updates);
        Assert.DoesNotContain('\uE000', parsed.Title); Assert.DoesNotContain('\uE004', parsed.Title);
    }

    [Theory]
    [InlineData("!0m")] [InlineData("!25:60")] [InlineData("!13pm")] [InlineData("!0am")] [InlineData("!2026-02-30 3pm")] [InlineData("!today 9am")]
    [InlineData("!10081mb")] [InlineData("!99999999999999999999h")] [InlineData("!every! sat 9am")] [InlineData("!every 2 hours")] [InlineData("!nonsense")]
    public void InvalidReminderIsProtectedAndNeverSchedulesTheTask(string expression)
    {
        var parsed = P("Call " + expression);
        Assert.Equal("Call " + expression, parsed.Title); Assert.Empty(parsed.Updates); Assert.NotEmpty(parsed.Warnings);
    }

    [Fact]
    public void InvalidReminderKeepsOtherChips()
    {
        var parsed = P("Call tomorrow at 4pm !25:60 p2");
        Assert.Equal("Call !25:60", parsed.Title); Assert.True(IsStr(Upd(parsed, "due_time"), "16:00")); Assert.True(IsNum(Upd(parsed, "priority"), 2));
    }

    [Fact]
    public void DuplicatesStayLiteralWithUsefulWarningAndStableIds()
    {
        var first = P("Call tomorrow !30mb !30min before !0mb !0min before");
        Assert.Equal("Call !30min before !0min before", first.Title);
        Assert.Equal(2, first.Warnings.Count); Assert.Equal(2, Specs(first).Count);
        Assert.True(Row.Eq(first.Updates, P("Call tomorrow !30mb !30min before !0mb !0min before").Updates));
        Assert.Equal(first.Tokens.Count, first.Tokens.Select(t => t.Id).Distinct().Count());
    }

    [Fact]
    public void ExistingRowsUnknownFieldsAndOptOutSurviveEditingAndApplying()
    {
        var task = NewTask();
        var unknown = J($$"""{"version":2,"id":"{{Rec.NewId()}}","future":true}""");
        var off = ReminderSpec.Relative(0, ReminderSpec.PlannedId, false).Raw.Clone(); off["extra"] = "keep";
        task["reminder_specs"] = new JsonArray(off.Clone(), unknown.Clone());
        var result = P("Call !30m", null, task).Applying(task);
        var rows = ((JsonArray)result["reminder_specs"]!);
        Assert.True(Row.Eq(rows[0], off)); Assert.True(Row.Eq(rows[1], unknown));
        Assert.False(ReminderSpec.PlannedEnabled(result)); Assert.Equal(3, rows.Count);
        var enable = P("Call tomorrow !0mb", null, task).Applying(task);
        Assert.True(ReminderSpec.PlannedEnabled(enable)); Assert.Equal("keep", ((JsonObject)((JsonArray)enable["reminder_specs"]!)[0]!).StrOr("extra"));
    }

    [Fact]
    public void MaximumAndReapplyingDoNotDropAcceptedTextOrExistingRows()
    {
        var task = NewTask(); task["due_date"] = "2026-10-06";
        var rows = new JsonArray(); for (var i = 0; i < 20; i++) rows.Add(ReminderSpec.Relative(i).Raw.Clone());
        task["reminder_specs"] = rows;
        var parsed = P("Call !30mb", null, task);
        Assert.Equal("Call !30mb", parsed.Title); Assert.Single(parsed.Warnings);
        Assert.True(Row.Eq(parsed.Applying(task)["reminder_specs"], task["reminder_specs"]));
        var empty = P("Call !30mb");
        var applied = empty.Applying(task);
        Assert.Equal("Call !30mb", applied.StrOr("title")); Assert.True(Row.Eq(applied["reminder_specs"], task["reminder_specs"]));
    }

    [Fact]
    public void RelativeUndatedWaitsAndDateOnlyUsesEightAm()
    {
        var parsed = P("Call !30mb");
        Assert.Equal(["Relative reminders wait for a planned date. Date-only tasks use 8 AM."], parsed.Warnings);
        Assert.Empty(DueReminder.Events([parsed.Applying(new JsonObject())], Z(), Now));
        var dated = P("Call tomorrow !30mb").Applying(new JsonObject());
        Assert.Equal(Iso("2026-10-07T05:30:00Z"), DueReminder.Events([dated], Z(), Now).First().Date);
    }

    [Fact]
    public void RecurringTaskRetainsRelativeAndDropsOneOffShortcutReminder()
    {
        var parsed = P("Call every day at 4pm !30mb !2h");
        Assert.Equal("Call", parsed.Title); Assert.True(Row.FlagOf(Upd(parsed, "is_recurring")));
        var values = ReminderSpec.SuccessorRows(ReminderSpec.Rows(parsed.Applying(new JsonObject())));
        Assert.Equal(["relative", "relative"], values.Select(ReminderSpec.FromRow).Select(s => s!.Kind).ToArray());
    }

    [Fact]
    public void CalendarZoneAndDstResolveAbsoluteOnce()
    {
        var spring = Iso("2027-03-27T12:00:00Z");
        var parsed = new QuickEntry("Call !tomorrow 2:30am", spring, Z());
        var spec = Specs(parsed).Last();
        Assert.Equal(Iso("2027-03-28T01:00:00Z"), spec.AbsoluteAt);
        Assert.Equal("Europe/Copenhagen", spec.Raw.StrOr("time_zone"));
        Assert.Equal(spec.AbsoluteAt, DueReminder.Events([parsed.Applying(new JsonObject())], Z("America/New_York"), spring).Last().Date);
    }
}
