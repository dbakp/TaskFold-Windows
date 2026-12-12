using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Whether a place reminder fires on arriving or on leaving.</summary>
public enum PlaceTransition { Arrive, Leave }

/// <summary>
/// A saved place: a circle on the map. Private to this device and account; coordinates never enter a task, a notification or a backup.
/// Same stored form as the Mac's <c>LocationPrivatePlace</c> (version 1, micro-degrees, radius 100 to 5000 m).
/// </summary>
public sealed record PrivatePlace(string Id, string Revision, string Account, string Name, int LatitudeE6, int LongitudeE6, int RadiusM, string? Detail = null)
{
    /// <summary>Smallest and largest radius, in metres.</summary>
    public const int MinRadius = 100, MaxRadius = 5000;
    /// <summary>Longest name.</summary>
    public const int MaxName = 120;

    /// <summary>Latitude in degrees.</summary>
    public double Latitude => LatitudeE6 / 1e6;
    /// <summary>Longitude in degrees.</summary>
    public double Longitude => LongitudeE6 / 1e6;

    /// <summary>Reads a stored place; null when anything is out of range or malformed.</summary>
    public static PrivatePlace? FromRaw(JsonNode? node)
    {
        if (node is not JsonObject o || N(o, "version") != 1) return null;
        string id = o.StrOr("id"), revision = o.StrOr("revision"), account = o.StrOr("account"), name = o.StrOr("name");
        if (!PlaceIdentity.IsUuid(id) || !PlaceIdentity.IsUuid(revision) || !PlaceIdentity.IsAccount(account) || !PlaceNameRules.Valid(name, MaxName)) return null;
        if (N(o, "latitude_e6") is not { } lat || lat < -90_000_000 || lat > 90_000_000) return null;
        if (N(o, "longitude_e6") is not { } lon || lon < -180_000_000 || lon > 180_000_000) return null;
        if (N(o, "radius_m") is not { } radius || radius < MinRadius || radius > MaxRadius) return null;
        var detail = o.Str("detail");
        if (detail is { Length: > 200 }) return null;
        return new PrivatePlace(id, revision, account, name.Trim(), lat, lon, radius, string.IsNullOrEmpty(detail) ? null : detail);
    }

    internal static int? N(JsonObject o, string key) => o.Long(key) is { } l && l >= int.MinValue && l <= int.MaxValue ? (int)l : null;

    /// <summary>The stored form.</summary>
    public JsonObject ToRaw()
    {
        var o = new JsonObject
        {
            ["version"] = Row.Num(1), ["id"] = Id, ["revision"] = Revision, ["account"] = Account, ["name"] = Name,
            ["latitude_e6"] = Row.Num(LatitudeE6), ["longitude_e6"] = Row.Num(LongitudeE6), ["radius_m"] = Row.Num(RadiusM),
        };
        if (Detail is not null) o["detail"] = Detail;
        return o;
    }

    /// <summary>A new place, or null when a value is out of range.</summary>
    public static PrivatePlace? Make(string account, string name, double latitude, double longitude, int radius, string? id = null, string? revision = null)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) || latitude is < -90 or > 90 || longitude is < -180 or > 180) return null;
        var place = new PrivatePlace(id ?? Guid.NewGuid().ToString(), revision ?? Guid.NewGuid().ToString(), account, name.Trim(),
            (int)Math.Round(latitude * 1e6, MidpointRounding.AwayFromZero), (int)Math.Round(longitude * 1e6, MidpointRounding.AwayFromZero), radius);
        return FromRaw(place.ToRaw());
    }

    /// <summary>
    /// The same place with new values. A rename keeps the revision; moving or resizing gives a new one, which turns every reminder that
    /// pointed at the old boundary off until it is saved again (as on the Mac).
    /// </summary>
    public PrivatePlace? Editing(string name, double latitude, double longitude, int radius)
    {
        var proposed = Make(Account, name, latitude, longitude, radius, Id);
        if (proposed is null) return null;
        return proposed.LatitudeE6 == LatitudeE6 && proposed.LongitudeE6 == LongitudeE6 && proposed.RadiusM == RadiusM ? proposed with { Revision = Revision, Detail = Detail } : proposed with { Detail = Detail };
    }
}

/// <summary>Identity checks shared by places and place reminders.</summary>
public static class PlaceIdentity
{
    /// <summary>Stand-in generation for tasks that predate task generations (the Mac's legacy key).</summary>
    public const string LegacyGeneration = "00000000-0000-0000-0000-000000000000";

    /// <summary>True for a lower-case canonical UUID.</summary>
    public static bool IsUuid(string? text) => text is { Length: 36 } && Guid.TryParse(text, out var g) && g.ToString() == text;

    /// <summary>A usable account key: not empty, at most 128 bytes, trimmed, no control characters.</summary>
    public static bool IsAccount(string? text)
        => !string.IsNullOrEmpty(text) && Encoding.UTF8.GetByteCount(text) <= 128 && text == text.Trim() && !text.Any(char.IsControl);

    /// <summary>The task's generation, the legacy stand-in when it has none, or null when it is malformed.</summary>
    public static string? Generation(JsonObject task)
    {
        var g = task.Str("task_generation");
        if (string.IsNullOrEmpty(g)) return task["task_generation"] is null || task["task_generation"] is JsonValue { } v && v.ToString().Length == 0 ? LegacyGeneration : null;
        return IsUuid(g.ToLowerInvariant()) ? g.ToLowerInvariant() : null;
    }

    internal static string Digest(params string[] fields)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(fields.Select(f => Encoding.UTF8.GetByteCount(f) + ":" + f))))).ToLowerInvariant();
}

/// <summary>How place names are compared and shown (Mac: <c>LocationPlaceName</c>).</summary>
public static class PlaceNameRules
{
    /// <summary>A usable name: some text, at most <paramref name="limit"/> characters, no control characters.</summary>
    public static bool Valid(string? name, int limit) => !string.IsNullOrWhiteSpace(name) && name.Length <= limit && !name.Any(char.IsControl);

    /// <summary>"The gym", "my Gym" and "gym" are the same place: case, accents, a leading "the" or "my" and extra spaces are ignored.</summary>
    public static string Key(string name)
    {
        var folded = new string(name.Normalize(NormalizationForm.FormD).Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
        var words = folded.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && words[0] is "the" or "my") words.RemoveAt(0);
        return string.Join(" ", words);
    }
}

/// <summary>What a person typed for a place, checked.</summary>
public sealed record PlaceFields(string Name, double Latitude, double Longitude, int Radius)
{
    /// <summary>Checks typed values; returns the fields or the sentence to show.</summary>
    public static (PlaceFields? Fields, string? Error) Parse(string name, string latitude, string longitude, string radius)
    {
        if (!PlaceNameRules.Valid(name.Trim(), PrivatePlace.MaxName)) return (null, "Enter a name of up to 120 characters.");
        if (!Degrees(latitude, 90, out var lat)) return (null, "Latitude is a number from -90 to 90, for example 55.6761.");
        if (!Degrees(longitude, 180, out var lon)) return (null, "Longitude is a number from -180 to 180, for example 12.5683.");
        var text = radius.Trim().TrimEnd('m', 'M').Trim();
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var r) || r is < PrivatePlace.MinRadius or > PrivatePlace.MaxRadius)
            return (null, "Radius is a whole number of metres from 100 to 5000.");
        return (new PlaceFields(name.Trim(), lat, lon, r), null);
    }

    static bool Degrees(string text, double limit, out double value)
    {
        var t = text.Trim();
        if (t.Contains(',') && !t.Contains('.')) t = t.Replace(',', '.');
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value) && Math.Abs(value) <= limit;
    }
}

/// <summary>This device's saved places. Stored in the device's settings, never synced and never in a task.</summary>
public sealed class PlaceBook
{
    /// <summary>The settings key the book is stored under.</summary>
    public const string SettingsKey = "taskfold.places";
    /// <summary>Most places one device keeps.</summary>
    public const int Maximum = 50;

    readonly List<PrivatePlace> _places = [];

    /// <summary>The id the place reminders made on this device carry.</summary>
    public string Device { get; }
    /// <summary>All saved places, in the order they were added.</summary>
    public IReadOnlyList<PrivatePlace> Places => _places;

    /// <summary>Starts a book with a fresh device id.</summary>
    public PlaceBook() { Device = Guid.NewGuid().ToString(); }

    PlaceBook(string device, IEnumerable<PrivatePlace> places) { Device = device; _places.AddRange(places); }

    /// <summary>Reads the stored book; a missing or damaged one gives an empty book (damaged places are dropped, the device id is kept when valid).</summary>
    public static PlaceBook FromRaw(JsonNode? node)
    {
        if (node is not JsonObject o) return new PlaceBook();
        var device = o.StrOr("device");
        var places = new List<PrivatePlace>();
        foreach (var raw in Row.ListOf(o["places"]))
            if (PrivatePlace.FromRaw(raw) is { } place && places.All(p => p.Id != place.Id) && places.Count < Maximum) places.Add(place);
        return new PlaceBook(PlaceIdentity.IsUuid(device) ? device : Guid.NewGuid().ToString(), places);
    }

    /// <summary>The stored form.</summary>
    public JsonObject ToRaw()
    {
        var array = new JsonArray();
        foreach (var p in _places) array.Add(p.ToRaw());
        return new JsonObject { ["version"] = Row.Num(1), ["device"] = Device, ["places"] = array };
    }

    /// <summary>The places of one account.</summary>
    public List<PrivatePlace> For(string account) => _places.Where(p => p.Account == account).ToList();

    /// <summary>The place of <paramref name="account"/> with this id.</summary>
    public PrivatePlace? Find(string account, string id) => _places.FirstOrDefault(p => p.Account == account && p.Id == id);

    /// <summary>The place that a typed name means ("at the gym" finds "Gym").</summary>
    public PrivatePlace? Match(string account, string name)
    {
        var wanted = PlaceNameRules.Key(name);
        return wanted.Length == 0 ? null : _places.FirstOrDefault(p => p.Account == account && PlaceNameRules.Key(p.Name) == wanted);
    }

    /// <summary>Adds a place, or says why not.</summary>
    public string? Add(PrivatePlace place)
    {
        if (_places.Count >= Maximum) return "This device keeps up to 50 places. Remove one before adding another.";
        if (Match(place.Account, place.Name) is not null) return "A place with this name already exists. Choose another name.";
        _places.Add(place);
        return null;
    }

    /// <summary>Replaces the place with the same id, or says why not.</summary>
    public string? Replace(PrivatePlace place)
    {
        var index = _places.FindIndex(p => p.Id == place.Id && p.Account == place.Account);
        if (index < 0) return "This place no longer exists.";
        if (_places.Any(p => p.Id != place.Id && p.Account == place.Account && PlaceNameRules.Key(p.Name) == PlaceNameRules.Key(place.Name))) return "A place with this name already exists. Choose another name.";
        _places[index] = place;
        return null;
    }

    /// <summary>Removes a place.</summary>
    public bool Remove(string account, string id) => _places.RemoveAll(p => p.Account == account && p.Id == id) > 0;
}

/// <summary>One place reminder row of a task, read.</summary>
/// <param name="IsRequest">True for a name waiting for a place on this device (a "place_request" row).</param>
public sealed record PlaceReminderInfo(string Id, bool IsRequest, bool Enabled, PlaceTransition Transition, bool Repeats, string Name,
    string Device, string TaskId, string Generation, string PlaceId, string PlaceRevision, string Arm);

/// <summary>A place reminder that can fire on this device now.</summary>
public sealed record ArmedPlace(string TaskId, string TaskTitle, string ReminderId, string Key, PrivatePlace Place, PlaceTransition Transition, bool Repeats);

/// <summary>Builds, reads and resolves place reminder rows (Mac: <c>LocationReminderSettings</c>, <c>LocationPlaceRequest</c>).</summary>
public static class PlaceReminders
{
    static string Word(PlaceTransition t) => t == PlaceTransition.Arrive ? "arrive" : "leave";

    /// <summary>A reminder on a saved place of this device. <paramref name="repeats"/> is false for once, true for every visit.</summary>
    public static JsonObject? Make(string device, JsonObject task, PrivatePlace place, PlaceTransition transition, bool repeats, string? id = null, string? arm = null, bool enabled = true, string? requestedName = null)
    {
        if (PlaceIdentity.Generation(task) is not { } generation || !PlaceIdentity.IsUuid(device)) return null;
        var row = new JsonObject
        {
            ["version"] = Row.Num(repeats ? 7 : 6), ["id"] = id ?? Guid.NewGuid().ToString(), ["kind"] = "location", ["channels"] = new JsonArray("local"), ["enabled"] = enabled,
            ["location_reference"] = new JsonObject
            {
                ["version"] = Row.Num(repeats ? 2 : 1), ["device"] = device, ["task_id"] = task.Id().ToLowerInvariant(), ["task_generation"] = generation,
                ["place_id"] = place.Id, ["place_revision"] = place.Revision, ["arm"] = arm ?? Guid.NewGuid().ToString(), ["transition"] = Word(transition), ["repeats"] = repeats,
            },
        };
        if (!string.IsNullOrEmpty(requestedName)) row["requested_name"] = requestedName;
        return Parse(row) is null ? null : row;
    }

    /// <summary>A named place that has no saved place on this device yet.</summary>
    public static JsonObject? Request(string name, PlaceTransition transition, bool repeats, string? id = null)
    {
        var trimmed = name.Trim();
        if (!PlaceNameRules.Valid(trimmed, PrivatePlace.MaxName)) return null;
        return new JsonObject
        {
            ["version"] = Row.Num(1), ["id"] = id ?? Guid.NewGuid().ToString(), ["kind"] = "place_request", ["channels"] = new JsonArray("local"), ["enabled"] = true,
            ["place_request"] = new JsonObject { ["name"] = trimmed, ["transition"] = Word(transition), ["repeats"] = repeats },
        };
    }

    /// <summary>Reads a row; null when it is not a valid place reminder.</summary>
    public static PlaceReminderInfo? Parse(JsonNode? node)
    {
        if (node is not JsonObject o || o.StrOr("id") is not { } id || !PlaceIdentity.IsUuid(id) || id == ReminderSpec.PlannedId) return null;
        if (!(o["channels"] is JsonArray { Count: 1 } ch && ch[0]?.GetValueKind() == System.Text.Json.JsonValueKind.String && ch[0]!.GetValue<string>() == "local")) return null;
        if (o["enabled"] is not JsonValue ev || ev.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) return null;
        var enabled = Row.FlagOf(o["enabled"]);
        static PlaceTransition? Transition(string? t) => t == "arrive" ? PlaceTransition.Arrive : t == "leave" ? PlaceTransition.Leave : null;
        if (o.StrOr("kind") == "place_request")
        {
            if (PrivatePlace.N(o, "version") != 1 || o["place_request"] is not JsonObject request) return null;
            if (!request.Select(kv => kv.Key).All(k => k is "name" or "transition" or "repeats")) return null;
            var name = request.Str("name");
            if (!PlaceNameRules.Valid(name, PrivatePlace.MaxName) || Transition(request.Str("transition")) is not { } t) return null;
            return new PlaceReminderInfo(id, true, enabled, t, Row.FlagOf(request["repeats"]), name!, "", "", "", "", "", "");
        }
        if (o.StrOr("kind") != "location" || o["location_reference"] is not JsonObject reference) return null;
        var version = PrivatePlace.N(o, "version"); var refVersion = PrivatePlace.N(reference, "version");
        var repeats = Row.FlagOf(reference["repeats"]);
        if (!((version == 6 && refVersion == 1 && !repeats) || (version == 7 && refVersion == 2 && repeats))) return null;
        if (reference["repeats"] is not JsonValue) return null;
        string Get(string k) => reference.StrOr(k);
        foreach (var key in new[] { "device", "task_id", "task_generation", "place_id", "place_revision", "arm" })
            if (!PlaceIdentity.IsUuid(Get(key))) return null;
        if (Transition(reference.Str("transition")) is not { } tr) return null;
        return new PlaceReminderInfo(id, false, enabled, tr, repeats, o.Str("requested_name") ?? "", Get("device"), Get("task_id"), Get("task_generation"), Get("place_id"), Get("place_revision"), Get("arm"));
    }

    /// <summary>"Arrive at Gym" / "Leave Office · every visit"; the place name comes from the book when the reminder points at a saved place.</summary>
    public static (string Label, string Detail) Text(JsonObject row, PlaceBook? book, string account)
    {
        var info = Parse(row);
        if (info is null) return ReminderRows.LocationText(row);
        var name = info.IsRequest ? info.Name : book?.Find(account, info.PlaceId)?.Name ?? (info.Name.Length > 0 ? info.Name : "a place");
        var label = (info.Transition == PlaceTransition.Arrive ? "Arrive at " : "Leave ") + name;
        string detail;
        if (info.IsRequest) detail = (info.Repeats ? "Every visit" : "Once") + " · waiting for this place to be saved on this device";
        else detail = info.Repeats ? "Every visit" : "Once";
        return (label, detail);
    }

    /// <summary>
    /// Whether the reminder's place is saved on this device as it was when the reminder was made: the device, the place and its boundary
    /// revision must all match. A reminder from another device, or one whose place was moved, does not fire here.
    /// </summary>
    public static string Status(JsonObject row, PlaceBook book, string account)
    {
        var info = Parse(row);
        if (info is null) return "Unsupported place reminder";
        if (!info.Enabled) return "Off";
        if (info.IsRequest) return book.Match(account, info.Name) is null ? "Save this place on this device to arm it" : "Ready to arm";
        if (info.Device != book.Device) return "Set on another device";
        var place = book.Find(account, info.PlaceId);
        if (place is null) return "This place was removed. Choose a place again";
        if (place.Revision != info.PlaceRevision) return "The place moved or changed size. Save the reminder again";
        return "On · " + (info.Repeats ? "every visit" : "once");
    }

    /// <summary>A task whose waiting place requests that match a saved place are turned into real place reminders; null when nothing changes.</summary>
    public static JsonObject? Resolving(JsonObject task, PlaceBook book, string account)
    {
        var rows = ReminderSpec.Rows(task);
        var changed = false;
        for (var i = 0; i < rows.Count; i++)
        {
            if (Parse(rows[i]) is not { IsRequest: true, Enabled: true } info || book.Match(account, info.Name) is not { } place) continue;
            if (Make(book.Device, task, place, info.Transition, info.Repeats, info.Id, requestedName: info.Name) is not { } row) continue;
            rows[i] = row; changed = true;
        }
        if (!changed) return null;
        var copy = task.Clone();
        var array = new JsonArray();
        foreach (var r in rows) array.Add(r?.DeepClone());
        copy["reminder_specs"] = array;
        return copy;
    }

    /// <summary>Saves a place reminder row into a task's <c>reminder_specs</c>: replaces the row at <paramref name="index"/> or appends. Returns the refusal, or null.</summary>
    public static string? Apply(JsonObject row, JsonObject task, int? index)
    {
        var rows = ReminderSpec.Rows(task);
        if (rows.Count == 0) rows.Add(ReminderSpec.Relative(0, ReminderSpec.PlannedId).Raw.Clone());
        if (index is { } i)
        {
            if (i < 0 || i >= rows.Count || !ReminderRows.IsLocation(rows[i])) return "This reminder changed. Cancel and reopen it to refresh the settings.";
            rows[i] = row;
        }
        else
        {
            if (rows.Count >= ReminderSpec.Maximum) return "This task has reached its reminder limit. Delete a reminder before adding another.";
            if (Parse(row) is { IsRequest: false } added && rows.Select(Parse).Any(r => r is { IsRequest: false } && r.Id != added.Id && r.Device == added.Device && r.PlaceId == added.PlaceId && r.Transition == added.Transition && r.Repeats == added.Repeats && r.Enabled && added.Enabled))
                return "A reminder already exists for this place and direction.";
            rows.Add(row);
        }
        var array = new JsonArray();
        foreach (var r in rows) array.Add(r?.DeepClone());
        task["reminder_specs"] = array;
        return null;
    }

    /// <summary>How many open tasks use each place (by place id), for the places list.</summary>
    public static Dictionary<string, int> Usage(IEnumerable<JsonObject> tasks)
    {
        var counts = new Dictionary<string, int>();
        foreach (var task in tasks)
            foreach (var row in ReminderSpec.Rows(task))
                if (Parse(row) is { IsRequest: false } info) counts[info.PlaceId] = counts.GetValueOrDefault(info.PlaceId) + 1;
        return counts;
    }

    /// <summary>The place reminders of open tasks that can fire on this device: enabled, made here, for the task as it is now, at a place as it is now.</summary>
    public static List<ArmedPlace> Armed(IEnumerable<JsonObject> tasks, PlaceBook book, string account)
    {
        var result = new List<ArmedPlace>();
        foreach (var task in tasks)
        {
            if (task.Bool("completed") || PlaceIdentity.Generation(task) is not { } generation) continue;
            foreach (var row in ReminderSpec.Rows(task))
            {
                if (Parse(row) is not { IsRequest: false, Enabled: true } info) continue;
                if (info.Device != book.Device || info.TaskId != task.Id().ToLowerInvariant() || info.Generation != generation) continue;
                if (book.Find(account, info.PlaceId) is not { } place || place.Revision != info.PlaceRevision) continue;
                result.Add(new ArmedPlace(task.Id(), task.StrOr("title"), info.Id, PlaceIdentity.Digest(info.Id, info.Arm, place.Revision, info.Transition.ToString()), place, info.Transition, info.Repeats));
            }
        }
        return result;
    }
}

/// <summary>A position reading.</summary>
public readonly record struct PlaceFix(double Latitude, double Longitude, double AccuracyMeters);

/// <summary>A place reminder that fired.</summary>
public sealed record PlaceEvent(ArmedPlace Reminder);

/// <summary>
/// Decides when armed place reminders fire from position readings. A reminder fires on a change from outside to inside (arrive) or
/// inside to outside (leave); the first reading only sets the starting state. A band around the edge (the larger of 25 m and the
/// reading's accuracy) keeps a drifting reading from firing twice. Readings too vague to place the person are ignored.
/// A once reminder fires once for its arming; an every-visit reminder fires on each change.
/// </summary>
public sealed class PlaceTrigger
{
    /// <summary>Readings less precise than this (metres) are ignored.</summary>
    public const double MaxAccuracy = 500;
    const int MaxFired = 500;
    readonly Dictionary<string, bool> _inside = [];
    readonly List<string> _fired;

    /// <summary>Starts with the once-reminders that already fired.</summary>
    public PlaceTrigger(IEnumerable<string>? fired = null) { _fired = fired?.ToList() ?? []; }

    /// <summary>The keys of once-reminders that fired (persist these).</summary>
    public IReadOnlyList<string> Fired => _fired;

    /// <summary>Distance in metres between two points (haversine).</summary>
    public static double Distance(double lat1, double lon1, double lat2, double lon2)
    {
        const double earth = 6_371_008.8;
        static double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1); var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * earth * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>Feeds a reading; returns the reminders that fire now.</summary>
    public List<PlaceEvent> Observe(PlaceFix fix, IReadOnlyCollection<ArmedPlace> armed)
    {
        var events = new List<PlaceEvent>();
        if (!double.IsFinite(fix.Latitude) || !double.IsFinite(fix.Longitude) || !double.IsFinite(fix.AccuracyMeters) || fix.AccuracyMeters < 0 || fix.AccuracyMeters > MaxAccuracy) return events;
        var live = armed.Select(a => a.Key).ToHashSet();
        foreach (var stale in _inside.Keys.Where(k => !live.Contains(k)).ToList()) _inside.Remove(stale);
        foreach (var a in armed)
        {
            var d = Distance(fix.Latitude, fix.Longitude, a.Place.Latitude, a.Place.Longitude);
            var margin = Math.Max(25, fix.AccuracyMeters);
            bool? now = d <= a.Place.RadiusM ? true : d > a.Place.RadiusM + margin ? false : null;
            if (now is null) continue;
            var had = _inside.TryGetValue(a.Key, out var before) ? before : (bool?)null;
            _inside[a.Key] = now.Value;
            if (had is null || had == now) continue;
            var fires = a.Transition == PlaceTransition.Arrive ? now.Value : !now.Value;
            if (!fires) continue;
            if (!a.Repeats)
            {
                if (_fired.Contains(a.Key)) continue;
                _fired.Add(a.Key);
                if (_fired.Count > MaxFired) _fired.RemoveRange(0, _fired.Count - MaxFired);
            }
            events.Add(new PlaceEvent(a));
        }
        return events;
    }
}
