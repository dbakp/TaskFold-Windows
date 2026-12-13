using System.Globalization;
using System.Text;

namespace Taskfold.Core;

/// <summary>A reminder-time-zone choice that cannot be honoured (Swift <c>AppFailure</c> raised by the zone helpers).</summary>
public sealed class ReminderZoneException(string message) : Exception(message);

/// <summary>Calendar reminders keep a chosen civil day and clock, rather than the device's zone.</summary>
public static class ReminderTimeZones
{
    static string[]? known;

    // IANA names, like the Mac and iOS store: a Windows id ("Romance Standard Time") would not resolve there and the reminder would never fire.
    static string[] Known => known ??= TimeZoneInfo.GetSystemTimeZones().Select(z => IanaId(z)).Where(id => id.Contains('/') || id is "UTC" or "GMT" || id.StartsWith("Etc/", StringComparison.Ordinal)).Append("UTC").Where(id => Civil.Zone(id) is not null).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// The IANA name of a zone: its own id where the system already uses IANA names, otherwise the Windows id converted (for the
    /// zone's <paramref name="region"/>, a two-letter country code, first, so a Copenhagen PC gets Europe/Copenhagen and not Europe/Paris).
    /// The id itself when no conversion is known.
    /// </summary>
    public static string IanaId(TimeZoneInfo zone, string? region = null)
    {
        if (zone.HasIanaId) return zone.Id;
        region ??= RegionCode();
        if (region.Length == 2 && TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, region, out var local) && !string.IsNullOrEmpty(local)) return local;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) && !string.IsNullOrEmpty(iana) ? iana : zone.Id;
    }

    static string RegionCode()
    {
        try { return System.Globalization.RegionInfo.CurrentRegion.TwoLetterISORegionName; } catch (ArgumentException) { return ""; }
    }

    /// <summary>True for a supported zone id: at most 100 UTF-8 bytes, no fixed-offset "GMT+"/"GMT-" spelling, and a real zone.</summary>
    public static bool Valid(string identifier)
        => Encoding.UTF8.GetByteCount(identifier) <= 100 && !identifier.StartsWith("GMT+", StringComparison.Ordinal)
           && !identifier.StartsWith("GMT-", StringComparison.Ordinal) && Civil.Zone(identifier) is not null;

    /// <summary>The id to store for a device zone: its own when supported, otherwise UTC.</summary>
    public static string SourceIdentifier(TimeZoneInfo deviceZone) => IanaId(deviceZone) is var id && Valid(id) ? id : Valid(deviceZone.Id) ? deviceZone.Id : "UTC";

    /// <summary>Searchable named zone choices, including the current selection when it is supported.</summary>
    public static List<string> Choices(string selection, string query = "")
    {
        var values = Known.Contains(selection, StringComparer.Ordinal) || !Valid(selection)
            ? Known.ToList()
            : Known.Append(selection).OrderBy(s => s, StringComparer.Ordinal).ToList();
        query = query.Trim(' ', '\t', '\n', '\r', '\v', '\f', '\u0085', ' ');
        if (query.Length == 0) return values;
        var needle = query.Replace('_', ' ');
        return values.Where(v => v.Replace('_', ' ').Contains(needle, StringComparison.CurrentCultureIgnoreCase)).ToList();
    }

    /// <summary>
    /// A date picker's instant represents a civil day. Preserve that day explicitly: move the day of <paramref name="date"/> in
    /// <paramref name="oldZone"/> to noon of the same civil day in <paramref name="newZone"/>. A skipped date throws instead of
    /// silently becoming tomorrow in the new zone.
    /// </summary>
    public static DateTimeOffset MovingCivilDay(DateTimeOffset date, string oldZone, string newZone)
    {
        if (!Valid(oldZone) || !Valid(newZone)) throw new ReminderZoneException("Choose a supported time zone and start date.");
        var source = Civil.Zone(oldZone)!;
        var target = Civil.Zone(newZone)!;
        var parts = ReminderCivilDay.Current(date, source);
        if (parts is not { } day) throw new ReminderZoneException("Choose a supported start date before changing the time zone.");
        // Resolve noon on the same civil day in the new zone; a day the zone skips entirely has no such instant.
        if (ReminderCalendarSchedule.WallInstant(day, 12, 0, target) is not { } moved || ReminderCivilDay.Current(moved, target) != day)
            throw new ReminderZoneException("That start date does not exist in the selected time zone. Choose another start date first.");
        return moved;
    }
}

/// <summary>Read-only comparison of actual upcoming instants; no schedule or setting is changed.</summary>
public static class ReminderClockPreview
{
    /// <summary>One previewed occurrence.</summary>
    public sealed record Row(DateTimeOffset Instant, string SourceText, string? DeviceText, int SourceOffset, int DeviceOffset);

    static string Format(DateTimeOffset instant, TimeZoneInfo zone, CultureInfo culture)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        try { return local.ToString("d", culture) + " " + local.ToString("t", culture); }
        catch (ArgumentException) { return local.ToString("g", CultureInfo.InvariantCulture); }
    }

    /// <summary>Up to five upcoming occurrences shown in the source zone and, when different, the device zone.</summary>
    public static List<Row> Rows(ReminderCalendarSchedule schedule, DateTimeOffset after, TimeZoneInfo displayZone, int limit = 5, CultureInfo? locale = null, IEnumerable<DateTimeOffset>? dates = null)
    {
        var n = Math.Min(5, Math.Max(0, limit));
        var picked = (dates ?? schedule.Dates(after, n)).Take(n).ToList();
        var culture = locale ?? CultureInfo.InvariantCulture;
        var source = schedule.Zone;
        return picked.Select(d => new Row(d, Format(d, source, culture),
            source.Id == displayZone.Id ? null : Format(d, displayZone, culture),
            ReminderClock.OffsetSeconds(source, d), ReminderClock.OffsetSeconds(displayZone, d))).ToList();
    }

    /// <summary>True when the source or device clock offset differs between consecutive rows (a DST change inside the preview).</summary>
    public static bool ClocksChange(IReadOnlyList<Row> rows)
    {
        for (var i = 0; i + 1 < rows.Count; i++)
            if (rows[i].SourceOffset != rows[i + 1].SourceOffset || rows[i].DeviceOffset != rows[i + 1].DeviceOffset) return true;
        return false;
    }
}

/// <summary>Per-account preference keys and the legacy device-wide switch migration (the store behind it is abstract).</summary>
public interface IReminderDefaults
{
    /// <summary>String value or null.</summary>
    string? GetString(string key);
    /// <summary>Bool value (false when unset).</summary>
    bool GetBool(string key);
    /// <summary>True when the key has any value.</summary>
    bool Has(string key);
    /// <summary>Stores a string.</summary>
    void Set(string key, string value);
    /// <summary>Stores a bool.</summary>
    void Set(string key, bool value);
}

/// <summary>The old device-wide switch migrates to the first active workspace only.</summary>
public static class ReminderPreferences
{
    /// <summary>Key of the Time Sensitive device choice.</summary>
    public static string TimeSensitiveKey(string account) => "taskfold.reminders.timeSensitive." + account.ToLowerInvariant();
    /// <summary>Whether Time Sensitive presentation is allowed on this device for the account (default off).</summary>
    public static bool TimeSensitiveEnabled(string account, IReminderDefaults defaults) => account.Length > 0 && defaults.GetBool(TimeSensitiveKey(account));
    /// <summary>Key of the per-account reminders switch.</summary>
    public static string Key(string account) => "taskfold.reminders.enabled." + account.ToLowerInvariant();

    /// <summary>Whether reminders are on for the account, migrating the legacy device-wide switch to its first owner.</summary>
    public static bool Enabled(string account, IReminderDefaults defaults, bool fixture = false)
    {
        if (account.Length == 0) return false;
        var ownerKey = "taskfold.reminders.legacyOwner" + (fixture ? ".fixture" : "");
        if (defaults.GetString(ownerKey) is null) defaults.Set(ownerKey, account.ToLowerInvariant());
        var key = Key(account);
        if (!defaults.Has(key)) defaults.Set(key, defaults.GetString(ownerKey) == account.ToLowerInvariant() && defaults.GetBool("remindersEnabled"));
        return defaults.GetBool(key);
    }
}
