using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's TeamTaskRemindersTests (draft rules) and TeamTaskRecurrenceTests (repeat cohort and review).</summary>
public class TeamTaskRemindersTests
{
    const string LocalId = "ec260000-0000-4000-8000-000000000021";

    static JsonNode PrivateRow() => Rec.ParseObject("""{"id":"ec260000-0000-4000-8000-000000000023","version":77,"kind":"location","place_label":"Private studio","latitude_e6":1}""");
    static JsonNode FutureRow() => Rec.ParseObject("""{"id":"ec260000-0000-4000-8000-000000000022","version":99,"future":["keep"]}""");
    static JsonNode Row(ReminderSpec spec) => spec.Raw.Clone();
    static JsonArray Rows(params JsonNode?[] rows) => new(rows.Select(r => r?.DeepClone()).ToArray());

    static ReminderSpec Calendar()
        => ReminderSpec.Recurring(ReminderCalendarSchedule.FromRaw(Rec.ParseObject("""{"start_day":"2030-01-01","time":"09:00","time_zone":"UTC","recurrence":{"type":"daily","interval":1}}"""))!, LocalId);

    [Fact]
    public void PrivateFutureAndOtherChannelRowsRemainExactAndLocked()
    {
        var remote = ReminderSpec.Relative(-45).Raw.Clone(); remote["channels"] = new JsonArray("email");
        var draft = new TeamTaskRemindersDraft(Rows(Row(ReminderSpec.Relative(-5, LocalId)), FutureRow(), PrivateRow(), remote));
        Assert.True(draft.Supported);
        foreach (var index in new[] { 1, 2, 3 })
        {
            Assert.Null(draft.Editable(index));
            Assert.ThrowsAny<BackendException>(() => draft.Remove(index));
            Assert.ThrowsAny<BackendException>(() => draft.Save(ReminderSpec.Relative(-15), index, draft.Rows.ToList()));
        }
        var before = draft.Rows.Select(r => r!.DeepClone()).ToList();
        draft.Save(ReminderSpec.Relative(-5, LocalId).SettingTimeSensitive(true)!, 0, before);
        Assert.Equal(before.Skip(1).Select(r => r!.ToJsonString()), draft.Rows.Skip(1).Select(r => r!.ToJsonString()));
        Assert.True(draft.Editable(0)!.TimeSensitive);
    }

    [Fact]
    public void LegacyPlannedDefaultMaterializesAndLastRemovalCannotReactivateIt()
    {
        var empty = new TeamTaskRemindersDraft(Rows());
        Assert.True(empty.PlannedEnabled);
        empty.Save(ReminderSpec.Relative(-10), null, []);
        Assert.Equal(2, empty.Rows.Count); Assert.Equal(ReminderSpec.PlannedId, empty.Editable(0)!.Id);
        empty.SetPlanned(false); Assert.False(empty.PlannedEnabled);
        var one = new TeamTaskRemindersDraft(Rows(Row(ReminderSpec.Relative(-5, LocalId))));
        one.Remove(0);
        Assert.Single(one.Rows); Assert.Equal(ReminderSpec.PlannedId, one.Editable(0)!.Id); Assert.False(one.PlannedEnabled);
    }

    [Fact]
    public void FutureShapesLimitsAndDuplicateIdentitiesNeverTruncateOrPartiallyChange()
    {
        JsonNode?[] sources =
        [
            JsonValue.Create(true), Rec.ParseObject("""{"future":true}"""), Rows(JsonValue.Create("future")), Rows(Rec.ParseObject("""{"id":"invalid"}""")),
            Rows(FutureRow(), FutureRow()), new JsonArray(Enumerable.Range(0, 21).Select(_ => (JsonNode?)ReminderSpec.Relative(-5).Raw.Clone()).ToArray()),
        ];
        foreach (var source in sources)
        {
            var draft = new TeamTaskRemindersDraft(source);
            Assert.False(draft.Supported); Assert.True(Rec.Same(source, draft.Value));
            Assert.ThrowsAny<BackendException>(() => draft.SetPlanned(false));
            Assert.ThrowsAny<BackendException>(() => draft.Save(ReminderSpec.Relative(-10), null, []));
            Assert.True(Rec.Same(source, draft.Value));
        }
        var full = new TeamTaskRemindersDraft(new JsonArray(Enumerable.Range(0, 20).Select(i => (JsonNode?)ReminderSpec.Relative(-i - 1).Raw.Clone()).ToArray()));
        var snapshot = full.Value!.ToJsonString();
        Assert.False(full.PlannedEditable);
        Assert.ThrowsAny<BackendException>(() => full.Save(ReminderSpec.Relative(-99), null, full.Rows.ToList()));
        Assert.Equal(snapshot, full.Value!.ToJsonString());
        var empty = new TeamTaskRemindersDraft(Rows());
        Assert.ThrowsAny<BackendException>(() => empty.Save(ReminderSpec.Relative(0), null, []));
        Assert.Equal("[]", empty.Value!.ToJsonString());
    }

    [Fact]
    public void AllPortableSchedulesAndTimeSensitiveHolidayWrappersCanBeReviewed()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);
        var recurring = Calendar();
        var policy = ReminderHolidayPolicy.FromRaw(Rec.ParseObject("""{"version":1,"year":2030,"dates":["2030-01-01"],"source":"Reviewed dates","region":"Denmark","digest":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","mode":"skip","avoid_weekends":false}"""))!;
        var holiday = recurring.SettingHolidayPolicy(policy)!;
        ReminderSpec[] cases =
        [
            ReminderSpec.Relative(-30, LocalId), ReminderSpec.Absolute(now, LocalId, "UTC"), recurring,
            ReminderSpec.Interval(ReminderIntervalSchedule.Create(now, 30, 3)!, LocalId), holiday, holiday.SettingTimeSensitive(true)!,
        ];
        foreach (var spec in cases)
        {
            var draft = new TeamTaskRemindersDraft(Rows(Row(ReminderSpec.Relative(-5, LocalId))));
            draft.Save(spec, 0, draft.Rows.ToList());
            Assert.Equal(spec.Kind, draft.Editable(0)!.Kind); Assert.Equal(spec.TimeSensitive, draft.Editable(0)!.TimeSensitive);
        }
    }

    [Fact]
    public void ExtensionsSurviveRowAndNestedSchedulePolicyKindChanges()
    {
        var raw = Calendar().Raw.Clone();
        raw["future_row"] = Rec.ParseObject("""{"keep":true}""");
        var rule = raw.Obj("recurrence")!.Clone(); rule["future_rule"] = "keep"; raw["recurrence"] = rule;
        raw["holiday_policy"] = Rec.ParseObject("""{"future_policy":"keep","origin":{"future_origin":"keep"}}""");
        raw["interval_schedule"] = Rec.ParseObject("""{"future_interval":[1]}""");
        var old = ReminderSpec.FromRow(raw)!;
        var changed = TeamTaskRemindersDraft.PreservingExtensions(old, ReminderSpec.Relative(-15, LocalId));
        Assert.Equal(raw["future_row"]!.ToJsonString(), changed.Raw["future_row"]!.ToJsonString());
        Assert.Equal("keep", changed.Raw.Obj("recurrence")!.Str("future_rule"));
        Assert.Equal("[1]", changed.Raw.Obj("interval_schedule")!["future_interval"]!.ToJsonString());
        Assert.Equal("keep", changed.Raw.Obj("holiday_policy")!.Str("future_policy"));
        Assert.Equal("keep", changed.Raw.Obj("holiday_policy")!.Obj("origin")!.Str("future_origin"));
        Assert.Equal(-15, changed.Offset);
    }

    [Fact]
    public void ChangedOpeningRowsWrongIdentityAndFabricatedOrNonlocalSpecNeverApply()
    {
        var original = Rows(Row(ReminderSpec.Relative(-5, LocalId)));
        var draft = new TeamTaskRemindersDraft(original);
        Assert.ThrowsAny<BackendException>(() => draft.Save(ReminderSpec.Relative(-15, LocalId), 0, []));
        Assert.ThrowsAny<BackendException>(() => draft.Save(ReminderSpec.Relative(-15), 0, draft.Rows.ToList()));
        var invalid = ReminderSpec.Relative(-15, LocalId); invalid.Raw["version"] = 99;
        Assert.ThrowsAny<BackendException>(() => draft.Save(invalid, 0, draft.Rows.ToList()));
        var email = ReminderSpec.Relative(-15, LocalId); email.Raw["channels"] = new JsonArray("email");
        Assert.ThrowsAny<BackendException>(() => draft.Save(email, 0, draft.Rows.ToList()));
        Assert.True(Rec.Same(original, draft.Value));
    }

    [Fact]
    public void ReservedPlannedIdentityCanBeLockedAndCannotBecomeAnAdvancedReminder()
    {
        var source = Rows(Rec.ParseObject($$"""{"id":"{{ReminderSpec.PlannedId}}","version":99}"""));
        var locked = new TeamTaskRemindersDraft(source);
        Assert.False(locked.PlannedEditable);
        Assert.ThrowsAny<BackendException>(() => locked.SetPlanned(true));
        Assert.True(Rec.Same(source, locked.Value));
        var empty = new TeamTaskRemindersDraft(null);
        Assert.False(empty.Changed);
        Assert.ThrowsAny<BackendException>(() => empty.Save(ReminderSpec.Relative(0, ReminderSpec.PlannedId), null, []));
        Assert.False(empty.Changed);
    }

    [Fact]
    public void ChangedTracksTheEditedRowsOnly()
    {
        var draft = new TeamTaskRemindersDraft(Rows(Row(ReminderSpec.Relative(-5, LocalId))));
        Assert.False(draft.Changed);
        draft.Save(ReminderSpec.Relative(-20), null, draft.Rows.ToList());
        Assert.True(draft.Changed);
    }
}

public class TeamTaskRecurrenceTests
{
    const string Account = "ec270000-0000-4000-8000-000000000001", Project = "ec270000-0000-4000-8000-000000000002", Team = "ec270000-0000-4000-8000-000000000003";

    static JsonObject Task() => new()
    {
        ["id"] = "ec270000-0000-4000-8000-000000000010", ["user_id"] = Account, ["title"] = "Review shared designs", ["project_id"] = Project,
        ["task_generation"] = "ec270000-0000-4000-8000-000000000011", ["due_date"] = "2026-10-25", ["due_time"] = "09:00", ["time_zone"] = "Europe/Copenhagen",
        ["is_recurring"] = false, ["recurrence_pattern"] = null, ["recurrence_end_date"] = null, ["completed"] = false, ["completed_at"] = null, ["completion_version"] = 0, ["description"] = "",
    };

    static JsonObject Base(JsonObject task, JsonObject fields) => CompletionRevision.EditBaseline(fields, task);
    static JsonObject Obj(string json) => Rec.ParseObject(json);

    [Fact]
    public void ActualSqlReplyConfirmsFrozenRepeatIntent()
    {
        var raw = TeamFixtures.Load("team-task-repeat-v1"); var body = raw.Obj("body")!;
        var scope = new TeamTaskEditScope(raw.Str("account")!, raw.Str("origin")!, raw.Str("team")!, raw.Str("project")!);
        var change = new Mutation { Id = body.Str("request_id")!, Table = "tasks", RecordId = body.Str("task_id")!, Method = Mutation.Patch, Fields = body.Obj("changes")!.Clone(), Baseline = body.Obj("base")!.Clone() };
        scope.Attach(change);
        var saved = scope.Saved(raw.Obj("reply")!, change);
        Assert.True(saved.Bool("is_recurring"));
        Assert.True(Rec.Same(body.Obj("changes")!["recurrence_pattern"], saved["recurrence_pattern"]));
        Assert.Equal(body.Obj("base")!.Str("user_id"), saved.Str("user_id"));
    }

    [Fact]
    public void EveryNativeRuleAndLegacyEndDateIsRepresentable()
    {
        string[] rules =
        [
            """{"type":"daily","interval":2}""", """{"type":"weekly","daysOfWeek":[1,5],"fromCompletion":true}""", """{"type":"monthly","daysOfMonth":[1,15,31]}""",
            """{"type":"monthly","weekday":5,"weekdayOrdinal":-1}""", """{"type":"yearly","monthOfYear":2,"dayOfMonth":29,"count":10}""", """{"type":"custom","interval":3,"endDate":"2027-02-28"}""",
        ];
        foreach (var json in rules)
        {
            var t = Task(); var rule = Obj(json);
            var changes = new JsonObject { ["is_recurring"] = true, ["recurrence_pattern"] = rule.Clone() };
            TeamTaskRecurrence.Validate(Base(t, changes), changes);
            var legacy = Task(); legacy["is_recurring"] = true; legacy["recurrence_pattern"] = rule.Clone(); legacy["recurrence_end_date"] = "2027-12-31";
            Assert.True(TeamTaskRecurrence.Supported(legacy), json);
        }
    }

    [Fact]
    public void MissingPlanCanBeAddedWithEnableAndDisablePreservesRule()
    {
        var t = Task(); t["due_date"] = null;
        var changes = new JsonObject { ["is_recurring"] = true, ["recurrence_pattern"] = Obj("""{"type":"daily"}""") };
        Assert.ThrowsAny<BackendException>(() => TeamTaskRecurrence.Validate(Base(t, changes), changes));
        changes["due_date"] = "2026-10-26";
        TeamTaskRecurrence.Validate(Base(t, changes), changes);
        foreach (var (k, v) in changes) t[k] = v?.DeepClone();
        var off = new JsonObject { ["is_recurring"] = false };
        TeamTaskRecurrence.Validate(Base(t, off), off);
        Assert.True(Rec.Same(changes["recurrence_pattern"], t["recurrence_pattern"]));
    }

    [Fact]
    public void UnknownAndMalformedRulesAreNeverRewritten()
    {
        string[] values = ["\"daily\"", "[]", """{"type":"hourly"}""", """{"type":"daily","future":true}""", """{"type":"monthly","daysOfMonth":[31,31]}""", """{"type":"daily","endDate":"2026-02-30"}"""];
        foreach (var json in values)
        {
            var t = Task(); var value = JsonNode.Parse(json); t["recurrence_pattern"] = value!.DeepClone();
            Assert.False(TeamTaskRecurrence.Supported(t), json);
            var changes = new JsonObject { ["is_recurring"] = true };
            Assert.ThrowsAny<BackendException>(() => TeamTaskRecurrence.Validate(Base(t, changes), changes));
            Assert.True(Rec.Same(value, t["recurrence_pattern"]));
        }
    }

    [Fact]
    public void PartialBaselineAndInvalidStatesCannotReachAdapter()
    {
        var t = Task(); var changes = new JsonObject { ["is_recurring"] = false }; var captured = Base(t, changes);
        foreach (var key in TeamTaskRecurrence.Cohort)
        {
            var incomplete = captured.Clone(); incomplete.Remove(key);
            Assert.ThrowsAny<BackendException>(() => TeamTaskRecurrence.Validate(incomplete, changes));
        }
        foreach (var flag in new JsonNode?[] { null, 1, "true" })
            Assert.ThrowsAny<BackendException>(() => TeamTaskRecurrence.Validate(captured, new JsonObject { ["is_recurring"] = flag?.DeepClone() }));
        foreach (var version in new JsonNode?[] { null, -1, 0.5, "0" })
        {
            var b = captured.Clone(); b["completion_version"] = version?.DeepClone();
            Assert.ThrowsAny<BackendException>(() => TeamTaskRecurrence.Validate(b, changes));
        }
        Assert.ThrowsAny<BackendException>(() => TeamTaskRecurrence.Validate(captured, new JsonObject { ["is_recurring"] = false, ["completed"] = true }));
    }

    [Fact]
    public void EachConcurrentContextChangeStopsDraftButUnrelatedNotesCanMerge()
    {
        var t = Task(); var captured = Base(t, new JsonObject { ["is_recurring"] = false });
        (string, JsonNode)[] changes =
        [
            ("due_date", "2026-10-26"), ("due_time", "10:00"), ("time_zone", "UTC"), ("completed", true), ("completed_at", "2026-10-25T12:00:00Z"), ("completion_version", 2),
            ("recurrence_pattern", Obj("""{"type":"weekly"}""")), ("is_recurring", true), ("recurrence_end_date", "2026-12-31"),
        ];
        foreach (var (key, value) in changes)
        {
            var live = Task(); live[key] = value.DeepClone();
            Assert.ThrowsAny<BackendException>(() => TeamTaskRecurrence.RequireCurrent(captured, live));
        }
        var merged = Task(); merged["description"] = "New notes"; merged["due_time"] = "09:00:00";
        TeamTaskRecurrence.RequireCurrent(captured, merged);
    }

    [Fact]
    public void TimestampSpellingAndNoRepeatBaselineRemainCompatible()
    {
        var t = Task(); t["completed_at"] = "2026-10-25T10:00:00Z";
        var captured = Base(t, new JsonObject { ["is_recurring"] = false });
        t["completed_at"] = "2026-10-25T10:00:00+00:00";
        TeamTaskRecurrence.RequireCurrent(captured, t);
        Assert.Equal(["task_generation", "title"], Base(t, new JsonObject { ["title"] = "Other" }).Select(p => p.Key).Order().ToArray());
    }

    [Fact]
    public void ScopeCapturesFullContextAndRejectsStaleRepeat()
    {
        var t = Task();
        var scope = new TeamTaskEditScope(Account, "https://synthetic.example", Team, Project);
        var fields = new JsonObject { ["is_recurring"] = true, ["recurrence_pattern"] = Obj("""{"type":"daily"}""") };
        var change = new Mutation { Table = "tasks", RecordId = t.Id(), Method = Mutation.Patch, Fields = fields.Clone(), Baseline = Base(t, fields) };
        scope.Attach(change);
        var captured = scope.Capturing(change, t);
        Assert.True(Rec.Same(fields, scope.Body(captured)["changes"]));
        Assert.Equal(0, captured.Baseline!.Int("completion_version", -1));
        Assert.False(captured.Fields.ContainsKey("recurrence_parent_id")); Assert.False(captured.Fields.ContainsKey("completion_version"));
        var live = Task(); live["completion_version"] = 2;
        Assert.ThrowsAny<BackendException>(() => scope.Capturing(change, live));
    }

    [Fact]
    public void ReviewedChangesOnlyApplyTheAuthoredRuleAndPlanFields()
    {
        var original = Task();
        Assert.Empty(TeamTaskRecurrence.ReviewedChanges(original, original.Clone()));
        var desired = Task(); desired["is_recurring"] = true; desired["recurrence_pattern"] = Obj("""{"type":"daily"}""");
        var changes = TeamTaskRecurrence.ReviewedChanges(original, desired);
        Assert.Equal(["is_recurring", "recurrence_pattern"], changes.Select(p => p.Key).Order().ToArray());
        foreach (var key in new[] { "id", "user_id", "project_id", "description", "recurrence_parent_id", "completion_version", "reminder_specs", "opaque_future" })
        {
            var forged = desired.Clone(); forged[key] = "unexpected";
            Assert.ThrowsAny<BackendException>(() => TeamTaskRecurrence.ReviewedChanges(original, forged));
        }
        var planOnly = Task(); planOnly["due_date"] = "2026-10-26";
        Assert.ThrowsAny<BackendException>(() => TeamTaskRecurrence.ReviewedChanges(original, planOnly));
    }
}
