using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Starter-project onboarding (Swift <c>Onboarding</c>): deterministic record ids, the per-account "seeded" flag kept in
/// <c>profiles.preferences.onboarding.starter</c>, the starter tasks' wording and the rules that tick each task off. Pure: nothing here touches
/// storage, the network or the UI. The ids are UUID v5 values under a fixed namespace, so two devices that both seed write the same rows.
/// </summary>
public static class Onboarding
{
    /// <summary>Flag version.</summary>
    public const int Version = 1;
    /// <summary>The starter project's name.</summary>
    public const string ProjectName = "Get to know Taskfold";
    /// <summary>The starter project's description.</summary>
    public const string ProjectIntro = "Learn Taskfold by doing. Each task checks itself off when you do it.";
    /// <summary>The project's colour (the editor palette's Blue).</summary>
    public const string ProjectColor = "#3b82f6";
    /// <summary>Namespace of every starter id. Fixed forever: changing it would duplicate projects on already-seeded accounts.</summary>
    public const string Namespace = "6f1d2c5e-3b7a-4e0d-9c41-5a8e0b7d2f13";

    /// <summary>The platform a starter project was seeded from (the names stored in the flag).</summary>
    public enum Platform { Mac, Ios }

    /// <summary>The six starter tasks, in display order.</summary>
    public enum Key { AddTask, Reschedule, Subtask, WorkingHours, Calendar, OtherDevice }

    /// <summary>The wire name stored in <c>platforms</c>: <c>macos</c> or <c>ios</c>.</summary>
    public static string Wire(Platform p) => p == Platform.Mac ? "macos" : "ios";
    /// <summary>The other platform.</summary>
    public static Platform Other(Platform p) => p == Platform.Mac ? Platform.Ios : Platform.Mac;
    /// <summary>"Mac" or "iPhone".</summary>
    public static string DeviceName(Platform p) => p == Platform.Mac ? "Mac" : "iPhone";
    /// <summary>The key's slug used in ids: <c>add-task</c>, <c>reschedule</c>, <c>subtask</c>, <c>working-hours</c>, <c>calendar</c>, <c>other-device</c>.</summary>
    public static string Slug(Key k) => k switch
    {
        Key.AddTask => "add-task", Key.Reschedule => "reschedule", Key.Subtask => "subtask", Key.WorkingHours => "working-hours", Key.Calendar => "calendar", _ => "other-device",
    };
    /// <summary>All six keys in order.</summary>
    public static IReadOnlyList<Key> Keys => Enum.GetValues<Key>();

    // ---- deterministic ids

    /// <summary>RFC 4122 version 5 UUID: SHA-1 of the namespace bytes then the UTF-8 name, version and variant bits set.</summary>
    public static string UuidV5(string ns, string name)
    {
        var nsBytes = Convert.FromHexString(ns.Replace("-", ""));
        var data = nsBytes.Concat(Encoding.UTF8.GetBytes(name)).ToArray();
        var b = SHA1.HashData(data)[..16];
        b[6] = (byte)((b[6] & 0x0F) | 0x50); b[8] = (byte)((b[8] & 0x3F) | 0x80);
        var h = Convert.ToHexString(b).ToLowerInvariant();
        return $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..]}";
    }

    static string Id(string account, string key) => UuidV5(Namespace, $"{account.ToLowerInvariant()}|starter-v{Version}|{key}");
    /// <summary>The starter project id for an account.</summary>
    public static string ProjectId(string account) => Id(account, "project");
    /// <summary>The id of one starter task.</summary>
    public static string TaskId(string account, Key key) => Id(account, Slug(key));
    /// <summary>The six task ids in order.</summary>
    public static IReadOnlyList<string> StarterTaskIds(string account) => Keys.Select(k => TaskId(account, k)).ToList();
    /// <summary>Which starter task an id is (case-insensitive), or null.</summary>
    public static Key? KeyForTask(string id, string account) => Keys.Select(k => (Key?)k).FirstOrDefault(k => TaskId(account, k!.Value) == id.ToLowerInvariant());
    /// <summary>True for the starter project or any starter task.</summary>
    public static bool IsStarter(string id, string account) => id.ToLowerInvariant() == ProjectId(account) || KeyForTask(id, account) is not null;

    // ---- the flag

    /// <summary>The per-account onboarding state.</summary>
    public sealed record Flag(int Version = Onboarding.Version, string? SeededAt = null, bool Dismissed = false, IReadOnlyList<string>? Platforms = null, bool Skipped = false)
    {
        /// <summary>Platforms that have opened this account's starter project; "other device" ticks when both are here.</summary>
        public IReadOnlyList<string> PlatformList => Platforms ?? [];

        /// <summary>The stored document: <c>{version, dismissed, platforms (sorted), seeded_at?, skipped?}</c>.</summary>
        public JsonObject Document()
        {
            var o = new JsonObject { ["version"] = Version, ["dismissed"] = Dismissed, ["platforms"] = Rec.ArrayOf(PlatformList.OrderBy(p => p, StringComparer.Ordinal)) };
            if (SeededAt is not null) o["seeded_at"] = SeededAt;
            if (Skipped) o["skipped"] = true;
            return o;
        }

        /// <summary>Reads a stored document; null when it is not an object with a whole-number <c>version</c>.</summary>
        public static Flag? Parse(JsonNode? json)
        {
            if (json is not JsonObject f || SharedWire.Integer(f["version"]) is not { } v) return null;
            var seeded = f.StrOr("seeded_at");
            return new Flag((int)v, seeded.Length > 0 ? seeded : null, f.Bool("dismissed"), (f.Arr("platforms") ?? []).Select(n => (n as JsonValue)?.TryGetValue<string>(out var s) == true ? s : "").Where(s => s.Length > 0).ToList(), f.Bool("skipped"));
        }
    }

    /// <summary>The flag inside a <c>preferences</c> document, or null.</summary>
    public static Flag? FlagIn(JsonNode? preferences)
        => preferences is JsonObject root && root.Obj("onboarding") is { } onboarding && onboarding["starter"] is { } starter ? Flag.Parse(starter) : null;

    /// <summary><paramref name="preferences"/> with the starter flag replaced and every other key (the web app's, other onboarding keys) kept.</summary>
    public static JsonObject Writing(Flag flag, JsonNode? preferences)
    {
        var root = (preferences as JsonObject)?.Clone() ?? new JsonObject();
        var onboarding = root.Obj("onboarding")?.Clone() ?? new JsonObject();
        onboarding["starter"] = flag.Document();
        root["onboarding"] = onboarding;
        return root;
    }

    /// <summary>The flag with <paramref name="platform"/> added once, platforms sorted.</summary>
    public static Flag Adding(Platform platform, Flag flag)
        => flag.PlatformList.Contains(Wire(platform)) ? flag : flag with { Platforms = flag.PlatformList.Append(Wire(platform)).OrderBy(p => p, StringComparer.Ordinal).ToList() };

    /// <summary>
    /// The write that stores the flag in the profile's <c>preferences</c>: an insert-only POST of <c>{id, user_id, preferences}</c> when the profile row does not
    /// exist yet, otherwise a PATCH of <c>preferences</c> against the old value as baseline.
    /// </summary>
    public static Mutation FlagWrite(string userId, JsonObject? profile, Flag flag)
    {
        var old = profile?["preferences"];
        var prefs = Writing(flag, old as JsonObject);
        if (profile is null || profile.Id().Length == 0)
            return new Mutation { Table = "profiles", RecordId = userId, Method = Mutation.Post, InsertOnly = true, Fields = new JsonObject { ["id"] = userId, ["user_id"] = userId, ["preferences"] = prefs } };
        return new Mutation { Table = "profiles", RecordId = profile.Id(), Method = Mutation.Patch, Fields = new JsonObject { ["preferences"] = prefs }, Baseline = new JsonObject { ["preferences"] = old?.DeepClone() } };
    }

    // ---- copy

    /// <summary>One starter task's wording.</summary>
    public sealed record Copy(string Title, string Note);

    /// <summary>
    /// The wording for a starter task. Titles are the same on both platforms; notes name the gesture in the wording of the device that seeded the project.
    /// Only Mac and iPhone wording exists; a Windows variant is a product decision this port does not invent.
    /// </summary>
    public static Copy CopyFor(Key key, Platform platform, bool localMode)
    {
        var mac = platform == Platform.Mac;
        switch (key)
        {
            case Key.AddTask:
                return new Copy("Add your first task", mac ? "Press ⌘N and type “Call mum tomorrow 5pm p1”. Taskfold picks out the date and priority." : "Tap + and type “Call mum tomorrow 5pm p1”. Taskfold picks out the date and priority.");
            case Key.Reschedule:
                return new Copy("Drag this task to tomorrow", mac ? "Drop it on Upcoming in the sidebar, or drag it to tomorrow in Calendar." : "Press and hold, then drop it on tomorrow in Upcoming or Calendar.");
            case Key.Subtask:
                return new Copy("Open this task and add a subtask", mac ? "Select it to open the inspector, then add a step under Subtasks." : "Tap it to open the details, then add a step under Subtasks.");
            case Key.WorkingHours:
                return new Copy("Set your working hours", mac ? "Taskfold plans your day inside them. Change them any time in Calendar, under Planner settings." : "Taskfold plans your day inside them. Change them any time in Settings ▸ Working hours.");
            case Key.Calendar:
                return new Copy("Connect your calendar", mac ? "See your meetings next to your tasks. In Calendar, show the day panel, open Planner settings and choose a calendar." : "See your meetings next to your tasks. In Settings ▸ Calendars, connect and choose a calendar.");
            default:
                var device = DeviceName(Other(platform));
                return localMode ? new Copy($"Sign in to sync with {device}", $"Your tasks stay on this {DeviceName(platform)} until you sign in.") : new Copy($"Get Taskfold on {device}", "Sign in with the same account and everything is there.");
        }
    }

    /// <summary>What the toast says when a task ticks itself off.</summary>
    public static string Celebration(Key key) => key switch
    {
        Key.AddTask => "Nice, that's how you add tasks.", Key.Reschedule => "Nice, that's how you reschedule.", Key.Subtask => "Nice, big tasks start small.",
        Key.WorkingHours => "Your working hours are set.", Key.Calendar => "Your calendar is connected.", _ => "Taskfold is on your other device.",
    };

    // ---- seeding

    /// <summary>
    /// The project and its six tasks as create-only writes. The same account always gets the same ids. Tasks are stamped one second apart, newest first, so the
    /// lesson reads in order. Only the reschedule task has a due date (<paramref name="today"/>). <paramref name="completed"/> marks tasks that are already true.
    /// </summary>
    public static List<Mutation> SeedMutations(string account, Platform platform, bool localMode, DateOnly today, DateTimeOffset now, ISet<Key>? completed = null)
    {
        var project = new JsonObject
        {
            ["id"] = ProjectId(account), ["user_id"] = account, ["name"] = ProjectName, ["color"] = ProjectColor, ["order_index"] = 0, ["description"] = ProjectIntro,
        };
        var changes = new List<Mutation> { new() { Table = "projects", RecordId = project.Id(), Method = Mutation.Post, Fields = project, InsertOnly = true } };
        var index = 0;
        foreach (var key in Keys)
        {
            var text = CopyFor(key, platform, localMode);
            var task = MultiLineCapture.NewTask(account, project.Id(), now.AddSeconds(-index));
            task["id"] = TaskId(account, key); task["title"] = text.Title; task["description"] = text.Note;
            if (key == Key.Reschedule) task["due_date"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (completed?.Contains(key) == true) task["completed"] = true;
            changes.Add(new Mutation { Table = "tasks", RecordId = task.Id(), Method = Mutation.Post, Fields = task, InsertOnly = true });
            index++;
        }
        return changes;
    }

    // ---- progress

    /// <summary>How many starter tasks are done.</summary>
    public sealed record Progress(IReadOnlySet<Key> Done)
    {
        /// <summary>Total tasks.</summary>
        public int Total => Keys.Count;
        /// <summary>Tasks done.</summary>
        public int Count => Done.Count;
        /// <summary>All done.</summary>
        public bool Finished => Count == Total;
        /// <summary>Done divided by total.</summary>
        public double Fraction => (double)Count / Total;
    }

    /// <summary>Reads progress from the stored tasks, so a manual completion counts exactly like an automatic one.</summary>
    public static Progress ProgressOf(IEnumerable<JsonObject> tasks, string account)
    {
        var done = new HashSet<Key>();
        foreach (var t in tasks.Where(t => t.Bool("completed"))) if (KeyForTask(t.Id(), account) is { } k) done.Add(k);
        return new Progress(done);
    }

    // ---- auto-complete

    /// <summary>What happened in the app that a starter task may be waiting for.</summary>
    public abstract record Event
    {
        /// <summary>Quick Add created a task; <c>Groups</c> are the token groups it recognised.</summary>
        public sealed record QuickAdd(string TaskId, IReadOnlyList<string> Groups) : Event;
        /// <summary>Writes the store just committed.</summary>
        public sealed record Mutations(IReadOnlyList<Mutation> Changes) : Event;
        /// <summary>"Set up your day" was saved.</summary>
        public sealed record SetupSaved : Event;
        /// <summary>A calendar is connected and at least one is selected.</summary>
        public sealed record CalendarConnected : Event;
        /// <summary>The account's flag now lists these platforms.</summary>
        public sealed record Platforms(IReadOnlyList<string> Names) : Event;
    }

    /// <summary>Quick Add counts when the text carried a date, a time or a priority.</summary>
    public static readonly IReadOnlySet<string> QuickAddGroups = new HashSet<string> { "priority", "due_date", "due_time" };

    /// <summary>Which of the still-open starter tasks <paramref name="ev"/> completes. Pure: the caller decides what to write.</summary>
    public static List<Key> Completions(Event ev, string account, ISet<Key> open, DateOnly today)
    {
        var result = new List<Key>();
        void Hit(Key k) { if (open.Contains(k) && !result.Contains(k)) result.Add(k); }
        switch (ev)
        {
            case Event.QuickAdd q:
                if (!IsStarter(q.TaskId, account) && q.Groups.Any(QuickAddGroups.Contains)) Hit(Key.AddTask);
                break;
            case Event.SetupSaved: Hit(Key.WorkingHours); break;
            case Event.CalendarConnected: Hit(Key.Calendar); break;
            case Event.Platforms p:
                if (p.Names.Contains(Wire(Platform.Mac)) && p.Names.Contains(Wire(Platform.Ios))) Hit(Key.OtherDevice);
                break;
            case Event.Mutations m:
                var tomorrow = today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                foreach (var c in m.Changes)
                {
                    switch (c.Table, c.Method)
                    {
                        case ("tasks", Mutation.Patch):
                            if (KeyForTask(c.RecordId, account) == Key.Reschedule && c.Fields.Str("due_date") == tomorrow) Hit(Key.Reschedule);
                            break;
                        case ("tasks", Mutation.Post):
                            if (!IsStarter(c.RecordId, account) && c.Fields.StrOr("parent_id").Length > 0) Hit(Key.Subtask);
                            break;
                        case ("view_preferences", Mutation.Post or Mutation.Patch):
                            if (c.RecordId == "planner" && c.Fields.ContainsKey("working_hours") && c.Fields["working_hours"] is not null) Hit(Key.WorkingHours);
                            break;
                    }
                }
                break;
        }
        return result;
    }
}

/// <summary>Profile edits (the name on the Account screen) and the avatar address rule.</summary>
public static class AccountProfile
{
    /// <summary>
    /// The write for saving the display name: a PATCH of <c>display_name</c> and <c>updated_at</c> against the old values, or an insert-only POST of
    /// <c>{id, user_id, display_name, updated_at}</c> when the profile row does not exist yet. As on the Mac, <c>updated_at</c> is always part of a save,
    /// so the PATCH is never empty.
    /// </summary>
    public static Mutation NameChange(string userId, JsonObject? profile, string name, DateTimeOffset now)
    {
        var stamp = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        if (profile is null || profile.Id().Length == 0)
            return new Mutation { Table = "profiles", RecordId = userId, Method = Mutation.Post, InsertOnly = false, Fields = new JsonObject { ["id"] = userId, ["user_id"] = userId, ["display_name"] = name, ["updated_at"] = stamp } };
        var changed = new JsonObject();
        if (!Rec.Same(profile["display_name"], JsonValue.Create(name))) changed["display_name"] = name;
        changed["updated_at"] = stamp;
        var baseline = new JsonObject();
        foreach (var k in changed) baseline[k.Key] = profile[k.Key]?.DeepClone();
        return new Mutation { Table = "profiles", RecordId = profile.Id(), Method = Mutation.Patch, Fields = changed, Baseline = baseline };
    }

    /// <summary>An avatar address: https with a host. Surrounding whitespace is ignored; anything else is null.</summary>
    public static Uri? AvatarUrl(string value)
        => Uri.TryCreate(value.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host.Length > 0 ? u : null;

    /// <summary>The uploaded avatar when valid, else the sign-in provider's.</summary>
    public static Uri? ResolvedAvatar(string uploaded, Uri? provider) => AvatarUrl(uploaded) ?? provider;
}

/// <summary>
/// Keeps an editable profile name with its workspace; background sync must not erase typing (Swift <c>ProfileNameDraft</c>). A new account or
/// workspace generation, or an untouched field, takes the synced name; typed text is kept.
/// </summary>
public sealed class ProfileNameDraft
{
    string? _account; string? _generation;
    string _source = "";
    /// <summary>The text being edited.</summary>
    public string Text { get; set; } = "";

    /// <summary>Takes a synced name for this workspace.</summary>
    public void Refresh(string account, string generation, string name)
    {
        var changed = _account != account || _generation != generation;
        if (changed || Text == _source) Text = name;
        _account = account; _generation = generation; _source = name;
    }

    /// <summary>Whether the draft belongs to this exact workspace.</summary>
    public bool Matches(string account, string generation) => _account == account && _generation == generation;
}
