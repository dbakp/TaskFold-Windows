using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class GoalsReviewTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-06T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    static JsonObject Doc(int daily, int weekly, int[]? days = null, string zone = "Europe/Copenhagen", int weekStart = 2, Action<JsonObject>? extra = null)
    {
        var goals = new MomentumGoals(zone) { DailyTarget = daily, WeeklyTarget = weekly, WeekStart = weekStart };
        if (days is not null) goals.ActiveWeekdays = [.. days];
        var doc = goals.Validated().Document();
        extra?.Invoke(doc);
        return doc;
    }

    [Fact]
    public void SummaryNamesTheFiveChoices()
    {
        var text = GoalsReview.Summary(Doc(3, 15, [2, 3, 4, 5, 6]));
        Assert.Equal("Daily: 3\nWeekly: 15\nActive days: Mon, Tue, Wed, Thu, Fri\nWeek starts: Mon\nTime zone: Europe/Copenhagen", text);
    }

    [Fact]
    public void SummaryShowsOffAndNoneAndSortsDays()
    {
        var text = GoalsReview.Summary(Doc(0, 0, [], "UTC", 1));
        Assert.Equal("Daily: Off\nWeekly: Off\nActive days: None\nWeek starts: Sun\nTime zone: UTC", text);
        Assert.Contains("Active days: Sun, Sat", GoalsReview.Summary(Doc(1, 0, [7, 1])));
    }

    [Fact]
    public void SummaryOfNoDocumentAndOfANewerDocumentAreSentences()
    {
        Assert.Equal("Goals are off. A time zone is saved when you configure them.", GoalsReview.Summary(null));
        var newer = Doc(3, 15, extra: d => d["version"] = 2);
        Assert.Equal("Goals need a newer Taskfold version. The saved choice is preserved.", GoalsReview.Summary(newer));
        Assert.Equal("Goals need a newer Taskfold version. The saved choice is preserved.", GoalsReview.Summary(new JsonObject { ["version"] = 1, ["daily_target"] = "x" }));
    }

    [Fact]
    public void ReadabilityTreatsGoalsOffAsValid()
    {
        Assert.True(GoalsReview.IsReadable(null));
        Assert.True(GoalsReview.IsReadable(Doc(2, 10)));
        Assert.False(GoalsReview.IsReadable(Doc(2, 10, extra: d => d["version"] = 9)));
    }

    [Fact]
    public void MatchesComparesTheWholeDocument()
    {
        Assert.True(GoalsReview.Matches(null, null));
        Assert.True(GoalsReview.Matches(Doc(3, 15), Doc(3, 15)));
        Assert.False(GoalsReview.Matches(Doc(3, 15), Doc(3, 16)));
        Assert.False(GoalsReview.Matches(null, Doc(3, 15)));
        Assert.True(GoalsReview.ChangedSince(Doc(3, 15), Doc(4, 15)));
        Assert.False(GoalsReview.ChangedSince(Doc(3, 15), Doc(3, 15)));
        // An unknown field written elsewhere counts as a change too.
        Assert.True(GoalsReview.ChangedSince(Doc(3, 15), Doc(3, 15, extra: d => d["future"] = true)));
    }

    [Fact]
    public void KeepMyGoalsTakesTheDraftsChoicesAndKeepsTheLatestsUnknownFields()
    {
        var latest = Doc(5, 25, [1, 2, 3], "UTC", 1, d => d["future_field"] = "kept");
        var draft = Doc(3, 15, [2, 3, 4, 5, 6], "Europe/Copenhagen", 2, d => d["older_field"] = "dropped");
        var merged = GoalsReview.KeepingKnownFields(draft, latest)!.AsObject();
        Assert.Equal(3, (int)merged["daily_target"]!);
        Assert.Equal(15, (int)merged["weekly_target"]!);
        Assert.Equal(2, (int)merged["week_start"]!);
        Assert.Equal("Europe/Copenhagen", (string)merged["time_zone"]!);
        Assert.Equal(5, merged["active_weekdays"]!.AsArray().Count);
        Assert.Equal("kept", (string)merged["future_field"]!);
        Assert.Null(merged["older_field"]);
        Assert.NotNull(new MomentumGoals(merged));
    }

    [Fact]
    public void KeepMyGoalsTakesTheDraftsVacationAndRemovesTheLatestsWhenTheDraftHasNone()
    {
        var withVacation = new MomentumGoals("UTC") { DailyTarget = 2 };
        withVacation.StartVacation("2026-10-20", Now);
        var latest = withVacation.Validated().Document();
        Assert.NotNull(latest["vacation_from"]);

        var plain = Doc(2, 0, zone: "UTC");
        var merged = GoalsReview.KeepingKnownFields(plain, latest)!.AsObject();
        Assert.Null(merged["vacation_from"]);
        Assert.Null(merged["vacation_until"]);

        var back = GoalsReview.KeepingKnownFields(latest, Doc(2, 0, zone: "UTC"))!.AsObject();
        Assert.Equal("2026-10-20", (string)back["vacation_until"]!);
    }

    [Fact]
    public void KeepMyGoalsWithGoalsOffOnEitherSideUsesTheDraftAsIs()
    {
        var draft = Doc(3, 15);
        Assert.True(JsonNode.DeepEquals(draft, GoalsReview.KeepingKnownFields(draft, null)));
        Assert.Null(GoalsReview.KeepingKnownFields(null, draft));
        Assert.Null(GoalsReview.KeepingKnownFields(null, null));
        // The result is a copy, never the draft itself.
        Assert.NotSame(draft, GoalsReview.KeepingKnownFields(draft, null));
    }

    [Fact]
    public void KeepMyGoalsRefusesAnUnreadableDocumentOnEitherSide()
    {
        var newer = Doc(3, 15, extra: d => d["version"] = 2);
        Assert.Throws<MomentumFailureException>(() => GoalsReview.KeepingKnownFields(Doc(1, 5), newer));
        Assert.Throws<MomentumFailureException>(() => GoalsReview.KeepingKnownFields(newer, Doc(1, 5)));
    }

    [Fact]
    public void KeepMyGoalsLeavesTheLatestUntouched()
    {
        var latest = Doc(5, 25, extra: d => d["future_field"] = 1);
        var before = latest.ToJsonString();
        GoalsReview.KeepingKnownFields(Doc(3, 15), latest);
        Assert.Equal(before, latest.ToJsonString());
    }

    [Fact]
    public void TheEditorsMessagesAreTheMacs()
    {
        Assert.Equal("Goals changed while you were editing. Your draft is kept; review the latest goals before saving.", GoalsReview.ChangedWhileEditing);
        Assert.Equal("Goals changed again. Open a fresh review.", GoalsReview.ChangedAgain);
        Assert.Equal("Fix the draft before saving.", GoalsReview.FixDraft);
    }

    [Fact]
    public void KeepMyGoalsWritesAGuardedMutationOnTheLatestRow()
    {
        // The write after "Keep my goals": baseline is the latest document, so the server accepts it unless the goals moved again.
        var latest = Doc(5, 25, extra: d => d["future_field"] = "kept");
        var row = new JsonObject { ["id"] = "insights", ["user_id"] = "u1", ["productivity_goals"] = latest.DeepClone() };
        var merged = GoalsReview.KeepingKnownFields(Doc(3, 15), latest);
        var mutation = MutationCapture.ProductivityGoals("u1", merged, row);
        Assert.Equal(Mutation.Patch, mutation.Method);
        Assert.True(JsonNode.DeepEquals(latest, mutation.Baseline!["productivity_goals"]));
        Assert.Equal("kept", (string)mutation.Fields["productivity_goals"]!["future_field"]!);
    }
}
