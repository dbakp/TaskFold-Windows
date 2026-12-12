using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Shared task labels are portable text (the Mac's <c>TeamTaskLabelsDraft</c>). The personal label catalog never takes part in editing or
/// normalizing them; exact legacy values, duplicates and order are kept, and a value that is not understood stays untouched.
/// </summary>
public sealed class TeamTaskLabelsDraft
{
    public sealed record Entry(int Id, string Value)
    {
        /// <summary>The label as shown, or null for a value that must not be displayed (a saved personal id, hidden formatting, blank).</summary>
        public string? Name => DisplayName(Value);
    }

    public const string InvalidName = "Use a label name of 1–100 characters without line breaks or hidden formatting.";
    public const string NewerFormat = "These saved labels need a newer version before editing.";
    public const string TooMany = "A task can have up to 256 labels. Remove one before adding another.";
    public const string Duplicate = "That label is already on this task.";

    static BackendException Fail(string message) => new(BackendErrorKind.InvalidRequest, message);

    readonly List<Entry> _entries = [];
    int _nextId;

    public JsonNode? Original { get; }
    public IReadOnlyList<Entry> Entries => _entries;
    public bool Supported { get; }

    public TeamTaskLabelsDraft(JsonNode? value)
    {
        Original = value?.DeepClone();
        if (value is JsonArray rows && rows.Count <= 256 && rows.All(r => r is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 && Encoding.UTF8.GetByteCount(s) <= 1024))
        {
            for (var i = 0; i < rows.Count; i++) _entries.Add(new Entry(i, rows[i]!.GetValue<string>()));
            Supported = true;
        }
        else if (value is null) Supported = true;
        _nextId = _entries.Count;
    }

    /// <summary>What to save: the edited list, or the original untouched when it is not understood.</summary>
    public JsonNode? Value => Supported ? new JsonArray(_entries.Select(e => (JsonNode?)JsonValue.Create(e.Value)).ToArray()) : Original?.DeepClone();

    public bool Changed => Supported && (Original is null ? _entries.Count > 0 : !Rec.Same(Value, Original));

    public static string? DisplayName(string value)
    {
        if (value.Trim().Length == 0 || (value.Length == 36 && Guid.TryParseExact(value, "D", out _))) return null;
        foreach (var rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Control || rune.Value is >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069) return null;
        return value;
    }

    /// <summary>A new label name: trimmed, 1 to 100 characters, at most 400 UTF-8 bytes, no line breaks or hidden formatting, not an id.</summary>
    public static string Name(string input)
    {
        var name = input.Trim();
        if (name.Length == 0 || new StringInfo(name).LengthInTextElements > 100 || Encoding.UTF8.GetByteCount(name) > 400 || DisplayName(name) is null) throw Fail(InvalidName);
        return name;
    }

    public void Add(string input)
    {
        if (!Supported) throw Fail(NewerFormat);
        var name = Name(input);
        if (_entries.Count >= 256) throw Fail(TooMany);
        if (_entries.Any(e => e.Value == name)) throw Fail(Duplicate);
        _entries.Add(new Entry(_nextId++, name));
    }

    public void Remove(int id) { if (Supported) _entries.RemoveAll(e => e.Id == id); }

    static List<string> Sorted(IEnumerable<string> names)
        => names.OrderBy(n => n, Comparer<string>.Create((a, b) => string.Compare(a, b, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering))).ToList();

    /// <summary>
    /// Names already used in this project, as a convenience only (never an authority or an account catalog). Bounded: 2048 rows, 4096 values, 200 names.
    /// Subtasks are rows, so they count as tasks here too.
    /// </summary>
    public static List<string> Suggestions(string project, IEnumerable<JsonObject> roots)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        int visited = 0, inspected = 0;
        foreach (var root in roots)
        {
            if (root.Str("project_id") != project) continue;
            if (visited >= 2048 || inspected >= 4096 || names.Count >= 200) break;
            visited++;
            foreach (var value in (root.Arr("labels") ?? []).Take(256))
            {
                if (inspected >= 4096 || names.Count >= 200) break;
                inspected++;
                if (value is JsonValue v && v.TryGetValue<string>(out var text) && TryName(text, out var name) && name == text && names.Count < 200) names.Add(name);
            }
        }
        return Sorted(names);
    }

    static bool TryName(string text, out string name)
    {
        try { name = Name(text); return true; }
        catch (BackendException) { name = ""; return false; }
    }
}

/// <summary>The bulk label choices for a selection of shared tasks (the Mac's <c>TeamTaskLabelAction</c>).</summary>
public enum TeamTaskLabelAction { Add, Remove, Clear }

public static class TeamTaskLabelActions
{
    public static string Title(this TeamTaskLabelAction a) => a switch { TeamTaskLabelAction.Add => "Add", TeamTaskLabelAction.Remove => "Remove", _ => "Clear all" };
}

/// <summary>Label changes for a selection (the Mac's <c>TeamTaskBulkLabels</c>). Names are portable shared values; the personal catalog is never consulted.</summary>
public static class TeamTaskBulkLabels
{
    public const string SelectionInvalid = "This selection needs review. Your saved changes remain on this device.";
    public const string ExactName = "Choose an exact saved label name without hidden formatting.";
    public const string NeedsRefresh = "A selected task’s saved labels need to be refreshed before editing this selection.";
    public const string AlreadyFull = "A selected task already has 256 labels. Remove one before adding another.";

    public static string Name(TeamTaskLabelAction action, string input)
    {
        switch (action)
        {
            case TeamTaskLabelAction.Clear: return "";
            case TeamTaskLabelAction.Add: return TeamTaskLabelsDraft.Name(input);
            default:
                if (Encoding.UTF8.GetByteCount(input) > 1024 || TeamTaskLabelsDraft.DisplayName(input) is null)
                    throw new BackendException(BackendErrorKind.InvalidRequest, ExactName);
                return input;
        }
    }

    /// <summary>The <c>labels</c> change for each of 1 to 100 distinct selected tasks, keyed by task id.</summary>
    public static Dictionary<string, JsonObject> Changes(IReadOnlyList<JsonObject> records, TeamTaskLabelAction action, string input)
    {
        if (records.Count is < 1 or > 100 || records.Select(r => r.Id()).Distinct().Count() != records.Count)
            throw new BackendException(BackendErrorKind.InvalidRequest, SelectionInvalid);
        var name = Name(action, input);
        var result = new Dictionary<string, JsonObject>();
        foreach (var row in records)
        {
            // A missing or newer shape cannot give an exact reversible baseline; it must be refreshed before editing.
            if (row["labels"] is not JsonArray original || !new TeamTaskLabelsDraft(row["labels"]).Supported)
                throw new BackendException(BackendErrorKind.InvalidRequest, NeedsRefresh);
            var desired = new JsonArray();
            switch (action)
            {
                case TeamTaskLabelAction.Add:
                    foreach (var l in original) desired.Add(l!.DeepClone());
                    if (!original.Any(l => l is JsonValue v && v.TryGetValue<string>(out var s) && s == name))
                    {
                        if (original.Count >= 256) throw new BackendException(BackendErrorKind.InvalidRequest, AlreadyFull);
                        desired.Add(name);
                    }
                    break;
                case TeamTaskLabelAction.Remove:
                    foreach (var l in original) if (!(l is JsonValue v && v.TryGetValue<string>(out var s) && s == name)) desired.Add(l!.DeepClone());
                    break;
            }
            result[row.Id()] = new JsonObject { ["labels"] = desired };
        }
        return result;
    }

    public static List<string> Suggestions(IReadOnlyList<JsonObject> records, TeamTaskLabelAction action = TeamTaskLabelAction.Add)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in records.Take(100))
            foreach (var value in (row.Arr("labels") ?? []).Take(256))
            {
                if (value is not JsonValue v || !v.TryGetValue<string>(out var text)) continue;
                string name;
                try { name = Name(action, text); } catch (BackendException) { continue; }
                if (name != text) continue;
                names.Add(name);
                if (names.Count >= 200) return Sort(names);
            }
        return Sort(names);
    }

    static List<string> Sort(IEnumerable<string> names)
        => names.OrderBy(n => n, Comparer<string>.Create((a, b) => string.Compare(a, b, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering))).ToList();
}
