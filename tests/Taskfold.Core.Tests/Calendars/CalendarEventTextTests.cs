namespace Taskfold.Core.Tests;

/// <summary>The words a calendar event is shown with.</summary>
public class CalendarEventTextTests
{
    static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    static readonly System.Globalization.CultureInfo Gb = System.Globalization.CultureInfo.GetCultureInfo("en-GB");
    static readonly System.Globalization.CultureInfo Us = System.Globalization.CultureInfo.GetCultureInfo("en-US");
    static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    static PlannerEvent Timed(DateTimeOffset start, DateTimeOffset end, string source = "Work") => new("e", "c", "Design review", source, start, end);
    static PlannerEvent AllDay(DateTimeOffset start, DateTimeOffset end, string source = "Family") => new("a", "c", "Birthday", source, start, end, true);

    [Fact]
    public void TimesFollowTheRegionalPatternNotAHardCodedOne() => Assert.Equal("9:30 AM–10:45 AM", CalendarEventText.Range(Timed(At(7, 9, 30), At(7, 10, 45)), Utc, Us));

    [Fact]
    public void ARangeWithinOneDayShowsTheTwoTimes() => Assert.Equal("09:30–10:45", CalendarEventText.Range(Timed(At(7, 9, 30), At(7, 10, 45)), Utc, Gb));

    [Fact]
    public void ARangeEndingAtMidnightStaysOnTheDay() => Assert.Equal("22:00–00:00", CalendarEventText.Range(Timed(At(7, 22), At(8, 0)), Utc, Gb));

    [Fact]
    public void ARangeAcrossDaysNamesBothDays() => Assert.Equal("Mon 7 Dec 22:00 – Tue 8 Dec 06:30", CalendarEventText.Range(Timed(At(7, 22), At(8, 6, 30)), Utc, Gb));

    [Fact]
    public void AnAllDayRangeSaysAllDay() => Assert.Equal("All day", CalendarEventText.Range(AllDay(At(7, 0), At(8, 0)), Utc, Gb));

    [Fact]
    public void TheSheetShowsAnAllDayEventEndingOnItsLastDay()
    {
        var two = AllDay(At(7, 0), At(9, 0));
        Assert.Equal("Mon 7 Dec", CalendarEventText.Starts(two, Utc, Gb));
        Assert.Equal("Tue 8 Dec", CalendarEventText.Ends(two, Utc, Gb));
    }

    [Fact]
    public void TheSheetShowsTimedStartAndEnd()
    {
        var ev = Timed(At(7, 9), At(7, 10));
        Assert.Equal("Mon 7 Dec, 09:00", CalendarEventText.Starts(ev, Utc, Gb));
        Assert.Equal("Mon 7 Dec, 10:00", CalendarEventText.Ends(ev, Utc, Gb));
    }

    [Fact]
    public void TheTimesFollowTheZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus2", TimeSpan.FromHours(2), "plus2", "plus2");
        Assert.Equal("11:30–12:30", CalendarEventText.Range(Timed(At(7, 9, 30), At(7, 10, 30)), zone, Gb));
    }

    [Fact]
    public void TheAllDayLaneLineNamesTheCalendar()
    {
        Assert.Equal("Birthday · All day · Family", CalendarEventText.AllDayLine(AllDay(At(7, 0), At(8, 0))));
        Assert.Equal("Birthday · All day", CalendarEventText.AllDayLine(AllDay(At(7, 0), At(8, 0), "")));
    }
}
