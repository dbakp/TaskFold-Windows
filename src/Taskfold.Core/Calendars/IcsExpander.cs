namespace Taskfold.Core;

/// <summary>
/// Expands the events of a parsed calendar into the occurrences that overlap a window: recurrence rules (daily, weekly,
/// monthly, yearly with INTERVAL, COUNT, UNTIL, BYDAY, BYMONTHDAY, BYMONTH, BYSETPOS), EXDATE, RDATE, RECURRENCE-ID overrides,
/// cancelled events and TRANSP. Recurring events keep their wall clock across a daylight-saving change.
/// </summary>
public static class IcsExpander
{
    /// <summary>The most periods one rule may walk through; a safety stop for a feed that never ends.</summary>
    const int MaxPeriods = 200_000;

    /// <summary>The occurrences of <paramref name="calendar"/> that overlap [from, to), ordered by start then id.</summary>
    /// <param name="calendar">The parsed feed.</param>
    /// <param name="calendarId">Stable id of the subscription (part of every event id).</param>
    /// <param name="calendarName">Name shown as the event's calendar.</param>
    /// <param name="color">Calendar colour ("#RRGGBB") or null.</param>
    /// <param name="from">Window start.</param>
    /// <param name="to">Window end.</param>
    public static List<CalendarEvent> Expand(IcsCalendar calendar, string calendarId, string calendarName, string? color, DateTimeOffset from, DateTimeOffset to)
    {
        var zones = calendar.Zones;
        var result = new List<CalendarEvent>();
        var masters = new List<IcsEventData>();
        var overrides = new Dictionary<string, Dictionary<long, IcsEventData>>(StringComparer.Ordinal);
        var loose = new List<IcsEventData>();
        foreach (var e in calendar.Events)
        {
            if (e.RecurrenceId is { } rid && e.Uid.Length > 0)
            {
                if (!overrides.TryGetValue(e.Uid, out var map)) overrides[e.Uid] = map = new Dictionary<long, IcsEventData>();
                map[Key(rid, zones)] = e;
            }
            else if (e.Uid.Length > 0) masters.Add(e);
            else loose.Add(e);
        }
        foreach (var e in masters.Concat(loose))
        {
            overrides.TryGetValue(e.Uid, out var map);
            Occurrences(e, zones, from, to, map, (start, end) =>
            {
                if (e.Cancelled) return;
                result.Add(Make(e, calendarId, calendarName, color, start, end));
            });
        }
        // Overrides stand on their own: they can move an occurrence into the window from outside it.
        foreach (var (_, map) in overrides)
            foreach (var o in map.Values)
            {
                if (o.Cancelled) continue;
                var (start, end) = Span(o, zones, o.Start);
                if (start < to && end > from) result.Add(Make(o, calendarId, calendarName, color, start, end));
            }
        return result.GroupBy(e => e.Id).Select(g => g.First()).OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
    }

    static CalendarEvent Make(IcsEventData e, string calendarId, string calendarName, string? color, DateTimeOffset start, DateTimeOffset end)
    {
        var allDay = e.Start.IsDate;
        // RFC 5545 says an event is OPAQUE unless it says otherwise. An all-day event that says nothing is treated as free, as Apple's
        // Calendar creates them: a birthday or a holiday must not fill the whole working day.
        var busy = e.Transparent is { } transparent ? !transparent : !allDay;
        return new CalendarEvent($"{calendarId}:{(e.Uid.Length == 0 ? e.Summary : e.Uid)}:{start.ToUnixTimeSeconds()}", calendarId, calendarName, e.Summary, start, end, allDay, color, busy, e.Private, e.Cancelled);
    }

    /// <summary>The instant of a feed time (an all-day date is local midnight in the floating zone).</summary>
    public static DateTimeOffset Instant(IcsTime t, IcsZoneResolver zones)
    {
        if (t.Time is not { } time) return PlannerClock.StartOfDay(t.Date, zones.Floating);
        var zone = t.Utc ? TimeZoneInfo.Utc : zones.Resolve(t.TzId);
        return PlannerClock.WallPreserving(t.Date, time.Hour, time.Minute, zone).AddSeconds(time.Second);
    }

    static long Key(IcsTime t, IcsZoneResolver zones) => Instant(t, zones).ToUnixTimeSeconds();

    /// <summary>Start and end of the event whose first occurrence is <paramref name="start"/> (all-day: whole days).</summary>
    static (DateTimeOffset Start, DateTimeOffset End) Span(IcsEventData e, IcsZoneResolver zones, IcsTime start)
    {
        var s = Instant(start, zones);
        if (e.Start.IsDate)
        {
            var days = 1;
            if (e.End is { IsDate: true } end) days = Math.Max(1, end.Date.DayNumber - e.Start.Date.DayNumber);
            else if (e.Duration is { } d) days = Math.Max(1, (int)Math.Ceiling(d.TotalDays));
            var last = start.Date.AddDays(days);
            return (s, PlannerClock.StartOfDay(last, zones.Floating));
        }
        var length = Length(e, zones);
        return (s, s + length);
    }

    static TimeSpan Length(IcsEventData e, IcsZoneResolver zones)
    {
        if (e.End is { } end) { var span = Instant(end, zones) - Instant(e.Start, zones); return span < TimeSpan.Zero ? TimeSpan.Zero : span; }
        return e.Duration is { } d && d > TimeSpan.Zero ? d : TimeSpan.Zero;
    }

    static void Occurrences(IcsEventData e, IcsZoneResolver zones, DateTimeOffset from, DateTimeOffset to, Dictionary<long, IcsEventData>? overrides, Action<DateTimeOffset, DateTimeOffset> emit)
    {
        var excluded = new HashSet<long>(e.ExDates.Where(x => !x.IsDate || e.Start.IsDate).Select(x => Key(x, zones)));
        var excludedDays = new HashSet<DateOnly>(e.ExDates.Where(x => x.IsDate && !e.Start.IsDate).Select(x => x.Date));
        bool Skipped(IcsTime occurrence, DateTimeOffset start)
        {
            if (excluded.Contains(start.ToUnixTimeSeconds()) || excludedDays.Contains(occurrence.Date)) return true;
            return overrides?.ContainsKey(start.ToUnixTimeSeconds()) == true;
        }
        void Consider(IcsTime occurrence)
        {
            var (start, end) = Span(e, zones, occurrence);
            if (start >= to || end <= from) return;
            if (Skipped(occurrence, start)) return;
            emit(start, end);
        }

        if (e.Rule is not { Frequency: not IcsFrequency.None } rule)
        {
            Consider(e.Start);
            foreach (var r in e.RDates) Consider(r);
            return;
        }

        var startTime = e.Start.Time;
        var longest = e.Start.IsDate ? TimeSpan.FromDays(Math.Max(1, e.End is { } en ? en.Date.DayNumber - e.Start.Date.DayNumber : 1)) : Length(e, zones);
        var windowStart = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zones.Floating).DateTime).AddDays(-(int)Math.Ceiling(longest.TotalDays) - 2);
        var windowEnd = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, zones.Floating).DateTime).AddDays(2);
        var untilInstant = rule.Until is { } until ? UntilInstant(until, e, zones) : (DateTimeOffset?)null;
        var count = 0;
        foreach (var date in RuleDates(rule, e.Start.Date, windowStart, windowEnd))
        {
            var occurrence = new IcsTime(date, startTime, e.Start.Utc, e.Start.TzId);
            if (untilInstant is { } stop && Instant(occurrence, zones) > stop) break;
            count++;
            Consider(occurrence);
            if (rule.Count is { } limit && count >= limit) break;
        }
        foreach (var r in e.RDates) Consider(r);
    }

    static DateTimeOffset UntilInstant(IcsTime until, IcsEventData e, IcsZoneResolver zones)
    {
        if (until.IsDate)
        {
            // A date-only UNTIL includes that whole day.
            var zone = e.Start.IsDate ? zones.Floating : e.Start.Utc ? TimeZoneInfo.Utc : zones.Resolve(e.Start.TzId);
            return PlannerClock.StartOfDay(until.Date.AddDays(1), zone).AddSeconds(-1);
        }
        return Instant(until, zones);
    }

    // ---- Rule dates ----

    /// <summary>The dates of a rule in order, starting with the period that can matter for the window (all periods when COUNT counts from the start).</summary>
    static IEnumerable<DateOnly> RuleDates(IcsRule rule, DateOnly start, DateOnly windowStart, DateOnly windowEnd)
    {
        var interval = Math.Max(1, rule.Interval);
        var first = 0;
        if (rule.Count is null)
        {
            first = rule.Frequency switch
            {
                IcsFrequency.Daily => (windowStart.DayNumber - start.DayNumber) / interval - 1,
                IcsFrequency.Weekly => (WeekStart(windowStart, rule.WeekStart).DayNumber - WeekStart(start, rule.WeekStart).DayNumber) / 7 / interval - 1,
                IcsFrequency.Monthly => ((windowStart.Year - start.Year) * 12 + windowStart.Month - start.Month) / interval - 1,
                IcsFrequency.Yearly => (windowStart.Year - start.Year) / interval - 1,
                _ => 0,
            };
            first = Math.Max(0, first);
        }
        for (var p = first; p < first + MaxPeriods; p++)
        {
            DateOnly periodStart;
            List<DateOnly> dates;
            try
            {
                switch (rule.Frequency)
                {
                    case IcsFrequency.Daily:
                        periodStart = start.AddDays(checked(p * interval));
                        dates = Daily(rule, periodStart);
                        break;
                    case IcsFrequency.Weekly:
                        periodStart = WeekStart(start, rule.WeekStart).AddDays(checked(7 * p * interval));
                        dates = Weekly(rule, start, periodStart);
                        break;
                    case IcsFrequency.Monthly:
                        periodStart = new DateOnly(start.Year, start.Month, 1).AddMonths(checked(p * interval));
                        dates = Monthly(rule, start, periodStart.Year, periodStart.Month);
                        break;
                    default:
                        periodStart = new DateOnly(start.Year + checked(p * interval), 1, 1);
                        dates = Yearly(rule, start, periodStart.Year);
                        break;
                }
            }
            catch (Exception e) when (e is ArgumentOutOfRangeException or OverflowException) { yield break; }
            if (periodStart > windowEnd) yield break;
            if (rule.BySetPos.Count > 0 && rule.Frequency != IcsFrequency.Daily) dates = SetPos(dates, rule.BySetPos);
            foreach (var d in dates)
                if (d >= start) yield return d;
        }
    }

    static DateOnly WeekStart(DateOnly day, DayOfWeek first) => day.AddDays(-(((int)day.DayOfWeek - (int)first + 7) % 7));

    static List<DateOnly> SetPos(List<DateOnly> dates, List<int> positions)
    {
        var sorted = dates.Distinct().OrderBy(d => d).ToList();
        var picked = new List<DateOnly>();
        foreach (var pos in positions)
        {
            var index = pos > 0 ? pos - 1 : sorted.Count + pos;
            if (index >= 0 && index < sorted.Count) picked.Add(sorted[index]);
        }
        return picked.Distinct().OrderBy(d => d).ToList();
    }

    static bool MonthOk(IcsRule r, DateOnly d) => r.ByMonth.Count == 0 || r.ByMonth.Contains(d.Month);

    static bool MonthDayOk(IcsRule r, DateOnly d)
    {
        if (r.ByMonthDay.Count == 0) return true;
        var length = DateTime.DaysInMonth(d.Year, d.Month);
        return r.ByMonthDay.Any(m => (m > 0 ? m : length + m + 1) == d.Day);
    }

    static bool WeekdayOk(IcsRule r, DateOnly d) => r.ByDay.Count == 0 || r.ByDay.Any(w => w.Day == d.DayOfWeek);

    static List<DateOnly> Daily(IcsRule r, DateOnly day)
        => MonthOk(r, day) && MonthDayOk(r, day) && WeekdayOk(r, day) ? [day] : [];

    static List<DateOnly> Weekly(IcsRule r, DateOnly start, DateOnly weekStart)
    {
        var list = new List<DateOnly>();
        for (var i = 0; i < 7; i++)
        {
            var d = weekStart.AddDays(i);
            var weekday = r.ByDay.Count == 0 ? d.DayOfWeek == start.DayOfWeek : r.ByDay.Any(w => w.Day == d.DayOfWeek);
            if (weekday && MonthOk(r, d) && MonthDayOk(r, d)) list.Add(d);
        }
        return list;
    }

    static List<DateOnly> Monthly(IcsRule r, DateOnly start, int year, int month, bool defaultDay = true)
    {
        var length = DateTime.DaysInMonth(year, month);
        var list = new List<DateOnly>();
        if (r.ByMonth.Count > 0 && !r.ByMonth.Contains(month)) return list;
        if (r.ByMonthDay.Count > 0)
        {
            foreach (var m in r.ByMonthDay)
            {
                var day = m > 0 ? m : length + m + 1;
                if (day < 1 || day > length) continue;
                var d = new DateOnly(year, month, day);
                if (r.ByDay.Count == 0 || r.ByDay.Any(w => w.Day == d.DayOfWeek)) list.Add(d);
            }
        }
        else if (r.ByDay.Count > 0)
        {
            foreach (var w in r.ByDay) list.AddRange(WeekdaysIn(year, month, w));
        }
        else if (defaultDay && start.Day <= length) list.Add(new DateOnly(year, month, start.Day));
        return list.Distinct().OrderBy(d => d).ToList();
    }

    /// <summary>Every such weekday of the month, or just the nth one (negative: from the end).</summary>
    static IEnumerable<DateOnly> WeekdaysIn(int year, int month, IcsWeekday w)
    {
        var length = DateTime.DaysInMonth(year, month);
        var all = new List<DateOnly>();
        for (var day = 1; day <= length; day++)
        {
            var d = new DateOnly(year, month, day);
            if (d.DayOfWeek == w.Day) all.Add(d);
        }
        if (w.Ordinal == 0) return all;
        var index = w.Ordinal > 0 ? w.Ordinal - 1 : all.Count + w.Ordinal;
        return index >= 0 && index < all.Count ? [all[index]] : [];
    }

    static List<DateOnly> Yearly(IcsRule r, DateOnly start, int year)
    {
        var list = new List<DateOnly>();
        if (r.ByMonth.Count == 0 && r.ByMonthDay.Count == 0 && r.ByDay.Count > 0)
        {
            // "The 20th Monday of the year" / every Monday of the year.
            foreach (var w in r.ByDay)
            {
                var all = new List<DateOnly>();
                for (var d = new DateOnly(year, 1, 1); d.Year == year; d = d.AddDays(1)) if (d.DayOfWeek == w.Day) all.Add(d);
                if (w.Ordinal == 0) list.AddRange(all);
                else { var i = w.Ordinal > 0 ? w.Ordinal - 1 : all.Count + w.Ordinal; if (i >= 0 && i < all.Count) list.Add(all[i]); }
            }
            return list.Distinct().OrderBy(d => d).ToList();
        }
        var months = r.ByMonth.Count > 0 ? r.ByMonth : [start.Month];
        foreach (var m in months)
        {
            // Without BYMONTH the month and day of DTSTART stand, so the default day applies only then (or when nothing narrows the day).
            list.AddRange(Monthly(r, start, year, m, defaultDay: r.ByMonthDay.Count == 0 && r.ByDay.Count == 0));
        }
        return list.Distinct().OrderBy(d => d).ToList();
    }
}
