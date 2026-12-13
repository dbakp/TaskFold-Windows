using System.Globalization;

namespace Taskfold.Core;

/// <summary>One way to write a clock time everywhere in the app: the person's regional short-time pattern (Windows settings), never a hard-coded one.</summary>
public static class TimeFormat
{
    /// <summary>A time of day in the culture's short time pattern ("9:30 AM", "09.30", "09:30"); the narrow no-break space some cultures use becomes a plain space.</summary>
    public static string Short(TimeOnly time, CultureInfo? culture = null)
        => Clean(time.ToString("t", culture ?? CultureInfo.CurrentCulture));

    public static string Short(DateTime time, CultureInfo? culture = null) => Short(TimeOnly.FromDateTime(time), culture);

    /// <summary>The clock in the zone it is shown in (the machine zone when none is given).</summary>
    public static string Short(DateTimeOffset instant, TimeZoneInfo? zone = null, CultureInfo? culture = null)
        => Short(TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone ?? TimeZoneInfo.Local).DateTime), culture);

    /// <summary>A stored "HH:mm" (or "HH:mm:ss") clock, or null when it is not a valid time.</summary>
    public static string? Short(string clock, CultureInfo? culture = null)
        => TimeOnly.TryParseExact(clock, ["HH:mm", "H:mm", "HH:mm:ss", "H:mm:ss", "HH:mm:ss.FFFFFFF"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? Short(t, culture) : null;

    static string Clean(string text) => text.Replace('\u202F', ' ').Replace('\u00A0', ' ');
}
