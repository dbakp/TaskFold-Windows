using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The review for goals edited on two devices (the Mac's <c>ProductivityGoalEdit</c> summary and keep-known-fields rules, and the
/// guards in <c>ProductivityGoalsEditor</c>). This is the only sync review the Mac still shows: ordinary conflicting edits merge
/// automatically (<see cref="SyncAutoMerge"/>), but goals being edited in an open editor are never replaced under the person's
/// hands. When the stored goals no longer match what the editor opened with, the editor offers "Review latest goals":
/// <list type="bullet">
/// <item><b>Keep my goals</b> saves the draft over the latest synced goals, keeping fields this version does not know.</item>
/// <item><b>Use latest in editor</b> reloads the editor from the latest synced goals and drops the draft.</item>
/// </list>
/// </summary>
public static class GoalsReview
{
    public const string ChangedWhileEditing = "Goals changed while you were editing. Your draft is kept; review the latest goals before saving.";
    public const string ChangedAgain = "Goals changed again. Open a fresh review.";
    public const string FixDraft = "Fix the draft before saving.";
    public const string GoalsOff = "Goals are off. A time zone is saved when you configure them.";
    public const string NeedsNewerVersion = "Goals need a newer Taskfold version. The saved choice is preserved.";

    static readonly string[] Days = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

    /// <summary>Whether the stored goals still match what the editor opened with (a missing document equals a missing one).</summary>
    public static bool Matches(JsonNode? expected, JsonNode? current) => JsonNode.DeepEquals(expected, current);

    /// <summary>Whether the stored goals moved on since the editor opened, so a review is on offer.</summary>
    public static bool ChangedSince(JsonNode? baseline, JsonNode? current) => !Matches(baseline, current);

    /// <summary>
    /// The plain summary of a stored goals document for the review: five lines, or a sentence when goals are off or too new.
    /// </summary>
    public static string Summary(JsonNode? document)
    {
        if (document is null) return GoalsOff;
        MomentumGoals goals;
        try { goals = new MomentumGoals(document); }
        catch (MomentumFailureException) { return NeedsNewerVersion; }
        var days = string.Join(", ", goals.ActiveWeekdays.OrderBy(d => d).Select(d => Days[d - 1]));
        return "Daily: " + (goals.DailyTarget == 0 ? "Off" : goals.DailyTarget.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + "\nWeekly: " + (goals.WeeklyTarget == 0 ? "Off" : goals.WeeklyTarget.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + "\nActive days: " + (days.Length == 0 ? "None" : days)
            + "\nWeek starts: " + Days[goals.FirstWeekday - 1]
            + "\nTime zone: " + goals.TimeZone;
    }

    /// <summary>Whether a document can be read by this version (goals off counts: it is a valid choice).</summary>
    public static bool IsReadable(JsonNode? document)
    {
        if (document is null) return true;
        try { _ = new MomentumGoals(document); return true; }
        catch (MomentumFailureException) { return false; }
    }

    /// <summary>
    /// The draft laid over the latest synced goals: this device's choices for every field it edits (targets, active days, week start, time
    /// zone, vacation) on top of the latest document, so fields only a newer version writes survive. When either side is goals-off the
    /// draft is used as is. Throws <see cref="MomentumFailureException"/> when either document cannot be read.
    /// </summary>
    public static JsonNode? KeepingKnownFields(JsonNode? desired, JsonNode? latest)
    {
        _ = new MomentumGoals(desired); _ = new MomentumGoals(latest);
        if (desired is not JsonObject mine || latest is not JsonObject theirs) return desired?.DeepClone();
        var result = (JsonObject)theirs.DeepClone();
        foreach (var key in new[] { "version", "daily_target", "weekly_target", "active_weekdays", "week_start", "time_zone" }.Concat(MomentumGoals.VacationFields))
        {
            if (mine.TryGetPropertyValue(key, out var value)) result[key] = value?.DeepClone(); else result.Remove(key);
        }
        return new MomentumGoals(result).Document();
    }
}
