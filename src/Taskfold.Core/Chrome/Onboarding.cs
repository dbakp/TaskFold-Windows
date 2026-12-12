using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Starter-project onboarding, as on the Mac (<c>Core/Onboarding.swift</c>): deterministic record ids, the synced flag in
/// <c>profiles.preferences.onboarding.starter</c>, the wording of the six starter tasks and the rules that tick them off.
/// Pure: nothing here touches storage, the network or the UI.
/// </summary>
public static class Onboarding
{
    /// <summary>Flag version.</summary>
    public const int Version = 1;
    /// <summary>Project name.</summary>
    public const string ProjectName = "Get to know Taskfold";
    /// <summary>Project description.</summary>
    public const string ProjectIntro = "Learn Taskfold by doing. Each task checks itself off when you do it.";
    /// <summary>The editor palette's blue.</summary>
    public const string ProjectColor = "#3b82f6";
    /// <summary>Namespace of every starter id. Fixed forever (the same one the Mac and iOS use).</summary>
    public static readonly Guid Namespace = Guid.Parse("6F1D2C5E-3B7A-4E0D-9C41-5A8E0B7D2F13");

    /// <summary>The platforms that write the flag; the "other device" task ticks once two of them are in it.</summary>
    public const string PlatformWindows = "windows", PlatformMac = "macos", PlatformIos = "ios";

    /// <summary>The six starter tasks, in display order.</summary>
    public enum Key { AddTask, Reschedule, Subtask, WorkingHours, Calendar, OtherDevice }

    /// <summary>Wire name of a key (<c>add-task</c>, <c>other-device</c> ...).</summary>
    public static string Raw(this Key key) => key switch
    {
        Key.AddTask => "add-task", Key.Reschedule => "reschedule", Key.Subtask => "subtask", Key.WorkingHours => "working-hours",
        Key.Calendar => "calendar", _ => "other-device",
    };

    /// <summary>Every key in order.</summary>
    public static readonly IReadOnlyList<Key> Keys = Enum.GetValues<Key>();

    // ---- Deterministic ids ----

    /// <summary>RFC 4122 version 5 UUID (SHA-1 of the namespace bytes in network order, then the UTF-8 name).</summary>
    public static Guid UuidV5(Guid ns, string name)
    {
        var nsBytes = ns.ToByteArray();
        // Guid.ToByteArray is little-endian for the first three groups; the UUID wants network order.
        (nsBytes[0], nsBytes[1], nsBytes[2], nsBytes[3]) = (nsBytes[3], nsBytes[2], nsBytes[1], nsBytes[0]);
        (nsBytes[4], nsBytes[5]) = (nsBytes[5], nsBytes[4]);
        (nsBytes[6], nsBytes[7]) = (nsBytes[7], nsBytes[6]);
        var hash = SHA1.HashData([.. nsBytes, .. Encoding.UTF8.GetBytes(name)]);
        var b = hash[..16];
        b[6] = (byte)((b[6] & 0x0F) | 0x50);
        b[8] = (byte)((b[8] & 0x3F) | 0x80);
        (b[0], b[1], b[2], b[3]) = (b[3], b[2], b[1], b[0]);
        (b[4], b[5]) = (b[5], b[4]);
        (b[6], b[7]) = (b[7], b[6]);
        return new Guid(b);
    }

    static string Id(string account, string key) => UuidV5(Namespace, $"{account.ToLowerInvariant()}|starter-v{Version}|{key}").ToString("D").ToLowerInvariant();

    /// <summary>The starter project's id for an account.</summary>
    public static string ProjectId(string account) => Id(account, "project");
    /// <summary>A starter task's id for an account.</summary>
    public static string TaskId(string account, Key key) => Id(account, key.Raw());
    /// <summary>All six task ids.</summary>
    public static List<string> StarterTaskIds(string account) => Keys.Select(k => TaskId(account, k)).ToList();
    /// <summary>The key a task id belongs to, or null.</summary>
    public static Key? KeyForTask(string id, string account) => Keys.Cast<Key?>().FirstOrDefault(k => TaskId(account, k!.Value) == id.ToLowerInvariant());
    /// <summary>The id is the starter project or one of its tasks.</summary>
    public static bool IsStarter(string id, string account) => id.ToLowerInvariant() == ProjectId(account) || KeyForTask(id, account) is not null;

    // ---- The flag ----

    /// <summary>The synced onboarding flag.</summary>
    public sealed record Flag(int Version = Onboarding.Version, string? SeededAt = null, bool Dismissed = false, IReadOnlyList<string>? Platforms = null, bool Skipped = false)
    {
        /// <summary>Platforms that opened this account's starter project.</summary>
        public IReadOnlyList<string> PlatformList => Platforms ?? [];

        /// <summary>The stored document.</summary>
        public JsonObject Document()
        {
            var o = new JsonObject { ["version"] = Version, ["dismissed"] = Dismissed, ["platforms"] = Rec.ArrayOf(PlatformList.OrderBy(p => p, StringComparer.Ordinal)) };
            if (SeededAt is not null) o["seeded_at"] = SeededAt;
            if (Skipped) o["skipped"] = true;
            return o;
        }

        /// <summary>Reads a stored flag; null when it is not one.</summary>
        public static Flag? From(JsonNode? node)
        {
            if (node is not JsonObject o || Row.NumberOf(o["version"]) is not { } v || !double.IsFinite(v) || Math.Round(v) != v) return null;
            var seeded = o.StrOr("seeded_at");
            return new Flag((int)v, seeded.Length > 0 ? seeded : null, o.Bool("dismissed"), o.Strings("platforms").Where(p => p.Length > 0).ToList(), o.Bool("skipped"));
        }
    }

    /// <summary>The starter flag inside a profile's <c>preferences</c>.</summary>
    public static Flag? FlagIn(JsonNode? preferences) => Flag.From((preferences as JsonObject)?.Obj("onboarding")?["starter"]);

    /// <summary><paramref name="preferences"/> with the flag replaced and every other key kept.</summary>
    public static JsonObject Writing(Flag flag, JsonNode? preferences)
    {
        var root = (preferences as JsonObject)?.Clone() ?? new JsonObject();
        var onboarding = root.Obj("onboarding")?.Clone() ?? new JsonObject();
        onboarding["starter"] = flag.Document();
        root["onboarding"] = onboarding;
        return root;
    }

    /// <summary>The flag with the platform added.</summary>
    public static Flag Adding(string platform, Flag flag)
        => flag.PlatformList.Contains(platform) ? flag : flag with { Platforms = flag.PlatformList.Append(platform).OrderBy(p => p, StringComparer.Ordinal).ToList() };

    // ---- Copy ----

    /// <summary>Title and note of a starter task.</summary>
    public sealed record Copy(string Title, string Note);

    /// <summary>The wording (titles match the Mac and iOS so a project seeded anywhere reads correctly everywhere).</summary>
    public static Copy CopyFor(Key key, bool localMode) => key switch
    {
        Key.AddTask => new("Add your first task", "Press Ctrl+N and type “Call mum tomorrow 5pm p1”. Taskfold picks out the date and priority."),
        Key.Reschedule => new("Drag this task to tomorrow", "Drop it on Upcoming in the sidebar, or drag it to tomorrow in Calendar."),
        Key.Subtask => new("Open this task and add a subtask", "Select it to open the details, then add a step under Subtasks."),
        Key.WorkingHours => new("Set your working hours", "Taskfold plans your day inside them. Change them any time in Settings ▸ Planning."),
        Key.Calendar => new("Connect your calendar", "See your meetings next to your tasks. In Settings ▸ Calendars, add a calendar address."),
        _ => localMode ? new("Sign in to sync with your phone", "Your tasks stay on this PC until you sign in.") : new("Get Taskfold on your phone", "Sign in with the same account and everything is there."),
    };

    /// <summary>The line shown when a starter task ticks itself off.</summary>
    public static string Celebration(Key key) => key switch
    {
        Key.AddTask => "Nice, that's how you add tasks.", Key.Reschedule => "Nice, that's how you reschedule.", Key.Subtask => "Nice, big tasks start small.",
        Key.WorkingHours => "Your working hours are set.", Key.Calendar => "Your calendar is connected.", _ => "Taskfold is on your other device.",
    };

    /// <summary>
    /// The toast when starter tasks tick themselves off: the lesson's line and how far along the project is. The last one says so
    /// (<paramref name="done"/> counts the tasks that are done after the tick).
    /// </summary>
    public static string ToastLine(Key key, int done)
        => done >= Keys.Count ? $"You're all set. {Keys.Count} of {Keys.Count} done." : $"{Celebration(key)} {done} of {Keys.Count} done.";

    // ---- Who gets a starter project ----

    /// <summary>What the first-run check does with an account.</summary>
    public enum Gate
    {
        /// <summary>The account has a flag already (seeded, skipped or dismissed): leave it alone.</summary>
        Leave,
        /// <summary>The account has work of its own: write the flag as skipped and dismissed, show nothing.</summary>
        Skip,
        /// <summary>A new, empty account: seed the starter project and show the setup and the welcome.</summary>
        Seed,
    }

    /// <summary>
    /// Work the person made, which an account must not be given a starter project on top of: any project or task that is not the
    /// starter's own (the Mac's <c>holdsEstablishedWork</c>).
    /// </summary>
    public static bool HoldsEstablishedWork(IEnumerable<JsonObject> projects, IEnumerable<JsonObject> tasks, string account)
        => projects.Any(p => !p.Id().Equals(ProjectId(account), StringComparison.OrdinalIgnoreCase)) || tasks.Any(t => KeyForTask(t.Id(), account) is null);

    /// <summary>Decides what the first-run check does.</summary>
    public static Gate GateFor(Flag? flag, bool holdsWork) => flag is not null ? Gate.Leave : holdsWork ? Gate.Skip : Gate.Seed;

    /// <summary>The flag of an account that had work of its own: nothing was seeded and nothing will be asked.</summary>
    public static Flag SkippedFlag(string? platform = null) => new(Dismissed: true, Platforms: platform is null ? [] : [platform], Skipped: true);

    /// <summary>The planner row has working hours stored (so "Set up your day" is not asked and the starter task starts done).</summary>
    public static bool WorkingHoursSet(JsonObject? plannerRow) => plannerRow?["working_hours"] is not null;

    // ---- Seeding ----

    /// <summary>The project and its six tasks as create-only mutations. The same account always gets the same ids.</summary>
    public static List<Mutation> SeedMutations(string account, bool localMode, DateOnly today, DateTimeOffset now, ISet<Key>? completed = null)
    {
        var project = new JsonObject
        {
            ["id"] = ProjectId(account), ["user_id"] = account, ["name"] = ProjectName, ["color"] = ProjectColor, ["order_index"] = 0, ["description"] = ProjectIntro,
        };
        var changes = new List<Mutation> { new() { Table = "projects", RecordId = ProjectId(account), Method = Mutation.Post, Fields = project, InsertOnly = true } };
        for (var i = 0; i < Keys.Count; i++)
        {
            var key = Keys[i];
            var text = CopyFor(key, localMode);
            // One second apart, newest first: lists show the newest task on top, so the lesson reads in order.
            var task = MutationCapture.NewTask(account, ProjectId(account), key == Key.Reschedule ? today : null, new FixedTime(now.AddSeconds(-i)));
            task["id"] = TaskId(account, key);
            task["title"] = text.Title; task["description"] = text.Note;
            if (completed?.Contains(key) == true) task["completed"] = true;
            changes.Add(new Mutation { Table = "tasks", RecordId = TaskId(account, key), Method = Mutation.Post, Fields = task, InsertOnly = true });
        }
        return changes;
    }

    sealed class FixedTime(DateTimeOffset at) : TimeProvider { public override DateTimeOffset GetUtcNow() => at.ToUniversalTime(); }

    // ---- Progress ----

    /// <summary>How many starter tasks are done.</summary>
    public sealed record Progress(IReadOnlySet<Key> Done)
    {
        /// <summary>Always six.</summary>
        public int Total => Keys.Count;
        /// <summary>Done count.</summary>
        public int Count => Done.Count;
        /// <summary>All done.</summary>
        public bool Finished => Count == Total;
    }

    /// <summary>Progress read from the stored tasks, so a manual completion counts like an automatic one.</summary>
    public static Progress ProgressOf(IEnumerable<JsonObject> tasks, string account)
    {
        var done = new HashSet<Key>();
        foreach (var task in tasks)
            if (task.Bool("completed") && KeyForTask(task.Id(), account) is { } key) done.Add(key);
        return new Progress(done);
    }

    // ---- Auto-complete ----

    /// <summary>Which still-open starter tasks a set of committed mutations completes.</summary>
    public static List<Key> Completions(IEnumerable<Mutation> changes, string account, ISet<Key> open, DateOnly today, IReadOnlyList<string>? platforms = null)
    {
        var result = new List<Key>();
        void Hit(Key key) { if (open.Contains(key) && !result.Contains(key)) result.Add(key); }
        var tomorrow = Wire.Day(today.AddDays(1));
        foreach (var change in changes)
        {
            switch (change.Table, change.Method)
            {
                case ("tasks", Mutation.Patch):
                    if (KeyForTask(change.RecordId, account) == Key.Reschedule && change.Fields.Str("due_date") == tomorrow) Hit(Key.Reschedule);
                    break;
                case ("tasks", Mutation.Post):
                    if (!IsStarter(change.RecordId, account) && change.Fields.StrOr("parent_id").Length > 0) Hit(Key.Subtask);
                    break;
                case ("view_preferences", Mutation.Post or Mutation.Patch):
                    if (change.RecordId == "planner" && change.Fields["working_hours"] is not null) Hit(Key.WorkingHours);
                    break;
            }
        }
        if (platforms is not null && OnPhoneToo(platforms)) Hit(Key.OtherDevice);
        return result;
    }

    /// <summary>The phone and a computer have both opened the account (the Mac's "both platforms" rule, with Windows as a computer).</summary>
    public static bool OnPhoneToo(IEnumerable<string> platforms)
    {
        var set = platforms.ToHashSet();
        return set.Contains(PlatformIos) && (set.Contains(PlatformMac) || set.Contains(PlatformWindows));
    }

    /// <summary>Quick Add counted: the "add your first task" step ticks when the text carried a date, a time or a priority.</summary>
    public static List<Key> QuickAddCompletions(string taskId, string account, IEnumerable<string> groups, ISet<Key> open)
        => QuickAddCounts(taskId, account, groups) && open.Contains(Key.AddTask) ? [Key.AddTask] : [];

    /// <summary>A calendar is connected: the "connect your calendar" step ticks.</summary>
    public static List<Key> CalendarCompletions(bool connected, ISet<Key> open) => connected && open.Contains(Key.Calendar) ? [Key.Calendar] : [];

    /// <summary>A quick-add counts when the text carried a date, a time or a priority.</summary>
    public static bool QuickAddCounts(string taskId, string account, IEnumerable<string> groups)
        => !IsStarter(taskId, account) && groups.Any(g => g is "priority" or "due_date" or "due_time");
}
