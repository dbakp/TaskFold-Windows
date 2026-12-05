using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests;

/// <summary>Shared helpers for the quick-entry and recurrence ports.</summary>
internal static class QT
{
    public static TimeZoneInfo Z(string zone = "Europe/Copenhagen") => Civil.Zone(zone)!;
    public static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;
    public static DateTimeOffset Iso(string value) => Wire.ParseInstant(value)!.Value;
    /// <summary>Start of a civil day in a zone (Swift <c>Dates.parse(day, calendar)</c>).</summary>
    public static DateTimeOffset Date(string day, string zone = "Europe/Copenhagen") => Civil.WallTime(Civil.Parse(day)!.Value, 0, 0, Z(zone))!.Value;
    public static JsonObject Task(string day, string rule) => J($$"""{"id":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","user_id":"owner","title":"Review","due_date":"{{day}}","is_recurring":true,"recurrence_pattern":{{rule}},"completed":false,"completed_at":null}""");
    public static JsonObject NewTask(string user = "owner") => J($$"""{"id":"{{Rec.NewId()}}","user_id":"{{user}}","title":"","description":"","completed":false,"completion_version":0,"task_generation":"{{Rec.NewId()}}","priority":4,"project_id":null,"due_date":null,"created_at":"2026-01-01T00:00:00Z","labels":[],"comments":[],"attachments":[],"reminders":[],"is_recurring":false}""");
    public static QuickEntry Quick(string value, string day = "2026-10-06", ISet<string>? disabled = null, QuickEntryContext? context = null, JsonObject? task = null, string zone = "Europe/Copenhagen")
        => new(value, Date(day, zone).AddHours(12), Z(zone), disabled, context, task);
    public static string? NextKey(JsonObject task, string zone = "Europe/Copenhagen", DateTimeOffset? completion = null)
        => Recurrence.Next(task, Z(zone), completion) is { } d ? Civil.Key(d) : null;
    public static List<RowEdit> Complete(JsonObject task, string at, IReadOnlyList<JsonObject>? tasks = null, string zone = "Europe/Copenhagen", string? account = null)
        => TaskCompletion.Complete(task, tasks ?? [], Date(at, zone == "Europe/Copenhagen" ? "Europe/Copenhagen" : "Europe/Copenhagen"), Z(zone), account);
    public static string? Str(JsonObject? o, string k) => o?[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    public static JsonNode? Upd(QuickEntry q, string k) => q.Updates.TryGetPropertyValue(k, out var v) ? v : null;
    public static bool IsNum(JsonNode? n, double d) => Row.NumberOf(n) == d;
    public static bool IsStr(JsonNode? n, string s) => n is JsonValue v && v.TryGetValue<string>(out var x) && x == s;
}
