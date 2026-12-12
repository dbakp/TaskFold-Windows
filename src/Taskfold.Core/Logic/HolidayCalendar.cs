using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>A refusal with a sentence fit for the screen (the Mac's <c>AppFailure</c>).</summary>
public sealed class HolidayFailure(string message) : Exception(message);

/// <summary>One excluded date and the names of the holidays on it.</summary>
public sealed record HolidayDay(string Date, IReadOnlyList<string> Names);

/// <summary>
/// A bounded all-day iCalendar review, independent of any network (Mac: <c>HolidayCalendarFile</c>). Unsupported recurrence or override
/// semantics fail the whole review, never a partial calendar.
/// </summary>
public sealed class HolidayCalendarFile
{
    /// <summary>Largest file read.</summary>
    public const int MaximumBytes = 1_000_000;

    /// <summary>The reviewed year.</summary>
    public int Year { get; }
    /// <summary>The calendar's name (<c>X-WR-CALNAME</c>), or "Holiday calendar".</summary>
    public string Name { get; }
    /// <summary>SHA-256 of the file, lower-case hex.</summary>
    public string Digest { get; }
    /// <summary>The excluded dates of the year, ascending.</summary>
    public IReadOnlyList<HolidayDay> Days { get; }

    sealed record Property(string Name, Dictionary<string, string> Parameters, string Value);

    static HolidayFailure Fail(string detail) => new(detail);

    HolidayCalendarFile(int year, string name, string digest, List<HolidayDay> days) { Year = year; Name = name; Digest = digest; Days = days; }

    /// <summary>Reads at most <see cref="MaximumBytes"/> from a file.</summary>
    public static byte[] Read(string path)
    {
        var info = new FileInfo(path);
        if (info.Exists && info.Length > MaximumBytes) throw Fail("Choose a holiday calendar no larger than 1 MB.");
        using var stream = File.OpenRead(path);
        using var buffer = new MemoryStream();
        var chunk = new byte[65536];
        int n;
        while ((n = stream.Read(chunk, 0, Math.Min(chunk.Length, MaximumBytes + 1 - (int)buffer.Length))) > 0)
        {
            buffer.Write(chunk, 0, n);
            if (buffer.Length > MaximumBytes) throw Fail("Choose a holiday calendar no larger than 1 MB.");
        }
        return buffer.ToArray();
    }

    static Property ParseProperty(string line)
    {
        var quoted = false; var separator = -1;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            if (line[i] == ':' && !quoted) { separator = i; break; }
        }
        if (separator < 0 || quoted) throw Fail("The calendar has a malformed property.");
        var header = new List<string>(); var field = new StringBuilder(); var inQuotes = false;
        foreach (var c in line[..separator])
        {
            if (c == '"') inQuotes = !inQuotes;
            if (c == ';' && !inQuotes) { header.Add(field.ToString()); field.Clear(); } else field.Append(c);
        }
        header.Add(field.ToString());
        var name = header[0].ToUpperInvariant();
        if (!Regex.IsMatch(name, "^[A-Z0-9-]+$", RegexOptions.CultureInvariant)) throw Fail("The calendar has an invalid property name.");
        var parameters = new Dictionary<string, string>();
        foreach (var part in header.Skip(1))
        {
            var pieces = part.Split('=', 2);
            if (pieces.Length != 2) throw Fail("The calendar has a malformed parameter.");
            var key = pieces[0].ToUpperInvariant();
            if (parameters.ContainsKey(key)) throw Fail("The calendar repeats a property parameter.");
            parameters[key] = pieces[1].Trim('"');
        }
        return new Property(name, parameters, line[(separator + 1)..]);
    }

    static ReminderCivilDay Civil(string value)
    {
        if (!Regex.IsMatch(value, "^[0-9]{8}$", RegexOptions.CultureInvariant)) throw Fail("Use an all-day holiday calendar, with date-only events.");
        return ReminderCivilDay.Parse(value[..4] + "-" + value.Substring(4, 2) + "-" + value[6..]) ?? throw Fail("The calendar contains an invalid date.");
    }

    static List<ReminderCivilDay> DateProperty(Property property)
    {
        if (!property.Parameters.TryGetValue("VALUE", out var kind) || kind.ToUpperInvariant() != "DATE" || property.Parameters.Keys.Any(k => k != "VALUE"))
            throw Fail("Use a calendar whose holiday events are all-day dates.");
        return property.Value.Split(',').Select(Civil).ToList();
    }

    static string Text(string value)
    {
        var result = new StringBuilder(); var escaping = false;
        foreach (var c in value)
        {
            if (escaping)
            {
                switch (c) { case 'n' or 'N': result.Append(' '); break; case '\\' or ',' or ';': result.Append(c); break; default: throw Fail("The calendar contains an invalid text escape."); }
                escaping = false;
            }
            else if (c == '\\') escaping = true; else result.Append(c);
        }
        if (escaping) throw Fail("The calendar contains an incomplete text escape.");
        var text = result.ToString().Trim();
        return text.Length > 240 ? text[..240] : text;
    }

    /// <summary>Reviews the calendar for one year. Throws <see cref="HolidayFailure"/> with a sentence for the person when it cannot be used safely.</summary>
    public static HolidayCalendarFile Parse(byte[] data, int year)
    {
        if (data.Length > MaximumBytes || year is < 1 or > 9999) throw Fail("Choose a holiday calendar up to 1 MB and a year from 1 to 9999.");
        // Unfold bytes before decoding, including folds inside a multibyte character.
        var unfolded = new List<byte>(data.Length); var index = 0;
        while (index < data.Length)
        {
            var newline = data[index] == 13 && index + 1 < data.Length && data[index + 1] == 10 ? 2 : data[index] == 10 ? 1 : 0;
            if (newline > 0 && index + newline < data.Length && (data[index + newline] == 32 || data[index + newline] == 9)) index += newline + 1;
            else { unfolded.Add(data[index]); index++; }
        }
        string source;
        try { source = new UTF8Encoding(false, true).GetString(unfolded.ToArray()); }
        catch (DecoderFallbackException) { throw Fail("Choose a UTF-8 holiday calendar."); }
        if (source.Length > 0 && source[0] == '﻿') source = source[1..];
        source = source.Replace("\r\n", "\n");
        if (source.Contains('\r') || source.Contains('\0')) throw Fail("The calendar contains invalid line endings or characters.");
        var lines = new List<string>();
        foreach (var line in source.Split('\n'))
        {
            if (line.Length == 0) continue;
            if (line[0] is ' ' or '\t')
            {
                if (lines.Count == 0) throw Fail("The calendar begins with an incomplete folded line.");
                lines[^1] += line[1..];
            }
            else lines.Add(line);
            if (lines.Count > 30_000 || Encoding.UTF8.GetByteCount(lines[^1]) > 16_384) throw Fail("The calendar has too many or excessively long properties.");
        }

        var stack = new List<string>(); var events = new List<List<Property>>(); var current = new List<Property>(); var metadata = new Dictionary<string, string>(); var finished = false;
        foreach (var line in lines)
        {
            var p = ParseProperty(line);
            if (p.Name == "BEGIN")
            {
                if (finished || stack.Count >= 8) throw Fail("The calendar has invalid component nesting.");
                if (stack.Count == 0) { if (p.Value != "VCALENDAR") throw Fail("Choose an iCalendar (.ics) file."); }
                else if (stack.SequenceEqual(["VCALENDAR"])) { if (p.Value is not ("VEVENT" or "VTIMEZONE")) throw Fail("Use an event calendar, not invitations or to-do records."); }
                else if (stack[^1] == "VEVENT") { if (p.Value != "VALARM") throw Fail("The calendar has an unsupported nested event."); }
                stack.Add(p.Value);
                if (p.Value == "VEVENT") current = [];
            }
            else if (p.Name == "END")
            {
                if (stack.Count == 0 || stack[^1] != p.Value) throw Fail("The calendar has an unmatched component.");
                if (p.Value == "VEVENT") { events.Add(current); if (events.Count > 4000) throw Fail("Review a calendar with at most 4,000 events."); }
                stack.RemoveAt(stack.Count - 1);
                if (stack.Count == 0) finished = true;
            }
            else if (stack.SequenceEqual(["VCALENDAR"]))
            {
                if (p.Name is "VERSION" or "METHOD" or "X-WR-CALNAME")
                {
                    if (!metadata.TryAdd(p.Name, p.Value)) throw Fail("The calendar repeats its metadata.");
                }
            }
            else if (stack.SequenceEqual(["VCALENDAR", "VEVENT"])) current.Add(p);
            else if (stack.Count == 0) throw Fail("The calendar contains data outside its calendar component.");
        }
        if (!finished || stack.Count != 0 || !metadata.TryGetValue("VERSION", out var version) || version != "2.0" || (metadata.TryGetValue("METHOD", out var method) && method != "PUBLISH"))
            throw Fail("Use a complete published iCalendar 2.0 holiday calendar.");

        var first = ReminderCivilDay.Make(year, 1, 1)!.Value; var last = ReminderCivilDay.Make(year, 12, 31)!.Value;
        var calendar = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal); var identifiers = new HashSet<string>(); var work = 0;
        foreach (var properties in events)
        {
            Property? One(string key)
            {
                var values = properties.Where(x => x.Name == key).ToList();
                if (values.Count > 1) throw Fail("An event repeats " + key + ".");
                return values.FirstOrDefault();
            }
            var uid = One("UID")?.Value;
            if (string.IsNullOrEmpty(uid) || Encoding.UTF8.GetByteCount(uid) > 1024 || !identifiers.Add(uid))
                throw Fail("The calendar has missing or repeated event identities. Export its current expanded dates first.");
            if (One("RECURRENCE-ID") is not null || One("EXRULE") is not null)
                throw Fail("This calendar uses recurrence overrides that cannot be reviewed safely. Export its expanded all-day dates instead.");
            var status = One("STATUS")?.Value;
            if (status == "CANCELLED") continue;
            if (status is not (null or "CONFIRMED")) throw Fail("Use a confirmed holiday calendar; tentative events need a separate review.");
            var starts = One("DTSTART") is { } startProperty ? DateProperty(startProperty) : [];
            if (starts.Count != 1) throw Fail("Each holiday needs one all-day start date.");
            var start = starts[0];
            var duration = 1;
            if (One("DTEND") is { } endProperty)
            {
                var ends = DateProperty(endProperty);
                if (One("DURATION") is not null || ends.Count != 1) throw Fail("Each holiday needs a single end date or duration.");
                duration = ends[0].Serial - start.Serial;
            }
            else if (One("DURATION") is { } d)
            {
                var m = Regex.Match(d.Value, "^P([0-9]{1,3})([DW])$", RegexOptions.CultureInvariant);
                if (!m.Success) throw Fail("Use whole-day holiday durations.");
                duration = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * (m.Groups[2].Value == "W" ? 7 : 1);
            }
            if (duration is < 1 or > 366) throw Fail("Holiday events must last between 1 and 366 days.");
            var name = One("SUMMARY") is { } summary ? Text(summary.Value) : "Holiday";
            var set = new HashSet<ReminderCivilDay> { start };
            if (One("RRULE") is { } rule) set.UnionWith(Expand(rule.Value, start, last, ref work));
            foreach (var p in properties.Where(x => x.Name == "RDATE")) set.UnionWith(DateProperty(p));
            foreach (var p in properties.Where(x => x.Name == "EXDATE")) set.ExceptWith(DateProperty(p));
            foreach (var s in set)
            {
                if (s > last || s.Serial + duration - 1 < first.Serial) continue;
                for (var serial = Math.Max(first.Serial, s.Serial); serial <= Math.Min(last.Serial, s.Serial + duration - 1); serial++)
                {
                    var key = ReminderCivilDay.FromSerial(serial)!.Value.Key;
                    if (!calendar.TryGetValue(key, out var names)) calendar[key] = names = new SortedSet<string>(StringComparer.Ordinal);
                    names.Add(name.Length == 0 ? "Holiday" : name);
                    if (names.Count > 16) throw Fail("Use a dedicated holiday calendar with at most 16 events on each date.");
                }
            }
        }
        var calendarName = metadata.TryGetValue("X-WR-CALNAME", out var raw) ? Text(raw) : "Holiday calendar";
        var digest = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        return new HolidayCalendarFile(year, calendarName, digest, calendar.Select(kv => new HolidayDay(kv.Key, kv.Value.ToList())).ToList());
    }

    static List<ReminderCivilDay> Expand(string text, ReminderCivilDay start, ReminderCivilDay end, ref int work)
    {
        var rule = new Dictionary<string, string>();
        foreach (var token in text.Split(';'))
        {
            var pair = token.Split('=');
            if (pair.Length != 2 || !rule.TryAdd(pair[0], pair[1])) throw Fail("The holiday repeat rule is malformed.");
        }
        var allowedKeys = new HashSet<string> { "FREQ", "INTERVAL", "BYMONTH", "BYMONTHDAY", "BYDAY", "BYSETPOS", "COUNT", "UNTIL", "WKST" };
        const string unsupported = "This calendar uses an unsupported holiday repeat rule. Export expanded all-day dates instead.";
        if (!rule.Keys.All(allowedKeys.Contains) || !rule.TryGetValue("FREQ", out var frequency) || frequency is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY")) throw Fail(unsupported);
        if ((rule.TryGetValue("WKST", out var wkst) && wkst != "MO") || (rule.ContainsKey("COUNT") && rule.ContainsKey("UNTIL"))) throw Fail(unsupported);
        if (!int.TryParse(rule.GetValueOrDefault("INTERVAL", "1"), NumberStyles.None, CultureInfo.InvariantCulture, out var interval) || interval is < 1 or > 999) throw Fail(unsupported);
        int? count = null;
        if (rule.TryGetValue("COUNT", out var countText))
        {
            if (!int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var c) || c is < 1 or > 100_000) throw Fail(unsupported);
            count = c;
        }
        List<int>? Integers(string key, int low, int high, bool negative = false)
        {
            if (!rule.TryGetValue(key, out var value)) return null;
            var parts = value.Split(',');
            var values = parts.Select(p => int.TryParse(p, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? (int?)v : null).ToList();
            if (values.Any(v => v is null) || values.Any(v => !((v >= low && v <= high) || (negative && -v >= low && -v <= high)))) throw Fail("The calendar has an invalid holiday repeat value.");
            return values.Select(v => v!.Value).ToList();
        }
        var months = Integers("BYMONTH", 1, 12); var monthDays = Integers("BYMONTHDAY", 1, 31, true); var positions = Integers("BYSETPOS", 1, 366, true);
        var monthly = frequency is "MONTHLY" or "YEARLY";
        if (positions is not null && !(monthly && (rule.ContainsKey("BYDAY") || monthDays is not null))) throw Fail("Export expanded dates for this holiday position rule.");
        var weekdayIndex = new Dictionary<string, int> { ["SU"] = 0, ["MO"] = 1, ["TU"] = 2, ["WE"] = 3, ["TH"] = 4, ["FR"] = 5, ["SA"] = 6 };
        var days = new List<(int? Ordinal, int Weekday)>();
        if (rule.TryGetValue("BYDAY", out var byDay))
        {
            foreach (var item in byDay.Split(','))
            {
                if (item.Length < 2 || !weekdayIndex.TryGetValue(item[^2..], out var weekday)) throw Fail("The calendar has an invalid repeated weekday.");
                var prefix = item[..^2];
                int? ordinal = prefix.Length == 0 ? null : int.TryParse(prefix, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var o) ? o : 0;
                if (prefix.Length > 0 && (ordinal is null or 0 || Math.Abs(ordinal.Value) > 5)) throw Fail("Export expanded dates for this holiday weekday rule.");
                if (ordinal is not null && (!monthly || (frequency == "YEARLY" && months is null))) throw Fail("Export expanded dates for this holiday weekday rule.");
                days.Add((ordinal, weekday));
            }
        }
        if (frequency == "WEEKLY" && monthDays is not null) throw Fail("The calendar combines unsupported weekly repeat fields.");
        ReminderCivilDay? until = rule.TryGetValue("UNTIL", out var untilText) ? Civil(untilText) : null;
        if (until is { } u && u < start) throw Fail("The holiday repeat end precedes its start.");
        var maximum = until is { } uu && uu < end ? uu : end;
        if (start > maximum) return [];
        var day = start; var result = new List<ReminderCivilDay>(); var consumed = 0;
        var candidates = new List<ReminderCivilDay>(); int? group = null;
        ReminderCivilDay expansionEnd;
        if (positions is not null)
        {
            day = ReminderCivilDay.Make(start.Year, frequency == "YEARLY" ? 1 : start.Month, 1)!.Value;
            var month = frequency == "YEARLY" ? 12 : maximum.Month;
            expansionEnd = ReminderCivilDay.Make(maximum.Year, month, ReminderCivilDay.MonthLength(maximum.Year, month))!.Value;
        }
        else expansionEnd = maximum;
        void Flush()
        {
            if (positions is null) return;
            var selected = positions.Select(p => p > 0 ? p - 1 : candidates.Count + p).ToHashSet();
            for (var i = 0; i < candidates.Count; i++)
            {
                if (!selected.Contains(i) || candidates[i] < start || candidates[i] > maximum) continue;
                if (count is { } cap && consumed >= cap) break;
                result.Add(candidates[i]); consumed++;
            }
            candidates = [];
        }
        var startMonday = start.Serial - (start.Weekday + 6) % 7;
        while (day <= expansionEnd)
        {
            if (positions is not null)
            {
                var key = frequency == "YEARLY" ? day.Year : day.Year * 12 + day.Month;
                if (group != key) { Flush(); group = key; if (count is { } cap && consumed >= cap) break; }
            }
            if (++work > 2_000_000) throw Fail("This calendar needs too much recurrence expansion. Export the selected year’s expanded dates instead.");
            var yearOffset = day.Year - start.Year; var monthOffset = yearOffset * 12 + day.Month - start.Month; var serialOffset = day.Serial - start.Serial;
            var monday = day.Serial - (day.Weekday + 6) % 7;
            var periodMatches = frequency switch
            {
                "DAILY" => serialOffset % interval == 0, "WEEKLY" => ((monday - startMonday) / 7) % interval == 0, "MONTHLY" => monthOffset % interval == 0, _ => yearOffset % interval == 0,
            };
            var length = ReminderCivilDay.MonthLength(day.Year, day.Month);
            var monthMatches = months?.Contains(day.Month) ?? !(frequency == "YEARLY" && monthDays is null && days.Count == 0 && day.Month != start.Month);
            var dayMatches = monthDays is not null ? monthDays.Any(m => m > 0 ? day.Day == m : day.Day == length + m + 1) : !(monthly && days.Count == 0 && day.Day != start.Day);
            var weekdayMatches = days.Count == 0 ? frequency != "WEEKLY" || day.Weekday == start.Weekday
                : days.Any(x => day.Weekday == x.Weekday && (x.Ordinal is null || (x.Ordinal > 0 ? (day.Day - 1) / 7 + 1 == x.Ordinal : -((length - day.Day) / 7 + 1) == x.Ordinal)));
            if (periodMatches && monthMatches && dayMatches && weekdayMatches)
            {
                if (positions is not null) candidates.Add(day);
                else { consumed++; result.Add(day); if (count is { } cap && consumed >= cap) break; }
            }
            if (day.Adding(1) is not { } next) break;
            day = next;
        }
        Flush();
        if (!(start > end || (result.Count > 0 && result[0] == start))) throw Fail("The holiday start does not match its repeat rule. Export expanded dates instead.");
        return result;
    }

    /// <summary>The policy this review proposes (null when the name or region is blank or too long).</summary>
    public ReminderHolidayPolicy? Policy(string source, string region, ReminderHolidayMode mode, bool avoidWeekends)
        => ReminderHolidayPolicy.FromRaw(new JsonObject
        {
            ["version"] = Row.Num(1), ["year"] = Row.Num(Year), ["dates"] = Rec.ArrayOf(Days.Select(d => d.Date)), ["source"] = source.Trim(), ["region"] = region.Trim(),
            ["digest"] = Digest, ["mode"] = mode == ReminderHolidayMode.Skip ? "skip" : "next-day", ["avoid_weekends"] = avoidWeekends,
        });
}

/// <summary>A country as the holiday service lists it.</summary>
public sealed record HolidayCountry(string Code, string Name);

/// <summary>One country and year of public holidays as the service returned them (Mac: <c>CountryHolidayCalendar.Snapshot</c>).</summary>
public sealed class CountryHolidaySnapshot
{
    /// <summary>One entry of the service's list.</summary>
    public sealed record Holiday(string Date, string Name, string CountryCode, bool NationalHoliday, IReadOnlyList<string>? SubdivisionCodes, IReadOnlyList<string> HolidayTypes);

    /// <summary>The year.</summary>
    public int Year { get; }
    /// <summary>Two-letter country code.</summary>
    public string Country { get; }
    /// <summary>SHA-256 of the response, lower-case hex.</summary>
    public string Digest { get; }
    /// <summary>Every entry.</summary>
    public IReadOnlyList<Holiday> Holidays { get; }

    internal CountryHolidaySnapshot(int year, string country, string digest, IReadOnlyList<Holiday> holidays) { Year = year; Country = country; Digest = digest; Holidays = holidays; }

    /// <summary>Region codes that have public holidays of their own, ascending.</summary>
    public IReadOnlyList<string> Subdivisions
        => Holidays.Where(h => h.HolidayTypes.Contains("Public")).SelectMany(h => h.SubdivisionCodes ?? []).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();

    /// <summary>The public holidays a person in <paramref name="subdivision"/> (or anywhere, when null) has off.</summary>
    public List<HolidayDay> Days(string? subdivision)
    {
        var values = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var h in Holidays)
        {
            if (!h.HolidayTypes.Contains("Public")) continue;
            if (!(h.NationalHoliday || (subdivision is not null && h.SubdivisionCodes?.Contains(subdivision) == true))) continue;
            if (!values.TryGetValue(h.Date, out var names)) values[h.Date] = names = new SortedSet<string>(StringComparer.Ordinal);
            names.Add(h.Name);
        }
        return values.Select(kv => new HolidayDay(kv.Key, kv.Value.ToList())).ToList();
    }
}

/// <summary>Public country calendars (Nager.Holidays), fetched only when asked for and then kept as an offline snapshot (Mac: <c>CountryHolidayCalendar</c>).</summary>
public static class CountryHolidayCalendar
{
    /// <summary>The service's base address.</summary>
    public const string BaseAddress = "https://nagerholidays.com/api/v4/";
    /// <summary>The source name stored in a policy.</summary>
    public const string SourceName = "Nager.Holidays";

    static readonly HashSet<string> Types = ["Public", "Bank", "School", "Authorities", "Optional", "Observance"];
    static readonly HolidayFailure Unsupported = new("The holiday service returned an unsupported calendar. Your saved reminder has not changed. Try again or use a calendar file.");

    /// <summary>True for two upper-case letters.</summary>
    public static bool ValidCountry(string code) => Regex.IsMatch(code, "^[A-Z]{2}$", RegexOptions.CultureInvariant);
    /// <summary>True for <c>AA-X</c>..<c>AA-XXX</c> beginning with the country.</summary>
    public static bool ValidSubdivision(string code, string country) => CountryHolidayOrigin.ValidSubdivision(code, country);

    static bool ValidName(string value) => value.Trim().Length > 0 && new StringInfo(value).LengthInTextElements <= 160 && !value.Any(char.IsControl);

    /// <summary>The address of the country list (both null) or of one country and year.</summary>
    public static string Address(string? country = null, int? year = null)
    {
        if (country is not null && year is { } y && ValidCountry(country) && y is >= 1 and <= 9999) return BaseAddress + "Holidays/" + country + "/" + y.ToString(CultureInfo.InvariantCulture);
        if (country is null && year is null) return BaseAddress + "Countries/Available";
        throw Unsupported;
    }

    /// <summary>"Skip holidays" without a review step: the country's public holidays for one year, nationwide.</summary>
    public static ReminderHolidayPolicy? Policy(CountryHolidaySnapshot snapshot, string countryName, ReminderHolidayMode mode = ReminderHolidayMode.Skip, bool avoidWeekends = false)
    {
        var name = countryName.Trim();
        var region = (name.Length == 0 ? snapshot.Country : name) + " · Nationwide";
        if (region.Length > 160) region = region[..160];
        return ReminderHolidayPolicy.FromRaw(new JsonObject
        {
            ["version"] = Row.Num(1), ["year"] = Row.Num(snapshot.Year), ["source"] = SourceName, ["region"] = region, ["digest"] = snapshot.Digest,
            ["dates"] = Rec.ArrayOf(snapshot.Days(null).Select(d => d.Date)), ["mode"] = mode == ReminderHolidayMode.Skip ? "skip" : "next-day", ["avoid_weekends"] = avoidWeekends,
            ["origin"] = new JsonObject { ["provider"] = "nager-v4", ["country"] = snapshot.Country },
        });
    }

    /// <summary>Reads the list of countries.</summary>
    public static List<HolidayCountry> Countries(byte[] data)
    {
        if (data.Length > HolidayCalendarFile.MaximumBytes) throw Unsupported;
        try
        {
            using var document = JsonDocument.Parse(data);
            if (document.RootElement.ValueKind != JsonValueKind.Array) throw Unsupported;
            var result = new List<HolidayCountry>();
            foreach (var e in document.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("countryCode", out var code) || !e.TryGetProperty("name", out var name)
                    || code.ValueKind != JsonValueKind.String || name.ValueKind != JsonValueKind.String) throw Unsupported;
                result.Add(new HolidayCountry(code.GetString()!, name.GetString()!));
            }
            if (result.Count is 0 or > 300 || result.Select(c => c.Code).Distinct().Count() != result.Count || !result.All(c => ValidCountry(c.Code) && ValidName(c.Name))) throw Unsupported;
            return result.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (JsonException) { throw Unsupported; }
    }

    /// <summary>Reads one country and year, refusing anything that does not match what was asked for.</summary>
    public static CountryHolidaySnapshot Snapshot(byte[] data, int year, string country)
    {
        if (year is < 1 or > 9999 || !ValidCountry(country) || data.Length > HolidayCalendarFile.MaximumBytes) throw Unsupported;
        try
        {
            using var document = JsonDocument.Parse(data);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > 1000) throw Unsupported;
            var values = new List<CountryHolidaySnapshot.Holiday>();
            foreach (var e in document.RootElement.EnumerateArray())
            {
                string? Get(string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                List<string>? Strings(string key)
                {
                    if (!e.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
                    if (v.ValueKind != JsonValueKind.Array) throw Unsupported;
                    return v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : throw Unsupported).ToList();
                }
                if (Get("date") is not { } date || Get("name") is not { } name || Get("countryCode") is not { } code || Strings("holidayTypes") is not { } types) throw Unsupported;
                var national = e.TryGetProperty("nationalHoliday", out var n) && n.ValueKind is JsonValueKind.True or JsonValueKind.False ? n.GetBoolean() : throw Unsupported;
                var subdivisions = Strings("subdivisionCodes");
                if (ReminderCivilDay.Parse(date) is not { } day || day.Year != year || code != country || !ValidName(name) || types.Count is 0 or > 6 || !types.All(Types.Contains)
                    || (subdivisions?.Count ?? 0) > 300 || !(subdivisions ?? []).All(s => ValidSubdivision(s, country)) || !(national || (subdivisions?.Count ?? 0) > 0)) throw Unsupported;
                values.Add(new CountryHolidaySnapshot.Holiday(date, name, code, national, subdivisions, types));
            }
            return new CountryHolidaySnapshot(year, country, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), values);
        }
        catch (JsonException) { throw Unsupported; }
        catch (InvalidOperationException) { throw Unsupported; }
    }
}

/// <summary>Where holiday responses come from. The app uses the public service; tests use a fake. Never called from tests or previews.</summary>
public interface IHolidayService
{
    /// <summary>The bytes the service returned for this address; throws <see cref="HolidayFailure"/> when it is unavailable.</summary>
    Task<byte[]> GetAsync(string address, CancellationToken cancel = default);
}

/// <summary>Fetching country calendars through an <see cref="IHolidayService"/>.</summary>
public static class HolidayFetching
{
    /// <summary>Asks for a country's holidays for one year.</summary>
    public static async Task<CountryHolidaySnapshot> SnapshotAsync(IHolidayService service, string country, int year, CancellationToken cancel = default)
        => CountryHolidayCalendar.Snapshot(await service.GetAsync(CountryHolidayCalendar.Address(country, year), cancel), year, country);

    /// <summary>Asks for the countries the service lists.</summary>
    public static async Task<List<HolidayCountry>> CountriesAsync(IHolidayService service, CancellationToken cancel = default)
        => CountryHolidayCalendar.Countries(await service.GetAsync(CountryHolidayCalendar.Address(), cancel));
}

/// <summary>Country/year responses this session already holds, and when a failed one may be asked again, so repeated reschedules while offline do not keep calling the holiday service.</summary>
public sealed class HolidaySnapshotCache(TimeSpan? retryInterval = null)
{
    readonly Dictionary<string, CountryHolidaySnapshot> _snapshots = [];
    readonly Dictionary<string, DateTimeOffset> _retryAfter = [];
    readonly object _gate = new();
    readonly TimeSpan _interval = retryInterval ?? TimeSpan.FromMinutes(5);

    /// <summary>The snapshot for a country and year, loading it once; after a failure the same request waits unless <paramref name="retrying"/>.</summary>
    public async Task<CountryHolidaySnapshot> SnapshotAsync(string country, int year, Func<string, int, Task<CountryHolidaySnapshot>> load, DateTimeOffset now, bool retrying = false)
    {
        var key = country + "|" + year.ToString(CultureInfo.InvariantCulture);
        lock (_gate)
        {
            if (_snapshots.TryGetValue(key, out var held)) return held;
            if (!retrying && _retryAfter.TryGetValue(key, out var after) && now < after) throw new HolidayFailure("Holiday dates will load when you’re online.");
        }
        try
        {
            var snapshot = await load(country, year);
            lock (_gate) { _snapshots[key] = snapshot; _retryAfter.Remove(key); }
            return snapshot;
        }
        catch { lock (_gate) _retryAfter[key] = now + _interval; throw; }
    }

    /// <summary>Back online: the next pass asks again at once.</summary>
    public void ForgetFailures() { lock (_gate) _retryAfter.Clear(); }
}

/// <summary>Keeping country policies covering the years their reminders reach (Mac: <c>HolidayYearCoverage.loading</c> and <c>refreshing</c>).</summary>
public static class HolidayYearLoading
{
    /// <summary>Loads one country and year.</summary>
    public delegate Task<CountryHolidaySnapshot> Fetch(string country, int year);

    /// <summary>The policy with every missing year it could fetch added and past years dropped; null policy when nothing changed.</summary>
    public static async Task<(ReminderHolidayPolicy? Policy, List<int> Failed)> LoadingAsync(ReminderHolidaySchedule schedule, DateTimeOffset now, Fetch fetch)
    {
        if (schedule.Policy.Origin is not { } origin) return (null, []);
        var fetched = new List<ReminderHolidayPolicy.Year>(); var failed = new List<int>();
        foreach (var year in HolidayYearCoverage.Missing(schedule, now))
        {
            try
            {
                var snapshot = await fetch(origin.Country, year);
                if (snapshot.Year != year || snapshot.Country != origin.Country
                    || ReminderHolidayPolicy.Year.Create(year, snapshot.Days(origin.Subdivision).Select(d => d.Date), snapshot.Digest) is not { } value) { failed.Add(year); continue; }
                fetched.Add(value);
            }
            catch { failed.Add(year); }
        }
        var current = ReminderCivilDay.Current(now, schedule.Base.Zone)?.Year ?? schedule.Policy.FirstYear;
        return (HolidayYearCoverage.Updated(schedule.Policy, fetched, current), failed);
    }

    /// <summary>The task with every country policy refreshed; null task when nothing changed.</summary>
    public static async Task<(JsonObject? Task, List<int> Failed)> RefreshingAsync(JsonObject task, DateTimeOffset now, Fetch fetch)
    {
        var rows = ReminderSpec.Rows(task); var changed = false; var failed = new List<int>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (ReminderSpec.FromRow(rows[i]) is not { LocallyEditable: true } spec || spec.HolidaySchedule is not { } schedule || schedule.Policy.Origin is null) continue;
            var result = await LoadingAsync(schedule, now, fetch);
            failed.AddRange(result.Failed);
            if (result.Policy is not { } policy || spec.SettingHolidayPolicy(policy) is not { } next || JsonNode.DeepEquals(next.Raw, spec.Raw)) continue;
            rows[i] = next.Raw; changed = true;
        }
        if (!changed) return (null, failed);
        var updated = task.Clone();
        var array = new JsonArray(); foreach (var r in rows) array.Add(r?.DeepClone());
        updated["reminder_specs"] = array;
        return (updated, failed);
    }
}

/// <summary>The country a new "Skip holidays" reminder starts from, on this device (Mac: <c>HolidayDefaults</c>).</summary>
public static class HolidayDefaults
{
    /// <summary>Key of the default country code.</summary>
    public const string CountryKey = "taskfold.holidays.defaultCountry";
    /// <summary>Key of the default country name.</summary>
    public const string NameKey = "taskfold.holidays.defaultCountryName";
    /// <summary>Key of the default mode (<c>skip</c> or <c>next-day</c>).</summary>
    public const string ModeKey = "taskfold.holidays.defaultMode";
    /// <summary>Key of "also avoid Saturday and Sunday".</summary>
    public const string WeekendsKey = "taskfold.holidays.avoidWeekends";

    /// <summary>The mode stored under <see cref="ModeKey"/>; skipping when unset or unknown.</summary>
    public static ReminderHolidayMode Mode(string? stored) => stored == "next-day" ? ReminderHolidayMode.NextDay : ReminderHolidayMode.Skip;
    /// <summary>The stored form of a mode.</summary>
    public static string Key(ReminderHolidayMode mode) => mode == ReminderHolidayMode.Skip ? "skip" : "next-day";

    /// <summary>Every country this device knows by name, sorted (offline; the holiday service is asked only for the chosen one).</summary>
    public static List<HolidayCountry> Regions(IEnumerable<(string Code, string Name)> known)
        => known.Where(r => CountryHolidayCalendar.ValidCountry(r.Code) && r.Name.Trim().Length > 0).GroupBy(r => r.Code).Select(g => new HolidayCountry(g.Key, g.First().Name))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>
    /// The default country's public holidays for <paramref name="year"/>, with the default holiday choices, plus the later years
    /// <paramref name="schedule"/> already reaches. Only <paramref name="year"/> must load; a later year that fails loads on its own later.
    /// </summary>
    public static async Task<ReminderHolidayPolicy> PolicyAsync(string country, string name, int year, ReminderHolidayMode mode, bool avoidWeekends, HolidayYearLoading.Fetch fetch,
        ReminderCalendarSchedule? schedule = null, DateTimeOffset? now = null)
    {
        var snapshot = await fetch(country, year);
        var policy = CountryHolidayCalendar.Policy(snapshot, name, mode, avoidWeekends)
            ?? throw new HolidayFailure("The holiday service returned an unsupported calendar. Your saved reminder has not changed.");
        if (schedule is null) return policy;
        var fields = schedule.Raw; fields["holiday_policy"] = policy.Raw;
        if (ReminderHolidaySchedule.FromRaw(fields) is not { } holiday) return policy;
        return (await HolidayYearLoading.LoadingAsync(holiday, now ?? DateTimeOffset.Now, fetch)).Policy ?? policy;
    }
}
