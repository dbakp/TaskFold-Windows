using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Keeps <c>scheduled_at</c> consistent with <c>due_date</c>, <c>due_time</c> and <c>time_zone</c>. Every task write
/// that touches one of them must recompute it, or the Mac and iOS apps see inconsistent values.
/// </summary>
public static class TaskPlanning
{
    static readonly string[] Keys = ["due_date", "due_time", "time_zone"];

    /// <summary>
    /// Returns <paramref name="fields"/> unchanged when it touches no planning key; otherwise a copy with
    /// <c>scheduled_at</c> set: the instant of due_date + due_time in time_zone, or null when any of the three is missing.
    /// </summary>
    public static JsonObject Fields(JsonObject fields, JsonObject? existing)
    {
        if (!Keys.Any(fields.ContainsKey)) return fields;
        var result = fields.Clone();
        var task = existing?.Clone() ?? new JsonObject();
        foreach (var (k, v) in fields) task[k] = v?.DeepClone();
        var changed = Keys.Any(k => fields.ContainsKey(k) && (existing is null || !JsonNode.DeepEquals(fields[k], J.Read(existing, k))));
        // An explicit instant from an import or restore keeps its chosen DST fold.
        if (changed && !fields.ContainsKey("scheduled_at")) task["scheduled_at"] = null;
        if (task.StrOr("time_zone").Length == 0 || task.StrOr("due_time").Length == 0 || Wire.ParseDay(task.Str("due_date")) is null)
            result["scheduled_at"] = null;
        else
            result["scheduled_at"] = Start(task) is { } start ? Wire.Instant(start) : null;
        return result;
    }

    /// <summary>The scheduled instant of a task row, or null when it has no fixed time.</summary>
    public static DateTimeOffset? Start(JsonObject task)
    {
        var zoneId = task.StrOr("time_zone");
        TimeZoneInfo? zone = null;
        if (zoneId.Length > 0)
        {
            try { zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId); } catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return null; }
        }
        if (Wire.ParseDay(task.Str("due_date")) is not { } day) return null;
        var pieces = task.StrOr("due_time").Split(':').Select(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1).Where(n => n >= 0).ToArray();
        if (pieces.Length < 2 || pieces[0] > 23 || pieces[1] > 59) return null;
        if (zone is not null && Wire.ParseInstant(task.Str("scheduled_at")) is { } saved)
        {
            var local = TimeZoneInfo.ConvertTime(saved, zone);
            if (DateOnly.FromDateTime(local.DateTime) == day && local.Hour == pieces[0] && local.Minute == pieces[1]) return saved;
        }
        return WallTime(day, pieces[0], pieces[1], zone ?? TimeZoneInfo.Local);
    }

    /// <summary>Resolves a wall-clock minute: the first of two folds, or the next valid minute across a DST gap on the same day.</summary>
    public static DateTimeOffset? WallTime(DateOnly day, int hour, int minute, TimeZoneInfo zone)
    {
        var local = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Unspecified);
        for (var shift = 0; shift < 1440; shift++)
        {
            var candidate = local.AddMinutes(shift);
            if (DateOnly.FromDateTime(candidate) != day) return null;
            if (zone.IsInvalidTime(candidate)) continue;
            var offset = zone.IsAmbiguousTime(candidate) ? zone.GetAmbiguousTimeOffsets(candidate).Max() : zone.GetUtcOffset(candidate);
            return new DateTimeOffset(candidate, offset);
        }
        return null;
    }
}
