using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>
/// Proleptic Gregorian civil dates. UTC seconds are an arithmetic representation, never the reminder's actual
/// fire instant. No locale cutover or skipped zone day may change weekday/interval/count semantics.
/// </summary>
public readonly record struct ReminderCivilDay(int Year, int Month, int Day) : IComparable<ReminderCivilDay>
{
    /// <summary>Days in a month of the proleptic Gregorian calendar.</summary>
    public static int MonthLength(int year, int month)
    {
        if (month == 2) return year % 4 == 0 && (year % 100 != 0 || year % 400 == 0) ? 29 : 28;
        return month is 4 or 6 or 9 or 11 ? 30 : 31;
    }

    /// <summary>Strict <c>yyyy-MM-dd</c> parse (ASCII digits, real day, years 1..9999); null otherwise.</summary>
    public static ReminderCivilDay? Parse(string? key)
    {
        if (key is null || key.Length != 10 || key[4] != '-' || key[7] != '-') return null;
        for (var i = 0; i < 10; i++) if (i != 4 && i != 7 && key[i] is < '0' or > '9') return null;
        var y = int.Parse(key.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture);
        var m = int.Parse(key.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture);
        var d = int.Parse(key.AsSpan(8, 2), NumberStyles.None, CultureInfo.InvariantCulture);
        return Make(y, m, d);
    }

    /// <summary>A day from components, or null when it is not a real day in years 1..9999.</summary>
    public static ReminderCivilDay? Make(int year, int month, int day)
    {
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > MonthLength(year, month)) return null;
        return new ReminderCivilDay(year, month, day);
    }

    /// <summary>A day from a <see cref="DateOnly"/>.</summary>
    public static ReminderCivilDay From(DateOnly d) => new(d.Year, d.Month, d.Day);

    /// <summary>The day as a <see cref="DateOnly"/>.</summary>
    public DateOnly ToDateOnly() => new(Year, Month, Day);

    /// <summary><c>yyyy-MM-dd</c>.</summary>
    public string Key => string.Create(CultureInfo.InvariantCulture, $"{Year:0000}-{Month:00}-{Day:00}");

    /// <summary>Days since 1970-01-01.</summary>
    public int Serial
    {
        get
        {
            var y = Year - (Month <= 2 ? 1 : 0);
            var era = y / 400;
            var yo = y - era * 400;
            var m = Month + (Month > 2 ? -3 : 9);
            return era * 146097 + yo * 365 + yo / 4 - yo / 100 + (153 * m + 2) / 5 + Day - 1 - 719468;
        }
    }

    /// <summary>The day for a serial (days since 1970-01-01), or null outside years 1..9999.</summary>
    public static ReminderCivilDay? FromSerial(long serial)
    {
        var z = serial + 719468;
        if (z < 306 || z > 3652364) return null;
        var era = z / 146097;
        var doe = z - era * 146097;
        var yo = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
        var y = yo + era * 400;
        var doy = doe - (yo * 365 + yo / 4 - yo / 100);
        var mp = (5 * doy + 2) / 153;
        var d = doy - (153 * mp + 2) / 5 + 1;
        var m = mp + (mp < 10 ? 3 : -9);
        var yr = y + (m <= 2 ? 1 : 0);
        if (yr is < 1 or > 9999) return null;
        return new ReminderCivilDay((int)yr, (int)m, (int)d);
    }

    /// <summary>Weekday, Sunday = 0.</summary>
    public int Weekday => ((Serial + 4) % 7 + 7) % 7;

    /// <summary>This day plus <paramref name="days"/>, or null outside the supported years.</summary>
    public ReminderCivilDay? Adding(int days) => FromSerial((long)Serial + days);

    /// <inheritdoc />
    public int CompareTo(ReminderCivilDay other) => Serial.CompareTo(other.Serial);
    /// <summary>Ordering by day.</summary>
    public static bool operator <(ReminderCivilDay a, ReminderCivilDay b) => a.Serial < b.Serial;
    /// <summary>Ordering by day.</summary>
    public static bool operator >(ReminderCivilDay a, ReminderCivilDay b) => a.Serial > b.Serial;
    /// <summary>Ordering by day.</summary>
    public static bool operator <=(ReminderCivilDay a, ReminderCivilDay b) => a.Serial <= b.Serial;
    /// <summary>Ordering by day.</summary>
    public static bool operator >=(ReminderCivilDay a, ReminderCivilDay b) => a.Serial >= b.Serial;

    static ReminderCivilDay Max(ReminderCivilDay a, ReminderCivilDay b) => a >= b ? a : b;

    /// <summary>The date inside (year, month) for the rule's day number or "nth weekday" setting.</summary>
    public static ReminderCivilDay? MonthDay(int year, int month, JsonObject rule, int fallback)
    {
        if (year is < 1 or > 9999 || month is < 1 or > 12) return null;
        var length = MonthLength(year, month);
        var day = Math.Min(rule.IsNull("dayOfMonth") ? fallback : Row.IntegerOf(rule["dayOfMonth"]), length);
        if (Recurrence.Number(rule["weekdayOrdinal"], -1, 5) is { } ordinal && Recurrence.Number(rule["weekday"], 0, 6) is { } weekday)
        {
            var edge = new ReminderCivilDay(year, month, ordinal == -1 ? length : 1);
            day = ordinal == -1 ? length - (edge.Weekday - weekday + 7) % 7 : 1 + (weekday - edge.Weekday + 7) % 7 + (ordinal - 1) * 7;
        }
        if (day < 1 || day > length) return null;
        return new ReminderCivilDay(year, month, day);
    }

    /// <summary>The month <paramref name="n"/> months away, resolved with the rule.</summary>
    public ReminderCivilDay? MonthOffset(int n, JsonObject rule)
    {
        var index = (long)(Year - 1) * 12 + Month - 1 + n;
        if (index < 0 || index >= 9999L * 12) return null;
        return MonthDay((int)(index / 12 + 1), (int)(index % 12 + 1), rule, Day);
    }

    /// <summary>Candidate days of the month <paramref name="offset"/> months away (a monthly date set yields several).</summary>
    public List<ReminderCivilDay> MonthOptions(int offset, JsonObject rule)
    {
        if (rule.IsNull("daysOfMonth")) return MonthOffset(offset, rule) is { } one ? [one] : [];
        var index = (long)(Year - 1) * 12 + Month - 1 + offset;
        if (index < 0 || index >= 9999L * 12) return [];
        var year = (int)(index / 12 + 1);
        var month = (int)(index % 12 + 1);
        var length = MonthLength(year, month);
        var selected = Row.ListOf(rule["daysOfMonth"]).Select(n => Math.Min(Row.IntegerOf(n), length)).Distinct().OrderBy(n => n);
        var result = new List<ReminderCivilDay>();
        foreach (var d in selected) if (Make(year, month, d) is { } day) result.Add(day);
        return result;
    }

    /// <summary>The first occurrence strictly after <paramref name="after"/> (and after this anchor), or null past the end.</summary>
    public ReminderCivilDay? Next(JsonObject rule, ReminderCivilDay after)
    {
        var threshold = Max(this, after);
        var n = rule.IsNull("interval") ? 1 : Row.IntegerOf(rule["interval"]);
        if (n <= 0) return null;
        var selected = Row.ListOf(rule["daysOfWeek"]).Select(Row.IntegerOf).Distinct().OrderBy(d => d).ToList();
        ReminderCivilDay? result = null;
        switch (rule.StrOr("type"))
        {
            case "daily": case "custom":
                result = Adding(((threshold.Serial - Serial) / n + 1) * n);
                break;
            case "weekly":
                if (selected.Count == 0)
                {
                    var span = 7 * n;
                    result = Adding(((threshold.Serial - Serial) / span + 1) * span);
                }
                else
                {
                    var week = Serial - Weekday;
                    var span = 7 * n;
                    var cycle = (threshold.Serial - week) / span;
                    for (var offset = cycle; offset <= cycle + 1; offset++)
                    {
                        foreach (var d in selected)
                            if (FromSerial((long)week + (long)offset * span + d) is { } value && value > threshold) { result = value; break; }
                        if (result is not null) break;
                    }
                }
                break;
            case "monthly":
            {
                var elapsed = (threshold.Year - Year) * 12 + threshold.Month - Month;
                var first = Math.Max(rule.IsNull("daysOfMonth") ? 1 : 0, elapsed / n);
                for (var offset = first; offset <= first + 400; offset++)
                {
                    var hit = MonthOptions(offset * n, rule).FirstOrDefault(d => d > threshold);
                    if (hit != default) { result = hit; break; }
                    if ((long)(Year - 1) * 12 + Month - 1 + (long)offset * n >= 9999L * 12) break;
                }
                break;
            }
            case "yearly":
            {
                var first = Math.Max(1, (threshold.Year - Year) / n);
                for (var offset = first; offset <= first + 1; offset++)
                    if (MonthDay(Year + offset * n, Row.IntegerOf(rule["monthOfYear"]), rule, Day) is { } value && value > threshold) { result = value; break; }
                break;
            }
        }
        if (Parse(rule.StrOr("endDate")) is { } end && result is { } r && r > end) return null;
        return result;
    }

    /// <summary>The first occurrence on or after this day for the rule, or null when none exists before its end date.</summary>
    public ReminderCivilDay? First(JsonObject rule)
    {
        var self = this;
        ReminderCivilDay? result = this;
        var selected = Row.ListOf(rule["daysOfWeek"]).Select(Row.IntegerOf).ToList();
        var weekday = Weekday;
        if (selected.Count > 0) result = Adding(selected.Select(d => (d - weekday + 7) % 7).Min());
        else if (rule.StrOr("type") == "monthly")
        {
            result = null;
            for (var offset = 0; offset <= 400; offset++)
            {
                var hit = MonthOptions(offset, rule).FirstOrDefault(d => d >= self);
                if (hit != default) { result = hit; break; }
            }
        }
        else if (rule.StrOr("type") == "yearly")
        {
            result = MonthDay(Year, Row.IntegerOf(rule["monthOfYear"]), rule, Day);
            if (result is { } v && v < self) result = MonthDay(Year + 1, Row.IntegerOf(rule["monthOfYear"]), rule, Day);
        }
        if (Parse(rule.StrOr("endDate")) is { } end && result is { } r && r > end) return null;
        return result;
    }

    /// <summary>The civil day an instant falls on in a zone (null past year 9999; year 1 for anything earlier).</summary>
    public static ReminderCivilDay? Current(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var wall = ReminderClock.Seconds(instant) + ReminderClock.OffsetSeconds(zone, instant);
        if (!double.IsFinite(wall) || wall >= 253402300800d) return null;
        if (wall < -62135596800d) return Parse("0001-01-01");
        return FromSerial((long)Math.Floor(wall / 86400d));
    }
}

/// <summary>
/// Version 2 is an independent Gregorian wall-clock schedule in its source zone. Finite limits count actual
/// calendar occurrences from the original anchor. Unlimited rules jump to the current period. Missing civil
/// days never drift weekday anchors.
/// </summary>
public sealed class ReminderCalendarSchedule : IEquatable<ReminderCalendarSchedule>
{
    static readonly Regex ClockFormat = new(@"^([01][0-9]|2[0-3]):[0-5][0-9]$", RegexOptions.CultureInvariant);

    /// <summary>First occurrence day, <c>yyyy-MM-dd</c>.</summary>
    public string StartDay { get; }
    /// <summary>Wall clock <c>HH:mm</c> in <see cref="TimeZoneId"/>.</summary>
    public string Time { get; }
    /// <summary>Source IANA zone id.</summary>
    public string TimeZoneId { get; }
    /// <summary>The repeat rule (a <c>recurrence_pattern</c> object).</summary>
    public JsonObject Rule { get; }
    /// <summary>The resolved source zone.</summary>
    public TimeZoneInfo Zone { get; }

    ReminderCalendarSchedule(string startDay, string time, string zoneId, JsonObject rule, TimeZoneInfo zone)
    { StartDay = startDay; Time = time; TimeZoneId = zoneId; Rule = rule; Zone = zone; }

    /// <summary>Validates a row's schedule fields; null when anything is malformed.</summary>
    public static ReminderCalendarSchedule? FromRaw(JsonObject raw)
    {
        if (raw.Str("start_day") is not { } start || ReminderCivilDay.Parse(start) is not { } day) return null;
        if (raw.Str("time") is not { } time || !ClockFormat.IsMatch(time)) return null;
        if (raw.Str("time_zone") is not { } zoneId || Civil.Zone(zoneId) is not { } zone) return null;
        if (zoneId.StartsWith("GMT+", StringComparison.Ordinal) || zoneId.StartsWith("GMT-", StringComparison.Ordinal)) return null;
        if (raw.Obj("recurrence") is not { } fields) return null;
        var rule = fields.Clone();
        if (!Recurrence.Valid(rule) || Row.FlagOf(rule["fromCompletion"])) return null;
        if (!(rule.IsNull("count") || Recurrence.Number(rule["count"], 1, 999) is not null)) return null;
        if (!(rule.StrOr("endDate").Length == 0 || ReminderCivilDay.Parse(rule.StrOr("endDate")) is not null)) return null;
        var type = rule.StrOr("type");
        if (!rule.IsNull("daysOfWeek") && type != "weekly") return null;
        if (!rule.IsNull("dayOfMonth") && type is not ("monthly" or "yearly")) return null;
        if (!rule.IsNull("monthOfYear") && type != "yearly") return null;
        if (!rule.IsNull("weekday") && rule.IsNull("weekdayOrdinal")) return null;
        if (type is "monthly" or "yearly" && rule.IsNull("dayOfMonth") && rule.IsNull("weekdayOrdinal") && rule.IsNull("daysOfMonth")) return null;
        if (type == "yearly" && rule.IsNull("monthOfYear")) return null;
        var schedule = new ReminderCalendarSchedule(start, time, zoneId, rule, zone);
        if (day.First(rule) != day || schedule.InstantOn(day) is null) return null;
        return schedule;
    }

    /// <summary>The first occurrence (the anchor day's clock).</summary>
    public DateTimeOffset First => InstantOn(ReminderCivilDay.Parse(StartDay)!.Value)!.Value;

    /// <summary>
    /// The instant of this clock on a civil day: the earliest exact match at the first autumn fold; inside a spring gap the
    /// next valid minute, never into another civil day. Null when the day has no such minute in the zone.
    /// </summary>
    public DateTimeOffset? InstantOn(ReminderCivilDay day)
        => WallInstant(day, int.Parse(Time.AsSpan(0, 2), CultureInfo.InvariantCulture), int.Parse(Time.AsSpan(3, 2), CultureInfo.InvariantCulture), Zone);

    /// <summary>The wall-clock minute on a civil day in a zone, resolved from the zone's actual offsets (see <see cref="InstantOn"/>).</summary>
    public static DateTimeOffset? WallInstant(ReminderCivilDay day, int hour, int minute, TimeZoneInfo zone)
    {
        var wall = (long)day.Serial * 86400 + hour * 3600L + minute * 60L;
        var offsets = new HashSet<int>();
        for (var h = -36; h <= 36; h += 6)
        {
            var sample = ReminderClock.FromUnix(Math.Clamp(wall + h * 3600L, ReminderClock.MinUnixSeconds, ReminderClock.MaxUnixSeconds))!.Value;
            offsets.Add(ReminderClock.OffsetSeconds(zone, sample));
        }
        for (var shift = 0; shift < 1440; shift++)
        {
            var requested = wall + shift * 60L;
            if (FloorDiv(requested, 86400) != day.Serial) return null;
            DateTimeOffset? best = null;
            foreach (var offset in offsets)
            {
                if (ReminderClock.FromUnix(requested - offset) is not { } value) continue;
                if (ReminderClock.OffsetSeconds(zone, value) != offset) continue;
                if (best is null || value < best) best = value;
            }
            if (best is { } found) return found;
        }
        return null;
    }

    static long FloorDiv(long a, long b) => a / b - (a % b != 0 && (a < 0) != (b < 0) ? 1 : 0);

    /// <summary>Up to <paramref name="limit"/> (max 60) occurrence instants strictly after <paramref name="now"/>.</summary>
    public List<DateTimeOffset> Dates(DateTimeOffset now, int limit = 60)
    {
        var result = new List<DateTimeOffset>();
        if (limit <= 0 || ReminderCivilDay.Current(now, Zone) is not { } today) return result;
        var anchor = ReminderCivilDay.Parse(StartDay)!.Value;
        var cap = Math.Min(limit, 60);
        var day = anchor;
        if (Recurrence.Number(Rule["count"], 1, 999) is { } count)
        {
            var consumed = 0;
            while (consumed < count)
            {
                if (InstantOn(day) is { } date)
                {
                    consumed++;
                    if (date > now) { result.Add(date); if (result.Count == cap) break; }
                }
                if (anchor.Next(Rule, day) is not { } next) break;
                day = next;
            }
        }
        else
        {
            if (First > now) result.Add(First);
            var threshold = anchor;
            var back = today.Adding(-1) ?? today;
            if (back > threshold) threshold = back;
            while (result.Count < cap)
            {
                if (anchor.Next(Rule, threshold) is not { } next) break;
                if (InstantOn(next) is { } date && date > now) result.Add(date);
                threshold = next;
            }
        }
        return result;
    }

    /// <summary>True when the instant is exactly one of this schedule's occurrences.</summary>
    public bool Contains(DateTimeOffset date)
        => Dates(date.AddTicks(-TimeSpan.TicksPerMillisecond), 1).FirstOrDefault() is var first && first != default && first.UtcTicks == date.UtcTicks;

    /// <summary>Canonical identity fields (UTF-8 length framed by callers). Known extension fields never change them.</summary>
    public List<string> SemanticFields
    {
        get
        {
            var interval = Row.IntegerOf(Rule["interval"]);
            string Int(string key) => Rule.IsNull(key) ? "" : Row.IntegerOf(Rule[key]).ToString(CultureInfo.InvariantCulture);
            var fields = new List<string>
            {
                StartDay, Time, TimeZoneId, Rule.StrOr("type"), (interval == 0 ? 1 : interval).ToString(CultureInfo.InvariantCulture),
                string.Join(",", Row.ListOf(Rule["daysOfWeek"]).Select(Row.IntegerOf).Distinct().OrderBy(n => n).Select(n => n.ToString(CultureInfo.InvariantCulture))),
                string.Join(",", new[] { "dayOfMonth", "monthOfYear", "weekday", "weekdayOrdinal", "count" }.Select(Int)),
                Rule.StrOr("endDate"),
            };
            // Keep existing signatures byte-for-byte for unchanged schedules.
            if (!Rule.IsNull("daysOfMonth"))
            {
                fields.Add("monthly-dates");
                fields.Add(string.Join(",", Row.ListOf(Rule["daysOfMonth"]).Select(Row.IntegerOf).OrderBy(n => n).Select(n => n.ToString(CultureInfo.InvariantCulture))));
            }
            return fields;
        }
    }

    /// <summary>Calendar limits are totals from the original anchor, not remaining task cycles.</summary>
    public string Summary
    {
        get
        {
            var pattern = Rule.Clone();
            pattern["count"] = null;
            var text = Recurrence.Summary(pattern);
            return Recurrence.Number(Rule["count"], 1, 999) is { } count ? text + " · " + count + " occurrences total" : text;
        }
    }

    /// <summary>The rule as a phrase the quick-entry recurrence parser reads back ("every 2 weeks on monday and friday for 5 occurrences").</summary>
    public string Expression
    {
        get
        {
            var interval = Row.IntegerOf(Rule["interval"]);
            var n = interval == 0 ? 1 : interval;
            var unit = Rule.StrOr("type") switch { "daily" => "day", "custom" => "day", "weekly" => "week", "monthly" => "month", "yearly" => "year", _ => "day" };
            var value = "every " + (n == 1 ? unit : $"{n} {unit}s");
            var days = Row.ListOf(Rule["daysOfWeek"]).Select(Row.IntegerOf).Distinct().OrderBy(d => d).ToList();
            if (unit == "week" && days.Count > 0) value += " on " + string.Join(" and ", days.Select(d => Recurrence.Weekdays[d]));
            if (unit == "month" && Recurrence.Number(Rule["weekdayOrdinal"], -1, 5) is { } ordinal && Recurrence.Number(Rule["weekday"], 0, 6) is { } weekday)
                value += " on " + Recurrence.Ordinals.GetValueOrDefault(ordinal, "") + " " + Recurrence.Weekdays[weekday];
            else if (unit == "month" && !Rule.IsNull("daysOfMonth"))
                value += " on " + string.Join(" and ", Row.ListOf(Rule["daysOfMonth"]).Select(Row.IntegerOf).OrderBy(d => d));
            else if (unit == "month") value += " on " + Row.IntegerOf(Rule["dayOfMonth"]);
            else if (unit == "year") value += " on " + QuickNaturalDateText.Months[Row.IntegerOf(Rule["monthOfYear"]) - 1] + " " + Row.IntegerOf(Rule["dayOfMonth"]);
            if (Rule.StrOr("endDate").Length > 0) value += " until " + Rule.StrOr("endDate");
            if (Recurrence.Number(Rule["count"], 1, 999) is { } count) value += " for " + count + " occurrences";
            return value;
        }
    }

    /// <summary>Builds a schedule from a repeat phrase ("every saturday") with the default date preferences.</summary>
    public static ReminderCalendarSchedule? Make(string phrase, string time, string start, string zone)
        => Make(phrase, time, start, zone, new DatePhrasePreferences());

    /// <summary>Builds a schedule from a repeat phrase; <paramref name="datePreferences"/> null means no preferences.</summary>
    public static ReminderCalendarSchedule? Make(string phrase, string time, string start, string zone, DatePhrasePreferences? datePreferences)
    {
        if (ReminderCivilDay.Parse(start) is not { } anchor) return null;
        var now = anchor.ToDateOnly();
        if (QuickRecurrenceText.Parse(phrase, now, datePreferences, false) is not { } parsed || Row.FlagOf(parsed.Rule["fromCompletion"])) return null;
        var rule = parsed.Rule.Clone();
        var day = ReminderCivilDay.Parse(parsed.Start) ?? anchor;
        var type = rule.StrOr("type");
        if (type is "monthly" or "yearly" && rule.IsNull("dayOfMonth") && rule.IsNull("weekdayOrdinal") && rule.IsNull("daysOfMonth")) rule["dayOfMonth"] = Row.Num(day.Day);
        if (type == "yearly" && rule.IsNull("monthOfYear")) rule["monthOfYear"] = Row.Num(day.Month);
        if (day.First(rule) is not { } first) return null;
        return FromRaw(new JsonObject { ["start_day"] = first.Key, ["time"] = time, ["time_zone"] = zone, ["recurrence"] = rule });
    }

    /// <summary>The row fields this schedule owns.</summary>
    public JsonObject Raw => new() { ["start_day"] = StartDay, ["time"] = Time, ["time_zone"] = TimeZoneId, ["recurrence"] = Rule.Clone() };

    /// <inheritdoc />
    public bool Equals(ReminderCalendarSchedule? other)
        => other is not null && StartDay == other.StartDay && Time == other.Time && TimeZoneId == other.TimeZoneId && Row.Eq(Rule, other.Rule);
    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as ReminderCalendarSchedule);
    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(StartDay, Time, TimeZoneId);
}
