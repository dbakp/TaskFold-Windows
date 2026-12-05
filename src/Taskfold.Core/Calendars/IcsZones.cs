namespace Taskfold.Core;

/// <summary>
/// Turns an iCalendar <c>TZID</c> into a zone: IANA names ("Europe/Copenhagen"), Windows names ("Romance Standard Time"),
/// path-style names ("/mozilla.org/20050101_1/Europe/Paris") and the feed's own <c>VTIMEZONE</c>. A floating time (no TZID)
/// and an unknown name both read in <see cref="Floating"/>, the zone the app shows times in.
/// </summary>
public sealed class IcsZoneResolver
{
    readonly Dictionary<string, TimeZoneInfo> cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Zones the feed defined itself; consulted when the system does not know the name.</summary>
    public Dictionary<string, TimeZoneInfo> Custom { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The zone floating and unknown times read in.</summary>
    public TimeZoneInfo Floating { get; }

    /// <summary>Creates a resolver.</summary>
    public IcsZoneResolver(TimeZoneInfo floating) { Floating = floating; }

    /// <summary>The zone for a TZID (null or empty: floating).</summary>
    public TimeZoneInfo Resolve(string? tzid)
    {
        if (string.IsNullOrWhiteSpace(tzid)) return Floating;
        var key = tzid.Trim().Trim('"');
        if (cache.TryGetValue(key, out var hit)) return hit;
        var zone = Lookup(key) ?? Floating;
        cache[key] = zone;
        return zone;
    }

    TimeZoneInfo? Lookup(string id)
    {
        if (id.Equals("UTC", StringComparison.OrdinalIgnoreCase) || id.Equals("GMT", StringComparison.OrdinalIgnoreCase) || id.Equals("Z", StringComparison.OrdinalIgnoreCase)) return TimeZoneInfo.Utc;
        if (Find(id) is { } direct) return direct;
        // "/mozilla.org/20050101_1/Europe/Paris", "/softwarestudio.org/Tzfile/Europe/Paris": keep the last two (or three) segments.
        if (id.StartsWith('/'))
        {
            var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var take = Math.Min(3, parts.Length); take >= 1; take--)
                if (Find(string.Join('/', parts[^take..])) is { } trimmed) return trimmed;
        }
        if (Custom.TryGetValue(id, out var custom)) return custom;
        // "(UTC+01:00) Copenhagen" style display names are not ids; the feed's VTIMEZONE (above) or the floating zone covers them.
        return null;
    }

    static TimeZoneInfo? Find(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        if (WindowsToIana.TryGetValue(id, out var iana))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        try { if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var converted) && converted is not null) return TimeZoneInfo.FindSystemTimeZoneById(converted); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { }
        try { if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows) && windows is not null) return TimeZoneInfo.FindSystemTimeZoneById(windows); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { }
        return null;
    }

    /// <summary>
    /// The zones Outlook and Exchange write, by Windows name. Used when the runtime has no ICU to convert them itself.
    /// </summary>
    static readonly Dictionary<string, string> WindowsToIana = new(StringComparer.OrdinalIgnoreCase)
    {
        ["W. Europe Standard Time"] = "Europe/Berlin", ["Romance Standard Time"] = "Europe/Paris", ["Central Europe Standard Time"] = "Europe/Budapest",
        ["Central European Standard Time"] = "Europe/Warsaw", ["GMT Standard Time"] = "Europe/London", ["Greenwich Standard Time"] = "Atlantic/Reykjavik",
        ["E. Europe Standard Time"] = "Europe/Chisinau", ["FLE Standard Time"] = "Europe/Kiev", ["GTB Standard Time"] = "Europe/Bucharest",
        ["Russian Standard Time"] = "Europe/Moscow", ["Turkey Standard Time"] = "Europe/Istanbul", ["Israel Standard Time"] = "Asia/Jerusalem",
        ["Eastern Standard Time"] = "America/New_York", ["Central Standard Time"] = "America/Chicago", ["Mountain Standard Time"] = "America/Denver",
        ["Pacific Standard Time"] = "America/Los_Angeles", ["US Mountain Standard Time"] = "America/Phoenix", ["Alaskan Standard Time"] = "America/Anchorage",
        ["Hawaiian Standard Time"] = "Pacific/Honolulu", ["Atlantic Standard Time"] = "America/Halifax", ["Canada Central Standard Time"] = "America/Regina",
        ["Central Standard Time (Mexico)"] = "America/Mexico_City", ["SA Pacific Standard Time"] = "America/Bogota", ["E. South America Standard Time"] = "America/Sao_Paulo",
        ["Argentina Standard Time"] = "America/Buenos_Aires", ["India Standard Time"] = "Asia/Calcutta", ["China Standard Time"] = "Asia/Shanghai",
        ["Tokyo Standard Time"] = "Asia/Tokyo", ["Korea Standard Time"] = "Asia/Seoul", ["Singapore Standard Time"] = "Asia/Singapore",
        ["Arabian Standard Time"] = "Asia/Dubai", ["Arab Standard Time"] = "Asia/Riyadh", ["Pakistan Standard Time"] = "Asia/Karachi",
        ["SE Asia Standard Time"] = "Asia/Bangkok", ["AUS Eastern Standard Time"] = "Australia/Sydney", ["E. Australia Standard Time"] = "Australia/Brisbane",
        ["AUS Central Standard Time"] = "Australia/Darwin", ["W. Australia Standard Time"] = "Australia/Perth", ["New Zealand Standard Time"] = "Pacific/Auckland",
        ["South Africa Standard Time"] = "Africa/Johannesburg", ["Egypt Standard Time"] = "Africa/Cairo", ["W. Central Africa Standard Time"] = "Africa/Lagos",
        ["UTC"] = "Etc/UTC", ["Coordinated Universal Time"] = "Etc/UTC",
    };

    /// <summary>
    /// A zone from a <c>VTIMEZONE</c> with yearly STANDARD and DAYLIGHT rules (Outlook's "Customized Time Zone" style). Null when the
    /// definition has no usable offset.
    /// </summary>
    public static TimeZoneInfo? FromDefinition(string id, IReadOnlyList<IcsZoneObservance> observances)
    {
        var standard = observances.Where(o => !o.Daylight).OrderByDescending(o => o.Start).FirstOrDefault();
        var daylight = observances.Where(o => o.Daylight).OrderByDescending(o => o.Start).FirstOrDefault();
        if (standard is null && daylight is null) return null;
        try
        {
            var baseOffset = (standard ?? daylight!).OffsetTo;
            if (standard is null || daylight is null || standard.Month == 0 || daylight.Month == 0)
                return TimeZoneInfo.CreateCustomTimeZone(id, baseOffset, id, id);
            TimeZoneInfo.TransitionTime Transition(IcsZoneObservance o)
                => TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, o.StartTime.Hour, o.StartTime.Minute, o.StartTime.Second), o.Month, o.Week is < 0 or > 4 ? 5 : o.Week, o.DayOfWeek);
            var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, daylight.OffsetTo - standard.OffsetTo,
                Transition(daylight), Transition(standard));
            return TimeZoneInfo.CreateCustomTimeZone(id, standard.OffsetTo, id, id, id, [rule]);
        }
        catch (Exception e) when (e is ArgumentException or InvalidTimeZoneException) { return null; }
    }
}

/// <summary>One STANDARD or DAYLIGHT block of a VTIMEZONE: where the offset becomes <see cref="OffsetTo"/> and the yearly rule that repeats it.</summary>
public sealed record IcsZoneObservance(bool Daylight, DateTime Start, TimeSpan OffsetTo, int Month, int Week, DayOfWeek DayOfWeek, TimeOnly StartTime);
