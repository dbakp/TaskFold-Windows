using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Remembers which reminders have already been shown, by signature, so a reminder never appears twice
/// (restart, repeated sync, catch-up after sleep). Stored as a small JSON array in settings.json.
/// </summary>
public sealed class ReminderLedger
{
    /// <summary>AppSettings key.</summary>
    public const string SettingsKey = "firedReminders";
    /// <summary>Entries older than this are forgotten (their reminder dates are long past).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    /// <summary>Most entries kept.</summary>
    public const int MaxEntries = 1000;

    readonly Dictionary<string, long> fired = new(StringComparer.Ordinal);

    /// <summary>Reads a stored ledger; unreadable data gives an empty ledger.</summary>
    public ReminderLedger(JsonNode? stored = null)
    {
        if (stored is not JsonArray array) return;
        foreach (var item in array)
        {
            if (item is JsonObject o && o["s"] is JsonValue s && s.TryGetValue<string>(out var sig) && sig.Length > 0
                && o["t"] is JsonValue t && t.TryGetValue<long>(out var at))
                fired[sig] = at;
        }
    }

    /// <summary>How many signatures are remembered.</summary>
    public int Count => fired.Count;

    /// <summary>
    /// True when this reminder was shown already. Only the current signature is used: the legacy signature does not include the
    /// task id, so two tasks planned for the same minute would share it and the second reminder would be swallowed.
    /// </summary>
    public bool Has(DueReminder reminder) => fired.ContainsKey(reminder.Signature);

    /// <summary>Whether a signature is remembered.</summary>
    public bool HasSignature(string signature) => fired.ContainsKey(signature);

    /// <summary>Records a signature as shown at <paramref name="at"/>.</summary>
    public void MarkSignature(string signature, DateTimeOffset at) { if (signature.Length > 0) fired[signature] = at.ToUnixTimeMilliseconds(); }

    /// <summary>Records a reminder as shown at <paramref name="at"/>.</summary>
    public void Mark(DueReminder reminder, DateTimeOffset at)
    {
        fired[reminder.Signature] = at.ToUnixTimeMilliseconds();
    }

    /// <summary>Drops old entries and caps the size (oldest go first).</summary>
    public bool Prune(DateTimeOffset now)
    {
        var before = fired.Count;
        var cutoff = (now - Retention).ToUnixTimeMilliseconds();
        foreach (var key in fired.Where(p => p.Value < cutoff).Select(p => p.Key).ToList()) fired.Remove(key);
        if (fired.Count > MaxEntries)
            foreach (var key in fired.OrderBy(p => p.Value).Take(fired.Count - MaxEntries).Select(p => p.Key).ToList()) fired.Remove(key);
        return fired.Count != before;
    }

    /// <summary>The stored form.</summary>
    public JsonArray ToJson()
    {
        var array = new JsonArray();
        foreach (var (sig, at) in fired.OrderBy(p => p.Value)) array.Add(new JsonObject { ["s"] = sig, ["t"] = at });
        return array;
    }
}

/// <summary>A snoozed reminder waiting to be shown again.</summary>
public sealed record SnoozedReminder(string TaskId, string SpecId, string Signature, long OriginalMs, long FireAtMs, int Minutes)
{
    /// <summary>When it comes back.</summary>
    public DateTimeOffset FireAt => DateTimeOffset.FromUnixTimeMilliseconds(FireAtMs);
    /// <summary>The occurrence it belongs to.</summary>
    public DateTimeOffset Original => DateTimeOffset.FromUnixTimeMilliseconds(OriginalMs);
}

/// <summary>Snoozed reminders, persisted so a restart does not lose them.</summary>
public sealed class SnoozeQueue
{
    /// <summary>AppSettings key.</summary>
    public const string SettingsKey = "snoozedReminders";
    /// <summary>Most snoozes kept.</summary>
    public const int MaxEntries = 200;

    readonly List<SnoozedReminder> items = new();

    /// <summary>Reads a stored queue; unreadable entries are dropped.</summary>
    public SnoozeQueue(JsonNode? stored = null)
    {
        if (stored is not JsonArray array) return;
        foreach (var item in array)
        {
            if (item is not JsonObject o) continue;
            try
            {
                var entry = new SnoozedReminder(Text(o["task"]), Text(o["spec"]), Text(o["sig"]), Long(o["orig"]), Long(o["at"]), (int)Long(o["min"]));
                if (entry.TaskId.Length > 0 && entry.SpecId.Length > 0 && entry.Signature.Length > 0 && ReminderSnooze.ValidMinutes(entry.Minutes)) items.Add(entry);
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException) { /* skip a damaged entry */ }
        }
    }

    static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static long Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;

    /// <summary>Snoozes waiting, soonest first.</summary>
    public IReadOnlyList<SnoozedReminder> Items => items.OrderBy(i => i.FireAtMs).ToList();

    /// <summary>Snoozes whose time has come.</summary>
    public IReadOnlyList<SnoozedReminder> Due(DateTimeOffset now) => items.Where(i => i.FireAtMs <= now.ToUnixTimeMilliseconds()).OrderBy(i => i.FireAtMs).ToList();

    /// <summary>The next snooze time after <paramref name="now"/>, if any.</summary>
    public DateTimeOffset? Next(DateTimeOffset now) => items.Where(i => i.FireAtMs > now.ToUnixTimeMilliseconds()).Select(i => (DateTimeOffset?)i.FireAt).Min();

    /// <summary>Snoozes a reminder by <paramref name="minutes"/> of elapsed time from <paramref name="now"/>; a second snooze of the same reminder replaces the first.</summary>
    public SnoozedReminder? Add(DueReminder reminder, int minutes, DateTimeOffset now)
    {
        if (!ReminderSnooze.ValidMinutes(minutes)) return null;
        items.RemoveAll(i => i.TaskId == reminder.TaskId && i.SpecId == reminder.SpecId && i.Signature == reminder.Signature);
        var entry = new SnoozedReminder(reminder.TaskId, reminder.SpecId, reminder.Signature, reminder.Date.ToUnixTimeMilliseconds(),
            now.AddMinutes(minutes).ToUnixTimeMilliseconds(), minutes);
        items.Add(entry);
        while (items.Count > MaxEntries) items.Remove(items.OrderBy(i => i.FireAtMs).First());
        return entry;
    }

    /// <summary>Removes the snoozes Windows already delivered while the app was closed.</summary>
    public int RemoveDelivered(string signature, long fireAtMs) => items.RemoveAll(i => i.Signature == signature && i.FireAtMs == fireAtMs);

    /// <summary>Removes a snooze after it was shown (or when its task is gone).</summary>
    public bool Remove(SnoozedReminder entry) => items.Remove(entry);

    /// <summary>The stored form.</summary>
    public JsonArray ToJson()
    {
        var array = new JsonArray();
        foreach (var i in items)
            array.Add(new JsonObject { ["task"] = i.TaskId, ["spec"] = i.SpecId, ["sig"] = i.Signature, ["orig"] = i.OriginalMs, ["at"] = i.FireAtMs, ["min"] = i.Minutes });
        return array;
    }
}

/// <summary>Packs the facts a toast button needs to re-check a reminder into <see cref="NotificationAction.ReminderId"/>.</summary>
public static class ReminderToken
{
    /// <summary>The token: spec id, signature and original time (ms) joined with <c>~</c>.</summary>
    public static string Encode(DueReminder reminder)
        => reminder.SpecId + "~" + reminder.Signature + "~" + reminder.Date.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads a token; false when it is not one of ours.</summary>
    public static bool TryParse(string? token, out string specId, out string signature, out DateTimeOffset original)
    {
        specId = signature = ""; original = default;
        if (string.IsNullOrEmpty(token)) return false;
        var parts = token.Split('~');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0) return false;
        if (!long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)) return false;
        if (ReminderClock.FromMilliseconds(ms) is not { } date) return false;
        specId = parts[0]; signature = parts[1]; original = date;
        return true;
    }
}

/// <summary>What to show now, and when to look again.</summary>
public sealed record ReminderDecision(IReadOnlyList<DueReminder> Fire, DateTimeOffset? NextAt);

/// <summary>Decides which reminders are due. Pure: the caller shows the toasts and records them in the ledger.</summary>
public static class ReminderPlanner
{
    /// <summary>A reminder this much older than now is stale (the app was closed for a long time) and is not shown.</summary>
    public static readonly TimeSpan MaxLateness = TimeSpan.FromHours(12);

    /// <summary>Reminders due at <paramref name="now"/> that were not shown yet, and the next time something becomes due.</summary>
    public static ReminderDecision Evaluate(IEnumerable<JsonObject> tasks, TimeZoneInfo zone, DateTimeOffset now, ReminderLedger ledger, TimeSpan? maxLateness = null)
    {
        var limit = maxLateness ?? MaxLateness;
        var fire = new List<DueReminder>();
        DateTimeOffset? next = null;
        foreach (var reminder in DueReminder.Events(tasks, zone, now))
        {
            if (reminder.Date > now)
            {
                if (next is null || reminder.Date < next) next = reminder.Date;
                continue;
            }
            if (now - reminder.Date > limit) continue;
            if (ledger.Has(reminder)) continue;
            fire.Add(reminder);
        }
        return new ReminderDecision(fire, next);
    }
}

/// <summary>A toast handed to Windows to show later (while the app is closed).</summary>
public sealed record ScheduledToast(string Tag, string Signature, long AtMs, bool IsSnooze = false);

/// <summary>
/// The toasts scheduled with Windows when the app last quit. On the next start, those whose time has passed were delivered by
/// Windows (so they are recorded as shown instead of repeated) and the rest are cancelled, because the running app shows reminders itself.
/// </summary>
public sealed class ScheduledToastLog
{
    /// <summary>AppSettings key.</summary>
    public const string SettingsKey = "scheduledToasts";

    readonly List<ScheduledToast> items = new();

    /// <summary>Reads a stored log; damaged entries are dropped.</summary>
    public ScheduledToastLog(JsonNode? stored = null)
    {
        if (stored is not JsonArray array) return;
        foreach (var item in array)
        {
            if (item is not JsonObject o) continue;
            var tag = o["tag"] is JsonValue t && t.TryGetValue<string>(out var ts) ? ts : "";
            var sig = o["sig"] is JsonValue g && g.TryGetValue<string>(out var gs) ? gs : "";
            var at = o["at"] is JsonValue a && a.TryGetValue<long>(out var al) ? al : 0;
            var snooze = o["snooze"] is JsonValue z && z.TryGetValue<bool>(out var zb) && zb;
            if (tag.Length > 0 && sig.Length > 0 && at > 0) items.Add(new ScheduledToast(tag, sig, at, snooze));
        }
    }

    /// <summary>All entries.</summary>
    public IReadOnlyList<ScheduledToast> Items => items;

    /// <summary>Adds an entry.</summary>
    public void Add(ScheduledToast toast) => items.Add(toast);

    /// <summary>Splits the log into toasts whose time has passed (delivered) and those still waiting (to cancel).</summary>
    public (IReadOnlyList<ScheduledToast> Delivered, IReadOnlyList<ScheduledToast> Pending) Resolve(DateTimeOffset now)
    {
        var ms = now.ToUnixTimeMilliseconds();
        return (items.Where(i => i.AtMs <= ms).ToList(), items.Where(i => i.AtMs > ms).ToList());
    }

    /// <summary>The stored form.</summary>
    public JsonArray ToJson()
    {
        var array = new JsonArray();
        foreach (var i in items)
        {
            var o = new JsonObject { ["tag"] = i.Tag, ["sig"] = i.Signature, ["at"] = i.AtMs };
            if (i.IsSnooze) o["snooze"] = true;
            array.Add(o);
        }
        return array;
    }
}
