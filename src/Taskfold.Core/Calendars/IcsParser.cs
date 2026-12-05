using System.Globalization;
using System.Text;

namespace Taskfold.Core;

/// <summary>One content line of an iCalendar file: name, parameters (names upper-cased, quotes removed) and the raw value.</summary>
public sealed record IcsLine(string Name, IReadOnlyDictionary<string, string> Params, string Value)
{
    /// <summary>A parameter value or null.</summary>
    public string? Param(string name) => Params.TryGetValue(name, out var v) ? v : null;
}

/// <summary>A date or a date-time as written in the feed: a civil date, an optional wall time, UTC or a TZID.</summary>
public readonly record struct IcsTime(DateOnly Date, TimeOnly? Time, bool Utc = false, string? TzId = null)
{
    /// <summary>True for a DATE value (all-day).</summary>
    public bool IsDate => Time is null;

    /// <summary>Parses "20261205", "20261205T090000" or "20261205T090000Z". Null when malformed.</summary>
    public static IcsTime? Parse(string value, string? tzid = null)
    {
        value = value.Trim();
        if (value.Length < 8 || !int.TryParse(value.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y)
            || !int.TryParse(value.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var mo)
            || !int.TryParse(value.AsSpan(6, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var d)) return null;
        if (y < 1 || mo is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo)) return null;
        var date = new DateOnly(y, mo, d);
        if (value.Length == 8) return new IcsTime(date, null);
        if (value.Length < 15 || (value[8] != 'T' && value[8] != 't')) return null;
        if (!int.TryParse(value.AsSpan(9, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(value.AsSpan(11, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var mi)
            || !int.TryParse(value.AsSpan(13, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var s)) return null;
        if (h > 24 || mi > 59 || s > 60) return null;
        var utc = value.Length > 15 && (value[15] == 'Z' || value[15] == 'z');
        if (h == 24) { date = date.AddDays(1); h = 0; }
        return new IcsTime(date, new TimeOnly(h, mi, Math.Min(s, 59)), utc, utc ? null : tzid);
    }
}

/// <summary>A weekday in a BYDAY list with its optional ordinal ("2MO" is the second Monday, "-1FR" the last Friday).</summary>
public readonly record struct IcsWeekday(int Ordinal, DayOfWeek Day);

/// <summary>The recurrence frequencies the expander understands.</summary>
public enum IcsFrequency { None, Daily, Weekly, Monthly, Yearly }

/// <summary>A parsed RRULE.</summary>
public sealed class IcsRule
{
    /// <summary>FREQ (None for one the app does not expand, such as HOURLY).</summary>
    public IcsFrequency Frequency { get; set; }
    /// <summary>INTERVAL (at least 1).</summary>
    public int Interval { get; set; } = 1;
    /// <summary>COUNT or null.</summary>
    public int? Count { get; set; }
    /// <summary>UNTIL or null.</summary>
    public IcsTime? Until { get; set; }
    /// <summary>BYDAY.</summary>
    public List<IcsWeekday> ByDay { get; } = new();
    /// <summary>BYMONTHDAY (negative counts from the month's end).</summary>
    public List<int> ByMonthDay { get; } = new();
    /// <summary>BYMONTH.</summary>
    public List<int> ByMonth { get; } = new();
    /// <summary>BYSETPOS.</summary>
    public List<int> BySetPos { get; } = new();
    /// <summary>WKST (Monday by default).</summary>
    public DayOfWeek WeekStart { get; set; } = DayOfWeek.Monday;

    static readonly Dictionary<string, DayOfWeek> Days = new(StringComparer.OrdinalIgnoreCase)
    { ["MO"] = DayOfWeek.Monday, ["TU"] = DayOfWeek.Tuesday, ["WE"] = DayOfWeek.Wednesday, ["TH"] = DayOfWeek.Thursday, ["FR"] = DayOfWeek.Friday, ["SA"] = DayOfWeek.Saturday, ["SU"] = DayOfWeek.Sunday };

    /// <summary>Parses the value of an RRULE property; null when it has no FREQ.</summary>
    public static IcsRule? Parse(string value, string? tzid)
    {
        var rule = new IcsRule();
        var hasFreq = false;
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim().ToUpperInvariant(); var val = part[(eq + 1)..].Trim();
            switch (key)
            {
                case "FREQ":
                    hasFreq = true;
                    rule.Frequency = val.ToUpperInvariant() switch { "DAILY" => IcsFrequency.Daily, "WEEKLY" => IcsFrequency.Weekly, "MONTHLY" => IcsFrequency.Monthly, "YEARLY" => IcsFrequency.Yearly, _ => IcsFrequency.None };
                    break;
                case "INTERVAL": if (int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i > 0) rule.Interval = i; break;
                case "COUNT": if (int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var c) && c > 0) rule.Count = c; break;
                case "UNTIL": rule.Until = IcsTime.Parse(val, tzid); break;
                case "WKST": if (Days.TryGetValue(val, out var wk)) rule.WeekStart = wk; break;
                case "BYDAY":
                    foreach (var token in val.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var t = token.Trim();
                        if (t.Length < 2 || !Days.TryGetValue(t[^2..], out var day)) continue;
                        var ordinal = 0;
                        if (t.Length > 2 && !int.TryParse(t[..^2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ordinal)) continue;
                        rule.ByDay.Add(new IcsWeekday(ordinal, day));
                    }
                    break;
                case "BYMONTHDAY": rule.ByMonthDay.AddRange(Ints(val, -31, 31)); break;
                case "BYMONTH": rule.ByMonth.AddRange(Ints(val, 1, 12)); break;
                case "BYSETPOS": rule.BySetPos.AddRange(Ints(val, -366, 366)); break;
            }
        }
        return hasFreq ? rule : null;
    }

    static IEnumerable<int> Ints(string text, int min, int max)
    {
        foreach (var token in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(token.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max && n != 0) yield return n;
    }
}

/// <summary>One VEVENT as written (before it is expanded into occurrences).</summary>
public sealed class IcsEventData
{
    /// <summary>UID (empty when the feed has none).</summary>
    public string Uid { get; set; } = "";
    /// <summary>SUMMARY, unescaped.</summary>
    public string Summary { get; set; } = "";
    /// <summary>DTSTART.</summary>
    public IcsTime Start { get; set; }
    /// <summary>DTEND or null.</summary>
    public IcsTime? End { get; set; }
    /// <summary>DURATION or null.</summary>
    public TimeSpan? Duration { get; set; }
    /// <summary>RRULE or null.</summary>
    public IcsRule? Rule { get; set; }
    /// <summary>EXDATE values.</summary>
    public List<IcsTime> ExDates { get; } = new();
    /// <summary>RDATE values.</summary>
    public List<IcsTime> RDates { get; } = new();
    /// <summary>RECURRENCE-ID or null (this event replaces one occurrence of the series with the same UID).</summary>
    public IcsTime? RecurrenceId { get; set; }
    /// <summary>STATUS:CANCELLED.</summary>
    public bool Cancelled { get; set; }
    /// <summary>TRANSP:TRANSPARENT (true), TRANSP:OPAQUE (false), or null when the event does not say.</summary>
    public bool? Transparent { get; set; }
    /// <summary>CLASS:PRIVATE or CONFIDENTIAL.</summary>
    public bool Private { get; set; }
}

/// <summary>A parsed iCalendar file.</summary>
public sealed class IcsCalendar
{
    /// <summary>X-WR-CALNAME or null.</summary>
    public string? Name { get; set; }
    /// <summary>The events, in file order.</summary>
    public List<IcsEventData> Events { get; } = new();
    /// <summary>Resolves the TZIDs of the events.</summary>
    public required IcsZoneResolver Zones { get; init; }
}

/// <summary>An RFC 5545 reader: folded lines, parameters, VTIMEZONE, VEVENT. Tolerant: a broken event is skipped, never fatal.</summary>
public static class IcsParser
{
    /// <summary>Content lines with folding undone.</summary>
    public static List<IcsLine> Lines(string text)
    {
        var raw = new List<string>();
        foreach (var piece in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (piece.Length > 0 && (piece[0] == ' ' || piece[0] == '\t') && raw.Count > 0) raw[^1] += piece[1..];
            else if (piece.Length > 0) raw.Add(piece);
        }
        var lines = new List<IcsLine>(raw.Count);
        foreach (var line in raw) if (Line(line) is { } parsed) lines.Add(parsed);
        return lines;
    }

    static IcsLine? Line(string line)
    {
        var quoted = false; var colon = -1;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ':' && !quoted) { colon = i; break; }
        }
        if (colon <= 0) return null;
        var head = line[..colon]; var value = line[(colon + 1)..];
        var parts = new List<string>(); var start = 0; quoted = false;
        for (var i = 0; i < head.Length; i++)
        {
            if (head[i] == '"') quoted = !quoted;
            else if (head[i] == ';' && !quoted) { parts.Add(head[start..i]); start = i + 1; }
        }
        parts.Add(head[start..]);
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < parts.Count; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq <= 0) continue;
            props[parts[i][..eq].Trim().ToUpperInvariant()] = parts[i][(eq + 1)..].Trim().Trim('"');
        }
        return new IcsLine(parts[0].Trim().ToUpperInvariant(), props, value);
    }

    /// <summary>Undoes iCalendar text escaping (\n, \,, \;, \\).</summary>
    public static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                i++;
                sb.Append(value[i] is 'n' or 'N' ? '\n' : value[i]);
            }
            else sb.Append(value[i]);
        }
        return sb.ToString();
    }

    /// <summary>Parses "P1DT2H30M", "PT45M", "-PT15M", "P2W".</summary>
    public static TimeSpan? Duration(string value)
    {
        value = value.Trim();
        if (value.Length < 2) return null;
        var sign = 1; var i = 0;
        if (value[0] == '-') { sign = -1; i = 1; } else if (value[0] == '+') i = 1;
        if (i >= value.Length || value[i] != 'P') return null;
        i++;
        var total = TimeSpan.Zero; var time = false; var number = ""; var any = false;
        for (; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsDigit(ch)) { number += ch; continue; }
            if (ch == 'T') { time = true; continue; }
            if (number.Length == 0 || !long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
            number = ""; any = true;
            switch (ch)
            {
                case 'W': total += TimeSpan.FromDays(7 * n); break;
                case 'D': total += TimeSpan.FromDays(n); break;
                case 'H' when time: total += TimeSpan.FromHours(n); break;
                case 'M' when time: total += TimeSpan.FromMinutes(n); break;
                case 'S' when time: total += TimeSpan.FromSeconds(n); break;
                default: return null;
            }
        }
        return number.Length == 0 && any ? sign * total : null;
    }

    /// <summary>Parses a calendar. <paramref name="floating"/> is the zone for times without a TZID.</summary>
    public static IcsCalendar Parse(string text, TimeZoneInfo floating)
    {
        var calendar = new IcsCalendar { Zones = new IcsZoneResolver(floating) };
        var lines = Lines(text);
        var depth = new Stack<string>();
        List<IcsLine>? current = null;
        string? tzid = null; List<IcsZoneObservance>? observances = null;
        List<IcsLine>? observance = null; var observanceDaylight = false;
        foreach (var line in lines)
        {
            if (line.Name == "BEGIN")
            {
                var name = line.Value.Trim().ToUpperInvariant();
                depth.Push(name);
                if (name == "VEVENT") current = new List<IcsLine>();
                else if (name == "VTIMEZONE") { tzid = null; observances = new List<IcsZoneObservance>(); }
                else if ((name == "STANDARD" || name == "DAYLIGHT") && observances is not null) { observance = new List<IcsLine>(); observanceDaylight = name == "DAYLIGHT"; }
                continue;
            }
            if (line.Name == "END")
            {
                var name = line.Value.Trim().ToUpperInvariant();
                if (depth.Count > 0) depth.Pop();
                if (name == "VEVENT" && current is not null)
                {
                    try { if (Event(current) is { } e) calendar.Events.Add(e); }
                    catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException) { }
                    current = null;
                }
                else if ((name == "STANDARD" || name == "DAYLIGHT") && observance is not null && observances is not null)
                {
                    if (Observance(observance, observanceDaylight) is { } o) observances.Add(o);
                    observance = null;
                }
                else if (name == "VTIMEZONE" && tzid is not null && observances is not null)
                {
                    if (IcsZoneResolver.FromDefinition(tzid, observances) is { } zone) calendar.Zones.Custom[tzid] = zone;
                    tzid = null; observances = null;
                }
                continue;
            }
            if (observance is not null) { observance.Add(line); continue; }
            if (current is not null) { if (depth.Count > 0 && depth.Peek() == "VEVENT") current.Add(line); continue; }
            if (observances is not null && line.Name == "TZID" && depth.Count > 0 && depth.Peek() == "VTIMEZONE") tzid = line.Value.Trim().Trim('"');
            else if (line.Name == "X-WR-CALNAME" && depth.Count > 0 && depth.Peek() == "VCALENDAR") calendar.Name = Unescape(line.Value).Trim();
        }
        return calendar;
    }

    static IcsZoneObservance? Observance(List<IcsLine> lines, bool daylight)
    {
        TimeSpan? offset = null; DateTime start = default; var hasStart = false; IcsRule? rule = null;
        foreach (var line in lines)
        {
            switch (line.Name)
            {
                case "TZOFFSETTO": offset = Offset(line.Value); break;
                case "DTSTART": if (IcsTime.Parse(line.Value) is { Time: { } t } time) { start = time.Date.ToDateTime(t); hasStart = true; } break;
                case "RRULE": rule = IcsRule.Parse(line.Value, null); break;
            }
        }
        if (offset is null || !hasStart) return null;
        var month = 0; var week = 0; var dow = start.DayOfWeek;
        if (rule is { Frequency: IcsFrequency.Yearly } && rule.ByMonth.Count == 1 && rule.ByDay.Count == 1)
        { month = rule.ByMonth[0]; week = rule.ByDay[0].Ordinal; dow = rule.ByDay[0].Day; }
        return new IcsZoneObservance(daylight, start, offset.Value, month, week, dow, TimeOnly.FromDateTime(start));
    }

    static TimeSpan? Offset(string value)
    {
        value = value.Trim();
        if (value.Length < 5) return null;
        var sign = value[0] == '-' ? -1 : 1;
        var digits = value.TrimStart('+', '-');
        if (digits.Length < 4 || !int.TryParse(digits.AsSpan(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var h) || !int.TryParse(digits.AsSpan(2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var m)) return null;
        return sign * new TimeSpan(h, m, 0);
    }

    static IcsEventData? Event(List<IcsLine> lines)
    {
        var e = new IcsEventData();
        var hasStart = false;
        string? busyStatus = null;
        foreach (var line in lines)
        {
            var tzid = line.Param("TZID");
            switch (line.Name)
            {
                case "UID": e.Uid = line.Value.Trim(); break;
                case "SUMMARY": e.Summary = Unescape(line.Value).Trim(); break;
                case "DTSTART": if (IcsTime.Parse(line.Value, tzid) is { } s) { e.Start = s; hasStart = true; } break;
                case "DTEND": e.End = IcsTime.Parse(line.Value, tzid); break;
                case "DURATION": e.Duration = Duration(line.Value); break;
                case "RRULE": e.Rule = IcsRule.Parse(line.Value, tzid); break;
                case "EXDATE": foreach (var v in line.Value.Split(',', StringSplitOptions.RemoveEmptyEntries)) if (IcsTime.Parse(v, tzid) is { } x) e.ExDates.Add(x); break;
                case "RDATE":
                    if (line.Param("VALUE")?.Equals("PERIOD", StringComparison.OrdinalIgnoreCase) == true) break;
                    foreach (var v in line.Value.Split(',', StringSplitOptions.RemoveEmptyEntries)) if (IcsTime.Parse(v, tzid) is { } r) e.RDates.Add(r);
                    break;
                case "RECURRENCE-ID": e.RecurrenceId = IcsTime.Parse(line.Value, tzid); break;
                case "STATUS": e.Cancelled = line.Value.Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase); break;
                case "TRANSP": e.Transparent = line.Value.Trim().Equals("TRANSPARENT", StringComparison.OrdinalIgnoreCase); break;
                case "X-MICROSOFT-CDO-BUSYSTATUS": busyStatus = line.Value.Trim(); break;
                case "CLASS":
                    var c = line.Value.Trim();
                    e.Private = c.Equals("PRIVATE", StringComparison.OrdinalIgnoreCase) || c.Equals("CONFIDENTIAL", StringComparison.OrdinalIgnoreCase);
                    break;
            }
        }
        if (!hasStart) return null;
        if (busyStatus?.Equals("FREE", StringComparison.OrdinalIgnoreCase) == true) e.Transparent = true;
        return e;
    }
}
