using System.Globalization;

namespace Taskfold.Core;

/// <summary>
/// Conversions between instants and Swift-style <c>timeIntervalSince1970</c> seconds, plus the small
/// helpers the reminder port needs (the Swift <c>Date</c> is a double of seconds; <see cref="DateTimeOffset"/> is ticks).
/// </summary>
public static class ReminderClock
{
    const long EpochTicks = 621355968000000000L;
    /// <summary>Unix seconds of 0001-01-01T00:00:00Z.</summary>
    public const long MinUnixSeconds = -62135596800L;
    /// <summary>Unix seconds of 9999-12-31T23:59:59Z.</summary>
    public const long MaxUnixSeconds = 253402300799L;

    /// <summary>Seconds since 1970-01-01T00:00:00Z as a double (Swift <c>timeIntervalSince1970</c>).</summary>
    public static double Seconds(DateTimeOffset t)
    {
        var ticks = t.UtcTicks - EpochTicks;
        var whole = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out var rem);
        return whole + rem / 1e7;
    }

    /// <summary>Instant for a seconds value, or null when it is not finite or outside years 1..9999.</summary>
    public static DateTimeOffset? FromSeconds(double seconds)
    {
        if (!double.IsFinite(seconds)) return null;
        var whole = Math.Floor(seconds);
        if (whole < MinUnixSeconds || whole > MaxUnixSeconds) return null;
        var ticks = EpochTicks + (long)whole * TimeSpan.TicksPerSecond + (long)Math.Round((seconds - whole) * 1e7);
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return null;
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    /// <summary>Instant for whole Unix seconds, or null outside years 1..9999.</summary>
    public static DateTimeOffset? FromUnix(long seconds)
        => seconds < MinUnixSeconds || seconds > MaxUnixSeconds ? null : DateTimeOffset.FromUnixTimeSeconds(seconds);

    /// <summary>Instant for whole Unix milliseconds, or null outside years 1..9999.</summary>
    public static DateTimeOffset? FromMilliseconds(long ms)
    {
        var ticks = EpochTicks + ms * TimeSpan.TicksPerMillisecond;
        return ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    /// <summary>Whole Unix seconds (floor) of an instant.</summary>
    public static long UnixSeconds(DateTimeOffset t) => (long)Math.Floor((t.UtcTicks - EpochTicks) / (double)TimeSpan.TicksPerSecond);

    /// <summary>Offset of a zone at an instant, in whole seconds (Swift <c>secondsFromGMT(for:)</c>).</summary>
    public static int OffsetSeconds(TimeZoneInfo zone, DateTimeOffset t) => (int)zone.GetUtcOffset(t).TotalSeconds;

    /// <summary>Swift <c>Int64((seconds * 1000).rounded())</c> of an instant.</summary>
    public static long Milliseconds(DateTimeOffset t) => (long)Math.Round(Seconds(t) * 1000, MidpointRounding.AwayFromZero);

    /// <summary>Swift's <c>String(Double)</c> for the values reminders print (shortest round-trip, always with a fraction).</summary>
    public static string SwiftDouble(double v)
    {
        if (double.IsNaN(v)) return "nan";
        if (double.IsInfinity(v)) return v > 0 ? "inf" : "-inf";
        if (v == 0) return double.IsNegative(v) ? "-0.0" : "0.0";
        var abs = Math.Abs(v);
        var r = v.ToString("R", CultureInfo.InvariantCulture);
        if (abs >= 1e16 || abs < 1e-4)
        {
            var digits = r.Contains('E') ? r : v.ToString("0.################E+0", CultureInfo.InvariantCulture);
            var m = digits.Split('E');
            var mant = m[0];
            var exp = int.Parse(m[1], CultureInfo.InvariantCulture);
            return mant + "e" + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture);
        }
        if (r.Contains('E')) r = ((decimal)v).ToString(CultureInfo.InvariantCulture);
        return r.Contains('.') ? r : r + ".0";
    }
}
