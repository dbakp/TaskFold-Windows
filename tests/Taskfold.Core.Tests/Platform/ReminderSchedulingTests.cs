using System.Text.Json.Nodes;
using static Taskfold.Core.Tests.RT;

namespace Taskfold.Core.Tests.Platform;

public class ReminderSchedulingTests
{
    // Task() is due 2026-10-25 09:00 Copenhagen (07:00 UTC), planned-time reminder.
    static readonly DateTimeOffset Due = At("2026-10-25T08:00:00Z");

    static ReminderDecision Evaluate(JsonObject task, DateTimeOffset now, ReminderLedger ledger, TimeSpan? lateness = null)
        => ReminderPlanner.Evaluate([task], Copenhagen, now, ledger, lateness);

    [Fact]
    public void NothingDueBeforeTheTimeButNextIsReported()
    {
        var d = Evaluate(Task(), Due.AddMinutes(-30), new ReminderLedger());
        Assert.Empty(d.Fire);
        Assert.Equal(Due, d.NextAt);
    }

    [Fact]
    public void FiresOnceAtTheTime()
    {
        var ledger = new ReminderLedger();
        var d = Evaluate(Task(), Due.AddSeconds(5), ledger);
        var reminder = Assert.Single(d.Fire);
        Assert.Equal("Prepare", reminder.Title);
        ledger.Mark(reminder, Due.AddSeconds(5));
        Assert.Empty(Evaluate(Task(), Due.AddSeconds(35), ledger).Fire);
    }

    [Fact]
    public void LedgerSurvivesARestart()
    {
        var ledger = new ReminderLedger();
        var reminder = Evaluate(Task(), Due.AddSeconds(5), ledger).Fire.Single();
        ledger.Mark(reminder, Due);
        var reloaded = new ReminderLedger(JsonNode.Parse(ledger.ToJson().ToJsonString()));
        Assert.Empty(Evaluate(Task(), Due.AddMinutes(2), reloaded).Fire);
    }

    [Fact]
    public void ChangingTheDueTimeIsANewReminder()
    {
        var ledger = new ReminderLedger();
        ledger.Mark(Evaluate(Task(), Due.AddSeconds(5), ledger).Fire.Single(), Due);
        var moved = Task(); moved["due_time"] = "10:00";
        Assert.Single(Evaluate(moved, Due.AddMinutes(61), ledger).Fire);
    }

    [Fact]
    public void CompletedTasksNeverFire()
    {
        var done = Task(); done["completed"] = true;
        Assert.Empty(Evaluate(done, Due.AddSeconds(5), new ReminderLedger()).Fire);
    }

    [Fact]
    public void StaleRemindersAreSkippedAfterALongAbsence()
        => Assert.Empty(Evaluate(Task(), Due.AddHours(13), new ReminderLedger()).Fire);

    [Fact]
    public void RecentMissedReminderIsCaughtUp()
        => Assert.Single(Evaluate(Task(), Due.AddHours(2), new ReminderLedger()).Fire);

    [Fact]
    public void TwoTasksAtTheSameTimeBothFire()
    {
        var a = Task("a"); var b = Task("b");
        var d = ReminderPlanner.Evaluate([a, b], Copenhagen, Due.AddSeconds(1), new ReminderLedger());
        Assert.Equal(2, d.Fire.Count);
    }

    [Fact]
    public void LedgerPrunesOldEntriesAndCapsTheSize()
    {
        var ledger = new ReminderLedger();
        var now = Due;
        var old = Evaluate(Task("old"), Due.AddSeconds(1), new ReminderLedger()).Fire.Single();
        ledger.Mark(old, now.AddDays(-40));
        var fresh = Evaluate(Task("new"), Due.AddSeconds(1), new ReminderLedger()).Fire.Single();
        ledger.Mark(fresh, now.AddDays(-1));
        Assert.True(ledger.Prune(now));
        Assert.False(ledger.Has(old));
        Assert.True(ledger.Has(fresh));
        Assert.False(ledger.Prune(now));
    }

    [Fact]
    public void LedgerStopsAtMaxEntries()
    {
        var node = new JsonArray();
        var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 0; i < ReminderLedger.MaxEntries + 50; i++) node.Add(new JsonObject { ["s"] = "sig" + i, ["t"] = t + i });
        var ledger = new ReminderLedger(node);
        ledger.Prune(DateTimeOffset.UtcNow);
        Assert.Equal(ReminderLedger.MaxEntries, ledger.Count);
        Assert.False(ledger.HasSignature("sig0"));
        Assert.True(ledger.HasSignature("sig" + (ReminderLedger.MaxEntries + 49)));
    }

    [Fact]
    public void DamagedLedgerIsEmpty()
    {
        Assert.Equal(0, new ReminderLedger(JsonNode.Parse("{\"a\":1}")).Count);
        Assert.Equal(0, new ReminderLedger(JsonNode.Parse("[1,\"x\",{\"s\":5}]")).Count);
        Assert.Equal(0, new ReminderLedger(null).Count);
    }

    // ---- snooze ----

    [Fact]
    public void SnoozeComesBackAfterTheElapsedTime()
    {
        var reminder = Evaluate(Task(), Due.AddSeconds(2), new ReminderLedger()).Fire.Single();
        var queue = new SnoozeQueue();
        var entry = queue.Add(reminder, 15, Due.AddMinutes(1))!;
        Assert.Equal(Due.AddMinutes(16), entry.FireAt);
        Assert.Empty(queue.Due(Due.AddMinutes(10)));
        Assert.Equal(Due.AddMinutes(16), queue.Next(Due.AddMinutes(10)));
        Assert.Single(queue.Due(Due.AddMinutes(16)));
    }

    [Fact]
    public void SnoozingAgainReplacesTheFirstSnooze()
    {
        var reminder = Evaluate(Task(), Due.AddSeconds(2), new ReminderLedger()).Fire.Single();
        var queue = new SnoozeQueue();
        queue.Add(reminder, 5, Due);
        queue.Add(reminder, 60, Due);
        Assert.Single(queue.Items);
        Assert.Equal(Due.AddMinutes(60), queue.Items[0].FireAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1441)]
    public void InvalidSnoozeDelayIsRefused(int minutes)
        => Assert.Null(new SnoozeQueue().Add(Evaluate(Task(), Due.AddSeconds(2), new ReminderLedger()).Fire.Single(), minutes, Due));

    [Fact]
    public void SnoozeQueueSurvivesARestartAndRevalidates()
    {
        var reminder = Evaluate(Task(), Due.AddSeconds(2), new ReminderLedger()).Fire.Single();
        var queue = new SnoozeQueue();
        queue.Add(reminder, 30, Due);
        var reloaded = new SnoozeQueue(JsonNode.Parse(queue.ToJson().ToJsonString()));
        var entry = Assert.Single(reloaded.Items);
        Assert.Equal(30, entry.Minutes);
        // The scheduler re-checks the snooze against the task before showing it again.
        var valid = DueReminder.Validated([Task()], entry.TaskId, entry.SpecId, entry.Signature, entry.Original, Copenhagen);
        Assert.NotNull(valid);
        Assert.Equal(reminder.Signature, valid!.Signature);
    }

    [Fact]
    public void SnoozedReminderIsNotValidAfterTheTaskWasCompleted()
    {
        var reminder = Evaluate(Task(), Due.AddSeconds(2), new ReminderLedger()).Fire.Single();
        var done = Task(); done["completed"] = true;
        Assert.Null(DueReminder.Validated([done], reminder.TaskId, reminder.SpecId, reminder.Signature, reminder.Date, Copenhagen));
    }

    [Fact]
    public void DamagedSnoozeEntriesAreDropped()
    {
        var queue = new SnoozeQueue(JsonNode.Parse("[{\"task\":\"a\"},{\"task\":\"t\",\"spec\":\"s\",\"sig\":\"g\",\"orig\":1,\"at\":2,\"min\":0},5]"));
        Assert.Empty(queue.Items);
    }

    // ---- token ----

    [Fact]
    public void TokenRoundTripsAndSurvivesTheNotificationArguments()
    {
        var reminder = Evaluate(Task(), Due.AddSeconds(2), new ReminderLedger()).Fire.Single();
        var action = new NotificationAction(NotificationActionKind.Snooze, reminder.TaskId, ReminderToken.Encode(reminder), 15);
        var parsed = NotificationAction.Parse(action.ToArguments())!;
        Assert.True(ReminderToken.TryParse(parsed.ReminderId, out var spec, out var signature, out var original));
        Assert.Equal(reminder.SpecId, spec);
        Assert.Equal(reminder.Signature, signature);
        Assert.Equal(reminder.Date, original);
        Assert.NotNull(DueReminder.Validated([Task()], parsed.TaskId!, spec, signature, original, Copenhagen));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nope")]
    [InlineData("a~b")]
    [InlineData("a~b~notanumber")]
    [InlineData("~b~5")]
    public void BadTokensAreRejected(string? token) => Assert.False(ReminderToken.TryParse(token, out _, out _, out _));

    // ---- digest ----

    [Fact]
    public void TrayDigestLimitsAndCounts()
    {
        var rows = Enumerable.Range(0, 11).Select(i => new JsonObject { ["id"] = "t" + i, ["title"] = "T" + i, ["due_date"] = i < 2 ? "2026-10-23" : "2026-10-24" }).ToList();
        rows.Add(new JsonObject { ["id"] = "done", ["title"] = "Done", ["due_date"] = "2026-10-24", ["completed"] = true });
        var digest = TrayDigest.Build(rows, "2026-10-24", "Europe/Copenhagen");
        Assert.Equal(11, digest.Total);
        Assert.Equal(2, digest.Overdue);
        Assert.Equal(8, digest.Shown.Count);
        Assert.Equal(3, digest.More);
        Assert.Equal("11 tasks today", digest.CountLine);
    }

    [Theory]
    [InlineData(0, "All clear for today")]
    [InlineData(1, "1 task today")]
    [InlineData(2, "2 tasks today")]
    public void TrayCountLine(int n, string expected)
    {
        var rows = Enumerable.Range(0, n).Select(i => new JsonObject { ["id"] = "t" + i, ["due_date"] = "2026-10-24" });
        Assert.Equal(expected, TrayDigest.Build(rows, "2026-10-24", "Europe/Copenhagen").CountLine);
    }
}

public class ReminderLedgerCollisionTests
{
    [Fact]
    public void ShowingOneTaskDoesNotHideAnotherPlannedForTheSameMinute()
    {
        var due = RT.At("2026-10-25T08:00:00Z");
        var a = RT.Task("a"); var b = RT.Task("b");
        var ledger = new ReminderLedger();
        var first = ReminderPlanner.Evaluate([a, b], RT.Copenhagen, due.AddSeconds(1), ledger);
        Assert.Equal(2, first.Fire.Count);
        ledger.Mark(first.Fire.Single(r => r.TaskId == "a"), due);
        var second = ReminderPlanner.Evaluate([a, b], RT.Copenhagen, due.AddSeconds(2), ledger);
        Assert.Equal("b", Assert.Single(second.Fire).TaskId);
    }
}

public class ScheduledToastLogTests
{
    [Fact]
    public void ResolveSplitsDeliveredFromPending()
    {
        var now = RT.At("2026-10-25T08:00:00Z");
        var log = new ScheduledToastLog();
        log.Add(new ScheduledToast("a", "sigA", now.AddMinutes(-5).ToUnixTimeMilliseconds()));
        log.Add(new ScheduledToast("b", "sigB", now.AddMinutes(5).ToUnixTimeMilliseconds()));
        var (delivered, pending) = log.Resolve(now);
        Assert.Equal("a", Assert.Single(delivered).Tag);
        Assert.Equal("b", Assert.Single(pending).Tag);
    }

    [Fact]
    public void RoundTripsAndDropsDamagedEntries()
    {
        var log = new ScheduledToastLog();
        log.Add(new ScheduledToast("a", "s", 5, true));
        var again = new ScheduledToastLog(System.Text.Json.Nodes.JsonNode.Parse(log.ToJson().ToJsonString()));
        Assert.Equal(new ScheduledToast("a", "s", 5, true), Assert.Single(again.Items));
        Assert.Empty(new ScheduledToastLog(System.Text.Json.Nodes.JsonNode.Parse("[{\"tag\":\"x\"},3]")).Items);
    }

    [Fact]
    public void DeliveredSnoozeIsRemovedFromTheQueueAndLedgerMarksTheRest()
    {
        var due = RT.At("2026-10-25T08:00:00Z");
        var reminder = ReminderPlanner.Evaluate([RT.Task()], RT.Copenhagen, due.AddSeconds(1), new ReminderLedger()).Fire.Single();
        var queue = new SnoozeQueue();
        var entry = queue.Add(reminder, 5, due)!;
        Assert.Equal(1, queue.RemoveDelivered(entry.Signature, entry.FireAtMs));
        Assert.Empty(queue.Items);
        var ledger = new ReminderLedger();
        ledger.MarkSignature(reminder.Signature, due);
        Assert.True(ledger.Has(reminder));
    }
}
