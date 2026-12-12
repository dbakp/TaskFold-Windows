using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Where the holiday dates of a review come from.</summary>
public enum HolidaySourceKind { Country, File }

/// <summary>
/// The state of the "Holiday dates" review (Mac: <c>HolidayCalendarReview</c>): what is chosen, what was loaded, and the policy that
/// would be applied. Nothing is applied until the dates are reviewed. Pure; the view fills in loaded calendars.
/// </summary>
public sealed class HolidayReviewDraft
{
    /// <summary>The policy the reminder has now, or null for a new one.</summary>
    public ReminderHolidayPolicy? Initial { get; }
    /// <summary>Country calendar or a calendar file.</summary>
    public HolidaySourceKind SourceKind { get; private set; }
    /// <summary>The year as typed.</summary>
    public string YearText { get; private set; }
    /// <summary>Two-letter country code, or empty.</summary>
    public string Country { get; private set; }
    /// <summary>Country name for the region text.</summary>
    public string CountryName { get; private set; }
    /// <summary>Region code (ISO 3166-2), or empty for nationwide only.</summary>
    public string Subdivision { get; private set; }
    /// <summary>Calendar name stored with the policy.</summary>
    public string Source { get; set; }
    /// <summary>Region or organisation stored with the policy.</summary>
    public string Region { get; set; }
    /// <summary>Skip the alert or move it.</summary>
    public ReminderHolidayMode Mode { get; set; }
    /// <summary>Also treat Saturday and Sunday as excluded.</summary>
    public bool AvoidWeekends { get; set; }
    /// <summary>Whether the person confirmed the coverage of the dates shown.</summary>
    public bool Reviewed { get; set; }
    /// <summary>True once the source, year or file differs from the saved policy, so its stored dates can no longer stand in.</summary>
    public bool SourceChanged { get; private set; }
    /// <summary>The loaded country calendar.</summary>
    public CountryHolidaySnapshot? CountryCalendar { get; private set; }
    /// <summary>The imported file.</summary>
    public HolidayCalendarFile? Imported { get; private set; }

    /// <summary>Starts a review of <paramref name="policy"/> (or a new one) for <paramref name="year"/> with the device's default country.</summary>
    public HolidayReviewDraft(ReminderHolidayPolicy? policy, int year, string defaultCountry = "", string defaultCountryName = "", ReminderHolidayMode defaultMode = ReminderHolidayMode.Skip, bool defaultWeekends = false)
    {
        Initial = policy;
        SourceKind = policy is null || policy.Origin is not null ? HolidaySourceKind.Country : HolidaySourceKind.File;
        Country = policy?.Origin?.Country ?? (policy is null ? defaultCountry : "");
        CountryName = policy is null ? defaultCountryName : policy.Origin is null ? "" : policy.PlaceName;
        Subdivision = policy?.Origin?.Subdivision ?? "";
        YearText = (policy?.FirstYear ?? year).ToString(CultureInfo.InvariantCulture);
        Source = policy?.Source ?? "";
        Region = policy?.Region ?? "";
        Mode = policy?.Mode ?? defaultMode;
        AvoidWeekends = policy?.AvoidWeekends ?? defaultWeekends;
    }

    /// <summary>The year when it is a number from 1 to 9999.</summary>
    public int? Year => YearText.Length <= 4 && int.TryParse(YearText, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y is >= 1 and <= 9999 ? y : null;

    /// <summary>The excluded dates shown for review, or null when there is nothing to review yet.</summary>
    public IReadOnlyList<HolidayDay>? Days
    {
        get
        {
            if (Year is not { } year) return null;
            if (SourceKind == HolidaySourceKind.Country && CountryCalendar is { } c && c.Year == year && c.Country == Country) return c.Days(Subdivision.Length == 0 ? null : Subdivision);
            if (SourceKind == HolidaySourceKind.File && Imported is { } f && f.Year == year) return f.Days;
            if (!SourceChanged && Initial is { } initial && initial.FirstYear == year) return initial.Dates.Select(d => new HolidayDay(d, [])).ToList();
            return null;
        }
    }

    /// <summary>The policy applying would store, or null while something is missing.</summary>
    public ReminderHolidayPolicy? Proposal
    {
        get
        {
            if (Year is not { } year || Days is not { } days) return null;
            var digest = (SourceKind == HolidaySourceKind.Country ? CountryCalendar?.Digest : Imported?.Digest) ?? (!SourceChanged ? Initial?.Digest : null);
            if (digest is null) return null;
            var raw = new JsonObject
            {
                ["version"] = Row.Num(1), ["year"] = Row.Num(year), ["dates"] = Rec.ArrayOf(days.Select(d => d.Date)), ["source"] = Source.Trim(), ["region"] = Region.Trim(),
                ["digest"] = digest, ["mode"] = HolidayDefaults.Key(Mode), ["avoid_weekends"] = AvoidWeekends,
            };
            if (SourceKind == HolidaySourceKind.Country)
            {
                var origin = new JsonObject { ["provider"] = "nager-v4", ["country"] = Country };
                if (Subdivision.Length > 0) origin["subdivision"] = Subdivision;
                raw["origin"] = origin;
            }
            return ReminderHolidayPolicy.FromRaw(raw);
        }
    }

    /// <summary>True when Apply is available: the dates were reviewed and a policy can be built.</summary>
    public bool CanApply => Reviewed && Proposal is not null;

    /// <summary>The region text of a country calendar ("Denmark · Nationwide" or "Denmark · DK-84").</summary>
    public string RegionText => CountryName + (Subdivision.Length == 0 ? " · Nationwide" : " · " + Subdivision);

    void Invalidate() { Reviewed = false; SourceChanged = true; }

    /// <summary>Switches between a country calendar and a file; whatever was loaded is dropped.</summary>
    public void ChooseSourceKind(HolidaySourceKind kind)
    {
        if (kind == SourceKind) return;
        SourceKind = kind; Invalidate(); CountryCalendar = null; Imported = null;
    }

    /// <summary>Changes the year as typed; loaded dates no longer apply.</summary>
    public void ChooseYear(string text)
    {
        if (text == YearText) return;
        YearText = text; ClearLoaded();
    }

    /// <summary>Chooses a country; its region choice is cleared and its dates must be loaded.</summary>
    public void ChooseCountry(string code, string name)
    {
        Country = code; CountryName = name; Subdivision = ""; Invalidate(); CountryCalendar = null;
    }

    /// <summary>Drops loaded dates because a load is about to start or has failed.</summary>
    public void ClearLoaded() { Invalidate(); CountryCalendar = null; Imported = null; }

    /// <summary>Chooses a region of the loaded country (empty: nationwide only).</summary>
    public void ChooseSubdivision(string code)
    {
        if (code == Subdivision) return;
        Subdivision = code; Reviewed = false;
        if (CountryCalendar is not null) { Source = CountryHolidayCalendar.SourceName; Region = RegionText; SourceChanged = true; }
    }

    /// <summary>A country calendar arrived for the current country and year.</summary>
    public void ApplyCountryCalendar(CountryHolidaySnapshot snapshot)
    {
        CountryCalendar = snapshot;
        if (Subdivision.Length > 0 && !snapshot.Subdivisions.Contains(Subdivision)) Subdivision = "";
        Source = CountryHolidayCalendar.SourceName; Region = RegionText;
        Reviewed = false; SourceChanged = true;
    }

    /// <summary>A file was reviewed; its name becomes the calendar name unless one was typed.</summary>
    public void ApplyFile(HolidayCalendarFile file, string previousSource)
    {
        Imported = file;
        if (Source == previousSource) Source = file.Name.Length > 160 ? file.Name[..160] : file.Name;
        SourceChanged = true; Reviewed = false;
    }
}
