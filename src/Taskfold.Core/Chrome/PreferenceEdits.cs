using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Rows for the preferences the Mac syncs: working hours (<c>view_preferences</c> id <c>planner</c>), date words (id <c>dates</c>)
/// and the profile (<c>profiles</c>, including <c>preferences.onboarding</c>). The caller saves them through the write path.
/// </summary>
public static class PreferenceEdits
{
    /// <summary>Row id of the planner preferences.</summary>
    public const string PlannerRecord = "planner";

    /// <summary>The row holding working hours after the change, or null when the stored hours are unsupported.</summary>
    public static JsonObject? WorkingHoursRow(JsonObject? existing, string account, WorkingHours hours)
    {
        var current = existing?["working_hours"];
        if (!WorkingHours.Editable(current)) return null;
        JsonObject document;
        try { document = hours.Replacing(current); } catch (PlannerFailure) { return null; }
        var row = existing?.Clone() ?? new JsonObject { ["id"] = PlannerRecord, ["user_id"] = account };
        row["working_hours"] = document;
        return row;
    }

    /// <summary>The working hours stored in the row; the default when none are stored, null when unsupported.</summary>
    public static WorkingHours? ReadWorkingHours(JsonObject? row)
    {
        var document = row?["working_hours"];
        if (document is null) return new WorkingHours();
        try { return WorkingHours.FromDocument(document); } catch (PlannerFailure) { return null; }
    }

    /// <summary>The row holding date words after changing <paramref name="field"/> (<c>next_week</c> or <c>weekend</c>) to a weekday (1 = Sunday), or null when invalid or unsupported.</summary>
    public static JsonObject? DateWordsRow(JsonObject? existing, string account, string field, int weekday)
    {
        var document = DatePhrasePreferences.Changing(existing?["date_preferences"], field, weekday);
        if (document is null) return null;
        var row = existing?.Clone() ?? new JsonObject { ["id"] = DatePhrasePreferences.RecordId, ["user_id"] = account };
        row["date_preferences"] = document;
        return row;
    }

    /// <summary>The date words in a row (defaults when none), or null when unsupported.</summary>
    public static DatePhrasePreferences? ReadDateWords(JsonObject? row)
    {
        try { return DatePhrasePreferences.FromDocument(row?["date_preferences"]); } catch (FormatException) { return null; }
    }

    /// <summary>The day a date word ("this weekend", "next week") means from <paramref name="today"/>, by the stored date-words row (defaults when none); null when the row is unsupported.</summary>
    public static DateOnly? DateWordDay(JsonObject? row, string phrase, DateOnly today) => ReadDateWords(row)?.Resolve(phrase, today);

    /// <summary>The profile row with a display name and/or avatar changed (a missing row is created with the account id).</summary>
    public static JsonObject ProfileRow(JsonObject? existing, string account, string? displayName = null, string? avatarUrl = null, bool clearAvatar = false)
    {
        var row = existing?.Clone() ?? new JsonObject { ["id"] = account, ["user_id"] = account };
        if (displayName is not null) row["display_name"] = displayName.Trim();
        if (avatarUrl is not null) row["avatar_url"] = avatarUrl;
        if (clearAvatar) row["avatar_url"] = null;
        row["updated_at"] = Wire.Instant(DateTimeOffset.UtcNow);
        return row;
    }

    /// <summary>The profile row with the onboarding flag written into <c>preferences</c> (other keys kept).</summary>
    public static JsonObject ProfileWithFlag(JsonObject? existing, string account, Onboarding.Flag flag)
    {
        var row = existing?.Clone() ?? new JsonObject { ["id"] = account, ["user_id"] = account };
        row["preferences"] = Onboarding.Writing(flag, row["preferences"]);
        return row;
    }

    /// <summary>Weekday name for 1 = Sunday ... 7 = Saturday.</summary>
    public static string WeekdayName(int weekday) => weekday is >= 1 and <= 7 ? System.Globalization.CultureInfo.InvariantCulture.DateTimeFormat.DayNames[weekday - 1] : "";
}
