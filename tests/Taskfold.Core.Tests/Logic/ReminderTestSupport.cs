using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Shared helpers for the reminder ports of the Swift tests.</summary>
internal static class RT
{
    public static DateTimeOffset At(string iso) => TaskPlanning.Instant(iso)!.Value;
    public static TimeZoneInfo Zone(string id) => Civil.Zone(id)!;
    public static readonly TimeZoneInfo Copenhagen = Zone("Europe/Copenhagen");
    /// <summary>2026-10-24T00:00:00Z, the fixed clock of ReminderTests.swift.</summary>
    public static DateTimeOffset Now => At("2026-10-24T00:00:00Z");

    public static string FixtureDirectory([CallerFilePath] string path = "") => Path.Combine(Path.GetDirectoryName(path)!, "Fixtures");

    public static JsonObject Obj(string json) => Rec.ParseObject(json);

    /// <summary>The task of ReminderTests.swift: due 2026-10-25 09:00 with the given reminder rows.</summary>
    public static JsonObject Task(string id = "task", params ReminderSpec[] specs)
    {
        var a = new JsonArray();
        foreach (var s in specs) a.Add(s.Raw.Clone());
        return new JsonObject { ["id"] = id, ["title"] = "Prepare", ["due_date"] = "2026-10-25", ["due_time"] = "09:00", ["reminder_specs"] = a };
    }

    public static List<DueReminder> Events(JsonObject task, TimeZoneInfo? zone = null, DateTimeOffset? now = null)
        => DueReminder.Events([task], zone ?? Copenhagen, now ?? Now);

    public static string DayKey(DateTimeOffset d, TimeZoneInfo zone) => Civil.Key(Civil.Today(d, zone));

    public static ReminderSpec CalendarSpec(string text = "every saturday", string start = "2026-10-24", string time = "09:00", string zone = "Europe/Copenhagen")
        => ReminderSpec.Recurring(ReminderCalendarSchedule.Make(text, time, start, zone)!);
}
