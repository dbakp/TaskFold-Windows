using System.Text.Json.Nodes;

namespace Taskfold.Core;

// TEMPORARY CONTRACT STUBS. The reminders port (Reminders.cs) replaces this whole file.
/// <summary>Reminder rule row (stub).</summary>
public sealed class ReminderSpec
{
    public const string PlannedId = "00000000-0000-4000-8000-000000000001";
    public const int Maximum = 20;
    public JsonObject Raw { get; set; } = new();
    public string Id => Raw.StrOr("id").ToLowerInvariant();
    public string Kind => Raw.StrOr("kind");
    public string Label => "";
    public string SemanticKey => Rec.Text(Raw);
    public static ReminderSpec Relative(int minutes, string? id = null, bool enabled = true) => new() { Raw = new JsonObject { ["id"] = id ?? Rec.NewId(), ["version"] = 1, ["anchor"] = "planned", ["offset_minutes"] = minutes, ["enabled"] = enabled, ["channels"] = new JsonArray("local") } };
    public static ReminderSpec Absolute(DateTimeOffset at, string? id = null, string? zone = null) => new() { Raw = new JsonObject { ["id"] = id ?? Rec.NewId(), ["version"] = 1, ["at"] = Wire.Instant(at), ["time_zone"] = zone ?? "UTC", ["channels"] = new JsonArray("local") } };
    public static ReminderSpec? FromRow(JsonNode? row) => row is JsonObject o ? new ReminderSpec { Raw = o.Clone() } : null;
    public static List<JsonNode?> Rows(JsonObject task) => Row.ListOf(task["reminder_specs"]);
    public static JsonArray SuccessorRows(IEnumerable<JsonNode?> rows) { var a = new JsonArray(); foreach (var r in rows) a.Add(r?.DeepClone()); return a; }
}

/// <summary>Quick-entry reminder syntax (stub).</summary>
public static class QuickReminderText
{
    public static string Pattern => @"(?<!\S)!(?:[^\s]+)(?!\S)";
    public static string StableId(string seed) => Digest.StableUuid(seed);
    public static ReminderSpec? Spec(string raw, string id, DateTimeOffset now, TimeZoneInfo zone, DatePhrasePreferences? prefs) => null;
    public static bool Merge(ReminderSpec spec, List<JsonNode?> rows) { rows.Add(spec.Raw.Clone()); return true; }
}
