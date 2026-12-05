using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The recurrence rule engine, ported from the Swift <c>Recurrence</c> enum. Rules are the stored
/// <c>recurrence_pattern</c> jsonb object. Dates are Gregorian civil days; fixed-time series are evaluated in
/// their own time zone (see <see cref="TaskCompletion.CalendarZone"/>).
/// </summary>
public static class Recurrence
{
    /// <summary>Allowed <c>type</c> values.</summary>
    public static readonly string[] Types = ["daily", "weekly", "monthly", "yearly", "custom"];
    /// <summary>Weekday names, Sunday first (index = stored weekday number).</summary>
    public static readonly string[] Weekdays = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];
    /// <summary>Ordinal words for <c>weekdayOrdinal</c>.</summary>
    public static readonly Dictionary<int, string> Ordinals = new() { [1] = "First", [2] = "Second", [3] = "Third", [4] = "Fourth", [5] = "Fifth", [-1] = "Last" };

    /// <summary>Whole-number value of a JSON node when inside the inclusive range.</summary>
    public static int? Number(JsonNode? value, int min, int max)
    {
        var d = Row.NumberOf(value);
        if (d is not { } n || !double.IsFinite(n) || Math.Round(n) != n || n < min || n > max) return null;
        return (int)n;
    }

    static bool Present(JsonObject p, string key) => !p.IsNull(key);

    /// <summary>True when the pattern is a rule every client can evaluate.</summary>
    public static bool Valid(JsonObject p)
    {
        var type = p.StrOr("type");
        if (!Types.Contains(type) || !(p.IsNull("interval") || Number(p["interval"], 1, 10000) is not null)) return false;
        foreach (var (key, min, max) in new[] { ("dayOfMonth", 1, 31), ("monthOfYear", 1, 12), ("weekday", 0, 6), ("count", 1, int.MaxValue) })
            if (Present(p, key) && Number(p[key], min, max) is null) return false;
        if (Present(p, "weekdayOrdinal"))
        {
            if (Number(p["weekdayOrdinal"], -1, 5) is not { } ordinal || !Ordinals.ContainsKey(ordinal) || type != "monthly" || Number(p["weekday"], 0, 6) is null) return false;
        }
        if (Present(p, "daysOfWeek"))
        {
            if (p["daysOfWeek"] is not JsonArray days || days.Count > 7 || !days.All(d => Number(d, 0, 6) is not null)) return false;
        }
        if (Present(p, "daysOfMonth"))
        {
            if (type != "monthly" || Present(p, "dayOfMonth") || Present(p, "weekdayOrdinal") || Present(p, "weekday") || Present(p, "monthOfYear") || Present(p, "daysOfWeek")) return false;
            if (p["daysOfMonth"] is not JsonArray days || days.Count == 0 || days.Count > 31 || !days.All(d => Number(d, 1, 31) is not null)
                || days.Select(Row.IntegerOf).Distinct().Count() != days.Count) return false;
        }
        if (Present(p, "fromCompletion") && !(p["fromCompletion"] is JsonValue fv && fv.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) return false;
        if (p.IsNull("endDate")) return true;
        var end = p.Str("endDate");
        if (end is null) return false;
        return end.Length == 0 || (end.Length == 10 && Civil.Parse(end) is not null);
    }

    /// <summary>The date inside a month for a day number or for an "nth weekday" rule; null when it does not exist.</summary>
    public static DateOnly? MonthDate(DateOnly month, int day, int? weekday, int? ordinal)
    {
        var count = DateTime.DaysInMonth(month.Year, month.Month);
        int target;
        if (weekday is { } wd && ordinal is { } ord)
        {
            var edge = new DateOnly(month.Year, month.Month, ord == -1 ? count : 1);
            var edgeDay = Civil.Weekday(edge);
            target = ord == -1 ? count - (edgeDay - wd + 7) % 7 : 1 + (wd - edgeDay + 7) % 7 + (ord - 1) * 7;
            if (target < 1 || target > count) return null; // a fifth weekday can be absent
        }
        else target = Math.Min(day, count);
        return new DateOnly(month.Year, month.Month, target);
    }

    /// <summary>Dates a monthly rule selects in one month (clamped, deduplicated, sorted).</summary>
    public static List<DateOnly> MonthDates(DateOnly month, JsonObject rule, int fallback)
    {
        if (Present(rule, "daysOfMonth"))
        {
            return Row.ListOf(rule["daysOfMonth"]).Select(d => Number(d, 1, 31)).Where(n => n is not null)
                .Select(n => MonthDate(month, n!.Value, null, null)).Where(d => d is not null).Select(d => d!.Value).Distinct().OrderBy(d => d).ToList();
        }
        var date = MonthDate(month, Number(rule["dayOfMonth"], 1, 31) ?? fallback, Number(rule["weekday"], 0, 6), Number(rule["weekdayOrdinal"], -1, 5));
        return date is { } x ? [x] : [];
    }

    /// <summary>Predicted next occurrences assuming each completion happens on the displayed day.</summary>
    public static List<DateOnly> Preview(JsonObject task, DateOnly completion, int limit = 5)
    {
        var t = task.Clone();
        var at = completion;
        var result = new List<DateOnly>();
        var stable = Row.ObjectOf(t["recurrence_pattern"]);
        if (!Row.FlagOf(stable["fromCompletion"]) && Civil.Parse(t.StrOr("due_date")) is { } day)
        {
            var type = stable.StrOr("type");
            if ((type == "monthly" || type == "yearly") && new[] { "dayOfMonth", "daysOfMonth", "weekdayOrdinal" }.All(k => stable.IsNull(k))) stable["dayOfMonth"] = Row.Num(day.Day);
            if (type == "yearly" && stable.IsNull("monthOfYear")) stable["monthOfYear"] = Row.Num(day.Month);
        }
        t["recurrence_pattern"] = stable;
        for (var i = 0; i < Math.Min(20, Math.Max(0, limit)); i++)
        {
            if (NextDay(t, at) is not { } next) break;
            result.Add(next);
            t["due_date"] = Civil.Key(next);
            var rule = Row.ObjectOf(t["recurrence_pattern"]);
            if (Number(rule["count"], 1, int.MaxValue) is { } count) rule["count"] = Row.Num(count - 1);
            t["recurrence_pattern"] = rule;
            at = next;
        }
        return result;
    }

    static DateOnly? AfterCompletion(JsonObject p, DateOnly origin, int interval)
    {
        var type = p.StrOr("type");
        var amount = type == "weekly" ? interval * 7 : interval;
        DateOnly? w = type switch
        {
            "monthly" => Civil.AddMonths(origin, amount),
            "yearly" => Civil.AddYears(origin, amount),
            _ => Civil.AddDays(origin, amount),
        };
        if (w is not { } waited) return null;
        if (type == "weekly" && Row.ListOf(p["daysOfWeek"]).Count > 0)
        {
            var weekday = Civil.Weekday(waited);
            var delta = Row.ListOf(p["daysOfWeek"]).Select(d => Number(d, 0, 6)).Where(n => n is not null).Select(n => (n!.Value - weekday + 7) % 7).DefaultIfEmpty(0).Min();
            return Civil.AddDays(waited, delta);
        }
        if (type == "monthly" && (Present(p, "dayOfMonth") || Present(p, "weekdayOrdinal") || Present(p, "daysOfMonth")))
        {
            var month = Civil.MonthStart(waited);
            for (var offset = 0; offset <= 400; offset++)
            {
                if (Civil.AddMonths(month, offset) is not { } target || target.Year > 9999) return null;
                var hit = MonthDates(target, p, 1).Where(d => d >= waited).Select(d => (DateOnly?)d).FirstOrDefault();
                if (hit is not null) return hit;
            }
            return null;
        }
        if (type == "yearly" && (Present(p, "dayOfMonth") || Present(p, "monthOfYear")))
        {
            var year = waited.Year;
            for (var offset = 0; offset <= 1; offset++)
            {
                if (year + offset > 9999) return null;
                if (Civil.Make(year + offset, Number(p["monthOfYear"], 1, 12) ?? waited.Month, 1) is not { } month) return null;
                if (MonthDate(month, Number(p["dayOfMonth"], 1, 31) ?? waited.Day, null, null) is { } day && day >= waited) return day;
            }
            return null;
        }
        return waited;
    }

    /// <summary>The rule with the legacy <c>recurrence_end_date</c> column merged into <c>endDate</c>.</summary>
    public static JsonObject Effective(JsonObject task)
    {
        var p = Row.ObjectOf(task["recurrence_pattern"]);
        if (p.StrOr("endDate").Length == 0 && task.StrOr("recurrence_end_date").Length > 0) p["endDate"] = task["recurrence_end_date"]!.DeepClone();
        return p;
    }

    /// <summary>
    /// Next due day after completing <paramref name="task"/>. <paramref name="zone"/> is the calendar the task's
    /// series lives in (use <see cref="TaskCompletion.CalendarZone"/>); <paramref name="completion"/> is the instant of completion.
    /// </summary>
    public static DateOnly? Next(JsonObject task, TimeZoneInfo zone, DateTimeOffset? completion = null)
        => NextDay(task, completion is { } c ? Civil.Today(c, zone) : null);

    /// <summary>Core of <see cref="Next"/> working on the completion's calendar day.</summary>
    public static DateOnly? NextDay(JsonObject task, DateOnly? completionDay)
    {
        if (!task.Bool("is_recurring") || Civil.Parse(task.StrOr("due_date")) is not { } stored) return null;
        var p = Row.ObjectOf(task["recurrence_pattern"]);
        if (!Valid(p) || Row.NumberOf(p["count"]) == 1) return null;
        var interval = Number(p["interval"], 1, 10000) ?? 1;
        var fromCompletion = Row.FlagOf(p["fromCompletion"]);
        var origin = fromCompletion ? completionDay ?? stored : stored;
        var threshold = completionDay is { } cd ? (cd > origin ? cd : origin) : origin;
        DateOnly? result = null;
        if (fromCompletion) result = AfterCompletion(p, origin, interval);
        else
        {
            switch (p.StrOr("type"))
            {
                case "daily":
                case "custom":
                {
                    var days = Civil.DaysBetween(origin, threshold);
                    result = Civil.AddDays(origin, (days / interval + 1) * interval);
                    break;
                }
                case "weekly":
                {
                    var days = Row.ListOf(p["daysOfWeek"]).Select(d => Number(d, 0, 6)).Where(n => n is not null).Select(n => n!.Value).Distinct().OrderBy(n => n).ToList();
                    if (days.Count == 0)
                    {
                        var elapsed = Civil.DaysBetween(origin, threshold);
                        var span = 7 * interval;
                        result = Civil.AddDays(origin, (elapsed / span + 1) * span);
                    }
                    else
                    {
                        if (Civil.AddDays(origin, -Civil.Weekday(origin)) is not { } week) return null;
                        var elapsed = Civil.DaysBetween(week, threshold);
                        var cycle = elapsed / (7 * interval);
                        for (var offset = cycle; offset <= cycle + 1 && result is null; offset++)
                            foreach (var day in days)
                                if (Civil.AddDays(week, offset * 7 * interval + day) is { } date && date > threshold) { result = date; break; }
                    }
                    break;
                }
                case "monthly":
                {
                    var month = Civil.MonthStart(origin);
                    var elapsed = (threshold.Year - month.Year) * 12 + threshold.Month - month.Month;
                    var start = Math.Max(p.IsNull("daysOfMonth") ? 1 : 0, elapsed / interval);
                    for (var offset = start; offset <= start + 400; offset++)
                    {
                        if (Civil.AddMonths(month, offset * interval) is not { } target || target.Year > 9999) return null;
                        var hit = MonthDates(target, p, origin.Day).Where(d => d > threshold).Select(d => (DateOnly?)d).FirstOrDefault();
                        if (hit is not null) { result = hit; break; }
                    }
                    break;
                }
                case "yearly":
                {
                    var originalYear = origin.Year;
                    var elapsed = threshold.Year - originalYear;
                    var start = Math.Max(1, elapsed / interval);
                    for (var offset = start; offset <= start + 1; offset++)
                    {
                        var year = originalYear + offset * interval;
                        if (year > 9999 || Civil.Make(year, Number(p["monthOfYear"], 1, 12) ?? origin.Month, 1) is not { } month) return null;
                        if (MonthDate(month, Number(p["dayOfMonth"], 1, 31) ?? origin.Day, null, null) is { } date && date > threshold) { result = date; break; }
                    }
                    break;
                }
                default: return null;
            }
        }
        if (result is not { } r) return null;
        var end = p.StrOr("endDate").Length == 0 ? task.StrOr("recurrence_end_date") : p.StrOr("endDate");
        if (end.Length > 0)
        {
            if (end.Length != 10 || Civil.Parse(end) is not { } limit || r > limit) return null;
        }
        return r;
    }

    /// <summary>Human-readable description, for example "Every 2 weeks · Mon, Wed · Until 2027-01-01".</summary>
    public static string Summary(JsonObject p)
    {
        if (!Valid(p)) return "Unsupported repeat rule";
        var interval = Number(p["interval"], 1, 10000) ?? 1;
        var unit = p.StrOr("type") switch { "daily" => "day", "weekly" => "week", "monthly" => "month", "yearly" => "year", _ => "day" };
        var parts = new List<string> { interval == 1 ? $"Every {unit}" : $"Every {interval} {unit}s" };
        var days = Row.ListOf(p["daysOfWeek"]).Select(d => Number(d, 0, 6)).Where(n => n is not null).Select(n => n!.Value).Distinct().OrderBy(n => n).ToList();
        if (p.StrOr("type") == "weekly" && days.Count > 0) parts.Add(string.Join(", ", days.Select(d => Capitalize(Weekdays[d][..3]))));
        if (Present(p, "daysOfMonth"))
        {
            var list = Row.ListOf(p["daysOfMonth"]);
            parts.Add((list.Count == 1 ? "Day " : "Days ") + string.Join(", ", list.Select(Row.IntegerOf).OrderBy(n => n).Select(n => n.ToString(CultureInfo.InvariantCulture))));
        }
        else if (Number(p["weekdayOrdinal"], -1, 5) is { } ordinal && Number(p["weekday"], 0, 6) is { } wd)
            parts.Add((Ordinals.GetValueOrDefault(ordinal, "")) + " " + Capitalize(Weekdays[wd]));
        else if (Number(p["dayOfMonth"], 1, 31) is { } day)
        {
            if (Number(p["monthOfYear"], 1, 12) is { } month) parts.Add(CultureInfo.InvariantCulture.DateTimeFormat.MonthNames[month - 1] + " " + day);
            else parts.Add("Day " + day);
        }
        if (Row.FlagOf(p["fromCompletion"])) parts.Add("From completion");
        if (p.StrOr("endDate").Length > 0) parts.Add("Until " + p.StrOr("endDate"));
        if (Number(p["count"], 1, int.MaxValue) is { } count) parts.Add($"{count} left");
        return string.Join(" · ", parts);
    }

    internal static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
