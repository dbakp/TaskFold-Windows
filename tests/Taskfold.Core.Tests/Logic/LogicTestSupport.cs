using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Shared helpers of the planner / day-plan ports: zones, days, task rows and edit application.</summary>
internal static class LT
{
    public static TimeZoneInfo Zone(string id = "Europe/Copenhagen") => TimeZoneInfo.FindSystemTimeZoneById(id);
    public static DateOnly Day(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    public static DateTimeOffset Start(string day, TimeZoneInfo zone) => PlannerClock.StartOfDay(Day(day), zone);
    public static DateTimeOffset Instant(string text) => TaskPlanning.Instant(text)!.Value;

    /// <summary>The Swift <c>PlannerTests.task</c> helper.</summary>
    public static JsonObject Task(string id, string time, int? minutes = null, string date = "2026-10-05")
    {
        var t = new JsonObject { ["id"] = id, ["title"] = id, ["due_date"] = date, ["due_time"] = time, ["deadline_date"] = "2026-10-30" };
        if (minutes is { } m) t["duration_minutes"] = m;
        return t;
    }

    /// <summary>Copy of <paramref name="row"/> with <paramref name="fields"/> merged in.</summary>
    public static JsonObject Merge(JsonObject row, JsonObject fields)
    {
        var copy = row.Clone();
        foreach (var (k, v) in fields) copy[k] = v?.DeepClone();
        return copy;
    }

    public static JsonObject Obj(params (string Key, JsonNode? Value)[] pairs)
    {
        var o = new JsonObject();
        foreach (var (k, v) in pairs) o[k] = v;
        return o;
    }

    public static bool Same(JsonNode? a, JsonNode? b) => Row.Eq(a, b);

    /// <summary>The row after the (single) tasks edit of <paramref name="edits"/>.</summary>
    public static JsonObject TaskAfter(IEnumerable<RowEdit> edits, JsonObject fallback)
        => edits.FirstOrDefault(e => e.Table == "tasks")?.After ?? fallback;
}
