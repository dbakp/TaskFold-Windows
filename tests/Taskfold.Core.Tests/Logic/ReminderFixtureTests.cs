using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Shared worker projection vectors (reminder-events.json, reminder-calendar-events.json) copied from the Swift tests.</summary>
public class ReminderFixtureTests
{
    static JsonArray Cases(string file) => (JsonArray)Rec.ParseObject(File.ReadAllText(Path.Combine(RT.FixtureDirectory(), file)))["cases"]!;

    [Fact]
    public void SharedWorkerProjectionVectorsMatchNativeCalendarAndCanonicalSignatures()
    {
        var failures = new List<string>();
        foreach (var item in Cases("reminder-events.json"))
        {
            var c = (JsonObject)item!;
            var name = c.StrOr("name");
            if (OperatingSystem.IsWindows() && c.ToJsonString().Contains("Pacific/Apia")) continue; // no 2011 Samoa date-line history on Windows
            var zone = RT.Zone(c.StrOr("zone"));
            var task = c.Obj("task")!;
            var expected = c.Arr("events")!;
            var actual = DueReminder.Events([task], zone, DateTimeOffset.UnixEpoch, new HashSet<string> { "local", "push" });
            if (actual.Count != expected.Count) { failures.Add($"{name}: count {actual.Count} != {expected.Count}"); continue; }
            for (var i = 0; i < actual.Count; i++)
            {
                var row = (JsonObject)expected[i]!;
                if (actual[i].SpecId != row.StrOr("spec")) failures.Add($"{name}: spec");
                if (actual[i].Date.UtcTicks != RT.At(row.StrOr("instant")).UtcTicks) failures.Add($"{name}: instant {actual[i].Date:o} != {row.StrOr("instant")}");
                if (actual[i].Signature != row.StrOr("signature")) failures.Add($"{name}: signature");
            }
            if (name == "push only remote projection" && DueReminder.Events([task], zone, DateTimeOffset.UnixEpoch).Count != 0) failures.Add(name + ": local");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void SharedCalendarWorkerVectorsMatchNativeOccurrencesAndSignatures()
    {
        var failures = new List<string>();
        foreach (var item in Cases("reminder-calendar-events.json"))
        {
            var c = (JsonObject)item!;
            var name = c.StrOr("name");
            if (OperatingSystem.IsWindows() && c.ToJsonString().Contains("Pacific/Apia")) continue; // no 2011 Samoa date-line history on Windows
            var zone = RT.Zone(c.StrOr("zone"));
            var from = (double)c.Long("from")!.Value;
            var until = (double)c.Long("until")!.Value;
            var task = c.Obj("task")!;
            var expected = c.Arr("events")!;
            // DateTimeOffset cannot express an instant before 0001-01-01T00:00:00Z (the Swift case starts 1 ms earlier).
            if (ReminderClock.FromSeconds(from - 0.001) is not { } start) continue;
            var actual = DueReminder.Events([task], zone, start, new HashSet<string> { "local", "push" })
                .Where(e => ReminderClock.Seconds(e.Date) >= from && ReminderClock.Seconds(e.Date) <= until).ToList();
            if (actual.Count != expected.Count) { failures.Add($"{name}: count {actual.Count} != {expected.Count}"); continue; }
            for (var i = 0; i < actual.Count; i++)
            {
                var row = (JsonObject)expected[i]!;
                if (actual[i].SpecId != row.StrOr("spec")) failures.Add($"{name}: spec");
                if (Math.Abs(ReminderClock.Seconds(actual[i].Date) - row.Long("epoch")!.Value) > 0.0001) failures.Add($"{name}: epoch {ReminderClock.Seconds(actual[i].Date)} != {row.Long("epoch")}");
                if (actual[i].Signature != row.StrOr("signature")) failures.Add($"{name}: signature");
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
