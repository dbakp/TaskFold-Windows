using System.Globalization;

namespace Taskfold.Core;

/// <summary>
/// The optional weekly review reminder (Swift <c>WeeklyReviewReminder</c>). The Mac keeps three device-local preferences
/// (UserDefaults, not the account): <c>weeklyReviewReminder</c> (bool), <c>weeklyReviewReminderWeekday</c> (Gregorian, Sunday = 1,
/// default Friday = 6) and <c>weeklyReviewReminderMinutes</c> (minutes after midnight, default 16:00). Windows keeps the same
/// keys and meaning in its settings store, so the three values mean the same thing on both; they are not synced between devices
/// on either platform. The Mac registers one repeating local notification; Windows shows the toast when the time passes while the
/// app runs and hands the next occurrence to Windows when it quits (the same seam as task reminders).
/// </summary>
public static class WeeklyReviewReminder
{
    public const string EnabledKey = "weeklyReviewReminder";
    public const string WeekdayKey = "weeklyReviewReminderWeekday";
    public const string MinutesKey = "weeklyReviewReminderMinutes";
    public const string Title = "Weekly review";
    public const string Body = "A few quiet minutes to clear your Inbox and look at next week.";
    /// <summary>A missed occurrence is still shown if it was at most this long ago (the app was just opened); older ones are skipped.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromHours(6);

    /// <summary>Prefix of the ledger signature that records an occurrence as shown.</summary>
    public const string SignaturePrefix = "weekly-review:";
    public static string Signature(DateTimeOffset occurrence) => SignaturePrefix + occurrence.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>Weekday and minutes are valid (Mac: weekday 1...7, minutes 0..&lt;1440).</summary>
    public static bool Valid(int weekday, int minutes) => weekday is >= 1 and <= 7 && minutes is >= 0 and < 1440;

    /// <summary>The latest occurrence at or before <paramref name="now"/>, or null for invalid settings.</summary>
    public static DateTimeOffset? Previous(DateTimeOffset now, int weekday, int minutes, TimeZoneInfo zone)
    {
        if (!Valid(weekday, minutes)) return null;
        var today = Civil.Today(now, zone);
        for (var i = 0; i <= 7; i++)
        {
            if (Civil.AddDays(today, -i) is not { } day || Civil.Weekday(day) + 1 != weekday) continue;
            if (Civil.WallTime(day, minutes / 60, minutes % 60, zone) is { } t && t <= now) return t;
        }
        return null;
    }

    /// <summary>What to do right now: the occurrence to show (recent and not yet shown) and the next time to look.</summary>
    public sealed record Decision(DateTimeOffset? Fire, DateTimeOffset? NextAt);

    /// <summary>
    /// Decides from the settings. <paramref name="shown"/> says whether an occurrence's signature was already recorded.
    /// Nothing fires when the reminder is off or the settings are invalid.
    /// </summary>
    public static Decision Evaluate(bool enabled, int weekday, int minutes, DateTimeOffset now, TimeZoneInfo zone, Func<string, bool> shown)
    {
        if (!enabled || !Valid(weekday, minutes)) return new Decision(null, null);
        DateTimeOffset? fire = null;
        if (Previous(now, weekday, minutes, zone) is { } previous && now - previous <= Grace && !shown(Signature(previous))) fire = previous;
        return new Decision(fire, WeeklyReview.NextReminder(now, weekday, minutes, zone));
    }
}
