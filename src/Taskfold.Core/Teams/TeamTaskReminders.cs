using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A task-local review of portable reminder schedules for a shared task (the Mac's <c>TeamTaskRemindersDraft</c>). Private, future and non-local
/// rows are retained as JSON values, never become editable choices and are never rewritten. A value this code does not understand stays as it was.
/// </summary>
public sealed class TeamTaskRemindersDraft
{
    public const string InvalidMessage = "These reminder settings changed or need their original app. Reopen the current choices; your draft is kept.";
    public const string DuplicateMessage = "A reminder is already enabled for this time. Choose another time or turn the existing reminder off.";

    static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);
    static BackendException Duplicate => new(BackendErrorKind.InvalidRequest, DuplicateMessage);

    List<JsonNode?> _rows;

    public JsonNode? Original { get; }
    public bool Supported { get; }
    public IReadOnlyList<JsonNode?> Rows => _rows;

    public TeamTaskRemindersDraft(JsonNode? value)
    {
        Original = value?.DeepClone();
        _rows = [];
        if (value is JsonArray array && array.Count <= ReminderSpec.Maximum)
        {
            var ids = new HashSet<string>();
            var ok = array.All(row => row is JsonObject o && o["id"] is JsonValue v && v.TryGetValue<string>(out var id) && Guid.TryParseExact(id, "D", out _) && ids.Add(id.ToLowerInvariant()));
            if (ok) { _rows = array.Select(r => r?.DeepClone()).ToList(); Supported = true; }
        }
        else if (value is null) Supported = true;
    }

    /// <summary>What to save: the edited rows, or the original untouched when it is not understood.</summary>
    public JsonNode? Value => Supported ? new JsonArray(_rows.Select(r => r?.DeepClone()).ToArray()) : Original?.DeepClone();

    public bool Changed => Supported && (Original is null ? _rows.Count > 0 : !Rec.Same(Value, Original));

    /// <summary>The reminder at <paramref name="index"/> when this app may edit it (a supported, local-only row), else null.</summary>
    public ReminderSpec? Editable(int index)
        => Supported && index >= 0 && index < _rows.Count && ReminderSpec.FromRow(_rows[index]) is { LocallyEditable: true } spec ? spec : null;

    static bool IsPlanned(JsonNode? row) => row is JsonObject o && o.Str("id") is { } id && id.ToLowerInvariant() == ReminderSpec.PlannedId;

    public bool PlannedEnabled => _rows.Count == 0 || Enumerable.Range(0, _rows.Count).Any(i => Editable(i) is { } s && s.Id == ReminderSpec.PlannedId && s.Enabled);

    public bool PlannedEditable
    {
        get
        {
            if (!Supported) return false;
            var index = _rows.FindIndex(IsPlanned);
            return index >= 0 ? Editable(index) is not null : _rows.Count < ReminderSpec.Maximum;
        }
    }

    public void SetPlanned(bool enabled)
    {
        if (!PlannedEditable) throw Invalid;
        var task = new JsonObject { ["reminder_specs"] = new JsonArray(_rows.Select(r => r?.DeepClone()).ToArray()) };
        if (!ReminderSpec.SetPlanned(enabled, task)) throw Duplicate;
        _rows = Row.ListOf(task["reminder_specs"]).Select(r => r?.DeepClone()).ToList();
    }

    /// <summary>Saves an added (<paramref name="index"/> null) or edited reminder. <paramref name="opening"/> must still equal the rows the editor opened with.</summary>
    public void Save(ReminderSpec proposed, int? index, IReadOnlyList<JsonNode?> opening)
    {
        if (!Supported || !SameRows(_rows, opening) || !proposed.LocallyEditable || ReminderSpec.FromRow(proposed.Raw) is null || !Guid.TryParseExact(proposed.Id, "D", out _)) throw Invalid;
        var spec = proposed;
        if (index is { } i)
        {
            if (Editable(i) is not { } old || old.Id != proposed.Id) throw Invalid;
            spec = PreservingExtensions(old, proposed);
            if (ReminderSpec.Duplicates(spec, _rows, old.Id)) throw Duplicate;
            _rows[i] = spec.Raw.Clone();
        }
        else
        {
            if (proposed.Id == ReminderSpec.PlannedId) throw Invalid;
            var values = _rows.Select(r => r?.DeepClone()).ToList();
            if (values.Count == 0) values = [ReminderSpec.Relative(0, ReminderSpec.PlannedId).Raw];
            if (values.Count >= ReminderSpec.Maximum || values.Any(r => r is JsonObject o && o.StrOr("id").ToLowerInvariant() == spec.Id)) throw Invalid;
            if (ReminderSpec.Duplicates(spec, values)) throw Duplicate;
            values.Add(spec.Raw.Clone());
            _rows = values;
        }
    }

    /// <summary>Removes an editable reminder; removing the last one keeps an explicit "planned time off" row so the legacy default cannot come back.</summary>
    public void Remove(int index)
    {
        if (Editable(index) is not { } spec || spec.Id == ReminderSpec.PlannedId) throw Invalid;
        _rows.RemoveAt(index);
        if (_rows.Count == 0) _rows = [ReminderSpec.Relative(0, ReminderSpec.PlannedId, false).Raw];
    }

    static bool SameRows(IReadOnlyList<JsonNode?> a, IReadOnlyList<JsonNode?> b) => a.Count == b.Count && a.Zip(b).All(p => Rec.Same(p.First, p.Second));

    static readonly HashSet<string> RowKnown = ["version", "id", "kind", "enabled", "channels", "anchor", "offset_minutes", "at", "time_zone", "start_day", "time", "recurrence", "interval_schedule", "holiday_policy", "schedule_version", "presentation", "taskfold_default_placeholder"];

    /// <summary>
    /// Matches the service's extension-preservation contract, including a kind or policy change that removes an old known schedule but keeps
    /// future data: unknown keys of the row, the calendar rule, the interval schedule, the holiday policy and its origin survive an edit.
    /// </summary>
    public static ReminderSpec PreservingExtensions(ReminderSpec old, ReminderSpec replacement)
    {
        if (old.Id != replacement.Id || !old.LocallyEditable || !replacement.LocallyEditable) throw Invalid;
        var raw = replacement.Raw.Clone();
        foreach (var (key, value) in old.Raw) if (!RowKnown.Contains(key)) raw[key] = value?.DeepClone();
        void Retain(string key, params string[] known)
        {
            if (old.Raw[key] is not JsonObject before) return;
            var extras = before.Where(p => !known.Contains(p.Key)).ToList();
            if (extras.Count == 0) return;
            var fields = raw[key] as JsonObject ?? new JsonObject();
            foreach (var (k, v) in extras) fields[k] = v?.DeepClone();
            raw[key] = fields;
        }
        Retain("recurrence", "type", "interval", "daysOfWeek", "dayOfMonth", "daysOfMonth", "monthOfYear", "weekday", "weekdayOrdinal", "count", "endDate", "fromCompletion");
        Retain("interval_schedule", "start_ms", "every_minutes", "count", "until_ms");
        Retain("holiday_policy", "version", "year", "dates", "source", "region", "digest", "mode", "avoid_weekends", "origin");
        if ((old.Raw["holiday_policy"] as JsonObject)?["origin"] is JsonObject oldOrigin)
        {
            var extras = oldOrigin.Where(p => p.Key is not ("provider" or "country" or "subdivision")).ToList();
            if (extras.Count > 0)
            {
                var holiday = raw["holiday_policy"] as JsonObject ?? new JsonObject();
                var origin = holiday["origin"] as JsonObject ?? new JsonObject();
                foreach (var (k, v) in extras) origin[k] = v?.DeepClone();
                holiday["origin"] = origin; raw["holiday_policy"] = holiday;
            }
        }
        return ReminderSpec.FromRow(raw) ?? throw Invalid;
    }
}
