using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Whether an alert on a holiday is skipped or moved to the next available day.</summary>
public enum ReminderHolidayMode { Skip, NextDay }

/// <summary>Where a country holiday calendar came from (provider "nager-v4", a country and an optional subdivision).</summary>
public sealed class CountryHolidayOrigin : IEquatable<CountryHolidayOrigin>
{
    /// <summary>Two-letter upper-case country code.</summary>
    public string Country { get; }
    /// <summary>Optional subdivision such as <c>US-CA</c>.</summary>
    public string? Subdivision { get; }
    CountryHolidayOrigin(string country, string? subdivision) { Country = country; Subdivision = subdivision; }

    /// <summary>True for <c>AA</c>.</summary>
    public static bool ValidCountry(string code) => Regex.IsMatch(code, "^[A-Z]{2}$", RegexOptions.CultureInvariant);
    /// <summary>True for <c>AA-X</c>..<c>AA-XXX</c> beginning with the country.</summary>
    public static bool ValidSubdivision(string code, string country)
        => code.StartsWith(country + "-", StringComparison.Ordinal) && Regex.IsMatch(code, "^[A-Z]{2}-[A-Z0-9]{1,3}$", RegexOptions.CultureInvariant);

    /// <summary>Reads an origin object; null when malformed.</summary>
    public static CountryHolidayOrigin? FromRaw(JsonObject raw)
    {
        if (raw.Str("provider") != "nager-v4" || raw.Str("country") is not { } country || !ValidCountry(country)) return null;
        var sub = raw.Str("subdivision");
        if (raw.ContainsKey("subdivision") && sub is null) return null;
        if (sub is not null && !ValidSubdivision(sub, country)) return null;
        return new CountryHolidayOrigin(country, sub);
    }

    /// <summary>The object stored in the row.</summary>
    public JsonObject Raw
    {
        get
        {
            var o = new JsonObject { ["provider"] = "nager-v4", ["country"] = Country };
            if (Subdivision is not null) o["subdivision"] = Subdivision;
            return o;
        }
    }

    /// <inheritdoc />
    public bool Equals(CountryHolidayOrigin? other) => other is not null && Country == other.Country && Subdivision == other.Subdivision;
    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as CountryHolidayOrigin);
    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Country, Subdivision);
}

/// <summary>
/// A reviewed, finite civil-date snapshot (no event notes, URLs or attendees). A country calendar also carries the
/// later years it loaded on its own (<c>later_years</c>), so a reminder keeps skipping holidays into the next year.
/// </summary>
public sealed class ReminderHolidayPolicy
{
    static readonly Regex Hex64 = new("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);
    /// <summary>Key of the later-years extension.</summary>
    public const string LaterYearsKey = "later_years";

    /// <summary>One more year of the same calendar: its public-holiday dates and the digest of the response they came from.</summary>
    public sealed class Year : IEquatable<Year>
    {
        /// <summary>The year.</summary>
        public int Value { get; }
        /// <summary>Ascending unique <c>yyyy-MM-dd</c> dates inside <see cref="Value"/>.</summary>
        public IReadOnlyList<string> Dates { get; }
        /// <summary>64 lowercase hex characters.</summary>
        public string Digest { get; }
        Year(int year, List<string> dates, string digest) { Value = year; Dates = dates; Digest = digest; }

        /// <summary>Validates and builds a year; null when out of bounds.</summary>
        public static Year? Create(int year, IEnumerable<string> dates, string digest)
        {
            var list = dates.ToList();
            if (year is < 1 or > 9999 || list.Count > 366 || !list.SequenceEqual(list.Distinct().OrderBy(d => d, StringComparer.Ordinal))) return null;
            if (!list.All(d => ReminderCivilDay.Parse(d)?.Year == year) || !Hex64.IsMatch(digest)) return null;
            return new Year(year, list, digest);
        }

        /// <summary>Reads a year object; null when malformed.</summary>
        public static Year? FromRaw(JsonObject raw)
        {
            if (Recurrence.Number(raw["year"], 1, 9999) is not { } year || raw.Str("digest") is not { } digest || raw["dates"] is not JsonArray values) return null;
            var dates = new List<string>();
            foreach (var v in values) { if (v is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String) dates.Add(jv.GetValue<string>()); else return null; }
            return Create(year, dates, digest);
        }

        /// <summary>The object stored in <c>later_years</c>.</summary>
        public JsonObject Raw => new() { ["year"] = Row.Num(Value), ["dates"] = Rec.ArrayOf(Dates), ["digest"] = Digest };
        /// <inheritdoc />
        public bool Equals(Year? other) => other is not null && Value == other.Value && Digest == other.Digest && Dates.SequenceEqual(other.Dates);
        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as Year);
        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Value, Digest);
    }

    /// <summary>First covered year.</summary>
    public int FirstYear { get; }
    /// <summary>Dates of the first year.</summary>
    public IReadOnlyList<string> Dates { get; }
    /// <summary>Source description (file name or provider).</summary>
    public string Source { get; }
    /// <summary>Human region/scope text.</summary>
    public string Region { get; }
    /// <summary>Digest of the reviewed data.</summary>
    public string Digest { get; }
    /// <summary>Skip or move.</summary>
    public ReminderHolidayMode Mode { get; }
    /// <summary>Whether weekends are treated as holidays.</summary>
    public bool AvoidWeekends { get; }
    /// <summary>Country origin, or null for a reviewed file.</summary>
    public CountryHolidayOrigin? Origin { get; }
    /// <summary>Loaded years after <see cref="FirstYear"/>, ascending.</summary>
    public IReadOnlyList<Year> LaterYears { get; }

    ReminderHolidayPolicy(int year, List<string> dates, string source, string region, string digest, ReminderHolidayMode mode, bool weekends, CountryHolidayOrigin? origin, List<Year> later)
    { FirstYear = year; Dates = dates; Source = source; Region = region; Digest = digest; Mode = mode; AvoidWeekends = weekends; Origin = origin; LaterYears = later; }

    /// <summary>The first day covered.</summary>
    public ReminderCivilDay FirstDay => ReminderCivilDay.Make(FirstYear, 1, 1)!.Value;
    /// <summary>The last day covered.</summary>
    public ReminderCivilDay LastDay => ReminderCivilDay.Make(CoveredYears.Last(), 12, 31)!.Value;
    /// <summary>Every year whose holiday dates this policy holds.</summary>
    public List<int> CoveredYears => [FirstYear, .. LaterYears.Select(y => y.Value)];
    /// <summary>Every holiday date held.</summary>
    public List<string> AllDates => [.. Dates, .. LaterYears.SelectMany(y => y.Dates)];
    /// <summary>All years as <see cref="Year"/> values (first year first).</summary>
    public List<Year> AllYears => [.. (Year.Create(FirstYear, Dates, Digest) is { } first ? new[] { first } : []), .. LaterYears];
    /// <summary>The country name without the "· Nationwide" suffix.</summary>
    public string PlaceName => Region.Split(" · ")[0];

    static bool Blank(string s) => s.Trim().Length == 0;
    static int Length(string s) => new StringInfo(s).LengthInTextElements;

    /// <summary>Reads a <c>holiday_policy</c> object; null when malformed.</summary>
    public static ReminderHolidayPolicy? FromRaw(JsonObject raw)
    {
        if (!Row.Eq(raw["version"], Row.Num(1)) || Recurrence.Number(raw["year"], 1, 9999) is not { } year) return null;
        ReminderHolidayMode mode;
        switch (raw.Str("mode")) { case "skip": mode = ReminderHolidayMode.Skip; break; case "next-day": mode = ReminderHolidayMode.NextDay; break; default: return null; }
        if (raw["avoid_weekends"] is not JsonValue wv || wv.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) return null;
        var weekends = Row.FlagOf(wv);
        if (raw.Str("source") is not { } source || Blank(source) || Length(source) > 160) return null;
        if (raw.Str("region") is not { } region || Blank(region) || Length(region) > 160) return null;
        if (raw.Str("digest") is not { } digest || !Hex64.IsMatch(digest)) return null;
        if (raw["dates"] is not JsonArray values || values.Count > 366) return null;
        CountryHolidayOrigin? origin = null;
        if (raw.ContainsKey("origin"))
        {
            origin = CountryHolidayOrigin.FromRaw(raw["origin"] as JsonObject ?? new JsonObject());
            if (origin is null) return null;
        }
        var dates = new List<string>();
        foreach (var v in values)
        {
            if (v is not JsonValue jv || jv.GetValueKind() != System.Text.Json.JsonValueKind.String) return null;
            var key = jv.GetValue<string>();
            if (ReminderCivilDay.Parse(key) is not { } day || day.Year != year) return null;
            dates.Add(key);
        }
        if (!dates.SequenceEqual(dates.Distinct().OrderBy(d => d, StringComparer.Ordinal))) return null;
        var later = new List<Year>();
        if (raw[LaterYearsKey] is JsonArray entries && entries.Count <= 4)
        {
            foreach (var entry in entries)
            {
                if (Year.FromRaw(entry as JsonObject ?? new JsonObject()) is not { } value || value.Value <= (later.Count > 0 ? later[^1].Value : year)) { later = []; break; }
                later.Add(value);
            }
        }
        return new ReminderHolidayPolicy(year, dates, source, region, digest, mode, weekends, origin, later);
    }

    /// <summary>The same calendar and choices covering exactly <paramref name="years"/> (ascending, unique); the first becomes the year.</summary>
    public ReminderHolidayPolicy? Covering(IReadOnlyList<Year> years)
    {
        if (years.Count == 0 || years.Count > 5) return null;
        for (var i = 0; i + 1 < years.Count; i++) if (years[i].Value >= years[i + 1].Value) return null;
        var value = Raw;
        value["year"] = Row.Num(years[0].Value); value["dates"] = Rec.ArrayOf(years[0].Dates); value["digest"] = years[0].Digest;
        if (years.Count > 1) { var a = new JsonArray(); foreach (var y in years.Skip(1)) a.Add(y.Raw); value[LaterYearsKey] = a; } else value.Remove(LaterYearsKey);
        return FromRaw(value);
    }

    /// <summary>The object stored in the row.</summary>
    public JsonObject Raw
    {
        get
        {
            var value = new JsonObject
            {
                ["version"] = Row.Num(1), ["year"] = Row.Num(FirstYear), ["dates"] = Rec.ArrayOf(Dates), ["source"] = Source, ["region"] = Region,
                ["digest"] = Digest, ["mode"] = Mode == ReminderHolidayMode.Skip ? "skip" : "next-day", ["avoid_weekends"] = AvoidWeekends,
            };
            if (Origin is not null) value["origin"] = Origin.Raw;
            if (LaterYears.Count > 0) { var a = new JsonArray(); foreach (var y in LaterYears) a.Add(y.Raw); value[LaterYearsKey] = a; }
            return value;
        }
    }

    /// <summary>A policy without later years keeps its established signature fields.</summary>
    public List<string> SemanticFields
        => [FirstYear.ToString(CultureInfo.InvariantCulture), Mode == ReminderHolidayMode.Skip ? "skip" : "next-day", AvoidWeekends ? "1" : "0",
            .. Dates, .. LaterYears.SelectMany(y => new[] { "+" + y.Value.ToString(CultureInfo.InvariantCulture) }.Concat(y.Dates))];
}

/// <summary>A calendar reminder (version 5) that skips or moves alerts around reviewed holiday dates.</summary>
public sealed class ReminderHolidaySchedule
{
    /// <summary>The underlying calendar schedule.</summary>
    public ReminderCalendarSchedule Base { get; }
    /// <summary>The holiday policy.</summary>
    public ReminderHolidayPolicy Policy { get; }
    ReminderHolidaySchedule(ReminderCalendarSchedule b, ReminderHolidayPolicy p) { Base = b; Policy = p; }

    /// <summary>Reads the schedule fields and <c>holiday_policy</c> of a row; null when either is malformed.</summary>
    public static ReminderHolidaySchedule? FromRaw(JsonObject raw)
    {
        if (ReminderCalendarSchedule.FromRaw(raw) is not { } b || ReminderHolidayPolicy.FromRaw(raw["holiday_policy"] as JsonObject ?? new JsonObject()) is not { } p) return null;
        return new ReminderHolidaySchedule(b, p);
    }

    static DateTimeOffset UnixClamped(long seconds) => ReminderClock.FromUnix(Math.Clamp(seconds, ReminderClock.MinUnixSeconds, ReminderClock.MaxUnixSeconds))!.Value;

    /// <summary>
    /// A reviewed file covers only its years: alerts stop after them until new dates are reviewed. A country calendar loads later
    /// years on its own, so its alerts never wait for that. Limits consume original slots; moves retain the clock, never the task's plan.
    /// </summary>
    public List<DateTimeOffset> Dates(DateTimeOffset now, int limit = 60)
    {
        if (limit <= 0) return [];
        var zone = Base.Zone;
        var bounded = Policy.Origin is null;
        var first = Policy.FirstDay;
        var last = Policy.LastDay;
        var todayOpt = ReminderCivilDay.Current(now, zone);
        if (bounded && todayOpt is { } t0 && t0 > last) return [];
        var blocked = new HashSet<string>(Policy.AllDates);
        bool Excluded(ReminderCivilDay d) => blocked.Contains(d.Key) || (Policy.AvoidWeekends && (d.Weekday == 0 || d.Weekday == 6));
        var reviewStart = bounded ? (todayOpt is { } td && td > first ? td : first) : (todayOpt ?? first);
        var back = 0;
        if (Policy.Mode == ReminderHolidayMode.NextDay)
        {
            while ((bounded ? reviewStart > first : back < 366) && reviewStart.Adding(-1) is { } previous && (Excluded(previous) || Base.InstantOn(previous) is null))
            { reviewStart = previous; back++; }
        }
        DateTimeOffset floor;
        if (Policy.Mode == ReminderHolidayMode.Skip)
        {
            if (bounded) { var f = UnixClamped((long)first.Serial * 86400 - 36 * 3600); floor = now > f ? now : f; } else floor = now;
        }
        else floor = UnixClamped((long)reviewStart.Serial * 86400 - 36 * 3600);
        var cursor = floor;
        var result = new HashSet<long>();
        var examined = 0;
        List<DateTimeOffset>? initial = ReminderCivilDay.Current(floor, zone) is null ? [Base.First] : null;
        var cap = Math.Min(60, limit);
        ReminderCivilDay? end = ReminderCivilDay.Parse(Base.Rule.StrOr("endDate"));
        List<DateTimeOffset> Sorted() => result.OrderBy(x => x).Take(cap).Select(x => new DateTimeOffset(x, TimeSpan.Zero)).ToList();
        while (examined < 370)
        {
            var nominal = initial ?? Base.Dates(cursor, 60);
            var wasInitial = initial is not null;
            initial = null;
            if (nominal.Count == 0) break;
            var ended = false;
            foreach (var instant in nominal)
            {
                examined++; cursor = instant;
                if (ReminderCivilDay.Current(instant, zone) is not { } day) continue;
                if (bounded && day > last) { ended = true; break; }
                if (bounded && !(day >= first)) continue;
                if (Excluded(day))
                {
                    if (Policy.Mode == ReminderHolidayMode.Skip) continue;
                    var steps = 0;
                    while ((Excluded(day) || Base.InstantOn(day) is null) && (bounded ? day < last : steps < 366) && day.Adding(1) is { } next) { day = next; steps++; }
                    if (Excluded(day)) continue;
                }
                if (end is { } e && day > e) continue;
                if (Base.InstantOn(day) is not { } moved || !(moved > now)) continue;
                result.Add(moved.UtcTicks);
                if (result.Count >= cap) return Sorted();
            }
            if (ended || (!wasInitial && nominal.Count < 60)) break;
        }
        return Sorted();
    }

    /// <summary>True when the instant is exactly one of this schedule's occurrences.</summary>
    public bool Contains(DateTimeOffset date)
        => Dates(date.AddTicks(-TimeSpan.TicksPerMillisecond), 1).FirstOrDefault() is var first && first != default && first.UtcTicks == date.UtcTicks;

    /// <summary>Canonical identity fields.</summary>
    public List<string> SemanticFields => [.. Base.SemanticFields, "reviewed-holidays", .. Policy.SemanticFields];
}

/// <summary>State of a reminder's holiday dates, for the editor footer.</summary>
public sealed record HolidayCoverageState(HolidayCoverageKind Kind, IReadOnlyList<int> Missing, int Through);

/// <summary>Kinds of <see cref="HolidayCoverageState"/>.</summary>
public enum HolidayCoverageKind { Complete, Loading, Reviewed }

/// <summary>Pure rules for keeping a country holiday policy covering the years its reminder reaches (the network fetch is not ported).</summary>
public static class HolidayYearCoverage
{
    /// <summary>The years the reminder needs dates for: from its next occurrence through the next 12 months (at most three years).</summary>
    public static List<int> Needed(ReminderHolidaySchedule schedule, DateTimeOffset now)
    {
        var zone = schedule.Base.Zone;
        var nominal = schedule.Base.Dates(now, 60);
        if (ReminderCivilDay.Current(now, zone) is not { } today || nominal.Count == 0) return [];
        if (ReminderCivilDay.Current(nominal[0], zone) is not { } next || ReminderCivilDay.Current(nominal[^1], zone) is not { } final || today.Adding(365) is not { } horizon) return [];
        var through = horizon >= next ? horizon : next;
        if (nominal.Count < 60 && final.Adding(schedule.Policy.Mode == ReminderHolidayMode.NextDay ? 31 : 0) is { } end) through = through <= end ? through : end;
        if (next.Year > through.Year) return [];
        var lastYear = Math.Min(through.Year, next.Year + 2);
        return Enumerable.Range(next.Year, lastYear - next.Year + 1).ToList();
    }

    /// <summary>Needed years a country policy does not hold yet (a reviewed file has none).</summary>
    public static List<int> Missing(ReminderHolidaySchedule schedule, DateTimeOffset now)
    {
        if (schedule.Policy.Origin is null) return [];
        var covered = schedule.Policy.CoveredYears.ToHashSet();
        return Needed(schedule, now).Where(y => !covered.Contains(y)).ToList();
    }

    /// <summary>How the reminder's holiday dates stand at a moment.</summary>
    public static HolidayCoverageState State(ReminderHolidaySchedule schedule, DateTimeOffset now)
    {
        if (schedule.Policy.Origin is null)
        {
            var ended = ReminderCivilDay.Current(now, schedule.Base.Zone) is { } today && today > schedule.Policy.LastDay;
            var reaches = Needed(schedule, now).Any(y => y > schedule.Policy.LastDay.Year);
            return ended || reaches ? new(HolidayCoverageKind.Reviewed, [], schedule.Policy.LastDay.Year) : new(HolidayCoverageKind.Complete, [], 0);
        }
        var gaps = Missing(schedule, now);
        return gaps.Count == 0 ? new(HolidayCoverageKind.Complete, [], 0) : new(HolidayCoverageKind.Loading, gaps, 0);
    }

    /// <summary>The editor's quiet footer sentence.</summary>
    public static string Footer(ReminderHolidayPolicy policy, ReminderCalendarSchedule? schedule, DateTimeOffset now)
    {
        var days = policy.Origin is null ? "dates from " + policy.Source : "public holidays in " + policy.PlaceName;
        var skipped = policy.Mode == ReminderHolidayMode.NextDay ? "Alerts on " + days + " move to the next day." : char.ToUpperInvariant(days[0]) + days[1..] + " are skipped.";
        if (schedule is null) return skipped;
        var fields = schedule.Raw;
        fields["holiday_policy"] = policy.Raw;
        if (ReminderHolidaySchedule.FromRaw(fields) is not { } holiday) return skipped;
        var state = State(holiday, now);
        switch (state.Kind)
        {
            case HolidayCoverageKind.Complete: return skipped;
            case HolidayCoverageKind.Loading:
            {
                var current = ReminderCivilDay.Current(now, schedule.Zone)?.Year ?? 0;
                var missing = state.Missing;
                var which = missing.Count == 1 && missing[0] == current + 1 ? "Next year’s holidays"
                    : missing.Count == 1 && missing[0] == current ? "This year’s holidays"
                    : "Holidays for " + string.Join(" and ", missing);
                return skipped + " " + which + " will load when you’re online.";
            }
            default: return skipped + " Alerts stop after " + state.Through + " until new dates are reviewed.";
        }
    }

    /// <summary>Adds <paramref name="fetched"/> years, then drops years before <paramref name="currentYear"/> once a year from then on is held. Null when nothing would change.</summary>
    public static ReminderHolidayPolicy? Updated(ReminderHolidayPolicy policy, IEnumerable<ReminderHolidayPolicy.Year> fetched, int currentYear)
    {
        var years = new Dictionary<int, ReminderHolidayPolicy.Year>();
        foreach (var value in policy.AllYears.Concat(fetched)) if (!years.ContainsKey(value.Value)) years[value.Value] = value;
        var kept = years.Values.OrderBy(y => y.Value).ToList();
        if (kept.Any(y => y.Value >= currentYear)) kept.RemoveAll(y => y.Value < currentYear);
        kept = kept.Take(5).ToList();
        if (kept.SequenceEqual(policy.AllYears)) return null;
        return policy.Covering(kept);
    }

    /// <summary>Whether a pass over this task could change it: a country policy is missing a needed year or holds a past one.</summary>
    public static bool NeedsRefresh(JsonObject task, DateTimeOffset now)
        => ReminderSpec.Rows(task).Any(row =>
        {
            if (ReminderSpec.FromRow(row) is not { LocallyEditable: true } spec || spec.HolidaySchedule is not { } schedule || schedule.Policy.Origin is null) return false;
            var current = ReminderCivilDay.Current(now, schedule.Base.Zone)?.Year ?? schedule.Policy.FirstYear;
            return Missing(schedule, now).Count > 0 || Updated(schedule.Policy, [], current) is not null;
        });
}
