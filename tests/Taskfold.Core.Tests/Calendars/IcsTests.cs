using Taskfold.Core;
using Xunit;

namespace Taskfold.Core.Tests.Calendars;

/// <summary>The RFC 5545 reader and expander, on invented feeds written inline.</summary>
public class IcsTests
{
    static readonly TimeZoneInfo Cph = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");

    static string Feed(params string[] events) =>
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Invented//Test//EN\r\nX-WR-CALNAME:Test calendar\r\n" + string.Concat(events.Select(e => "BEGIN:VEVENT\r\n" + e.Replace("\n", "\r\n") + "\r\nEND:VEVENT\r\n")) + "END:VCALENDAR\r\n";

    static DateTimeOffset At(string date, string time = "00:00", TimeZoneInfo? zone = null)
    {
        zone ??= Cph;
        var d = DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var t = TimeOnly.ParseExact(time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return PlannerClock.WallPreserving(d, t.Hour, t.Minute, zone);
    }

    static List<CalendarEvent> Expand(string ics, string from, string to) => IcsExpander.Expand(IcsParser.Parse(ics, Cph), "cal", "Test calendar", null, At(from), At(to));

    static string Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, Cph).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    // ---- Lexing ----

    [Fact]
    public void FoldedLinesAndParametersAreRead()
    {
        var lines = IcsParser.Lines("SUMMARY:Planning for the\r\n  quarter\r\nDTSTART;TZID=\"Europe/Copenhagen\";VALUE=DATE-TIME:20261205T090000\r\n");
        Assert.Equal("Planning for the quarter", lines[0].Value);
        Assert.Equal("Europe/Copenhagen", lines[1].Param("TZID"));
        Assert.Equal("20261205T090000", lines[1].Value);
    }

    [Fact]
    public void ColonInsideQuotedParameterDoesNotSplit()
    {
        var line = IcsParser.Lines("ATTENDEE;CN=\"Lee: Ops\":mailto:lee@example.com")[0];
        Assert.Equal("Lee: Ops", line.Param("CN"));
        Assert.Equal("mailto:lee@example.com", line.Value);
    }

    [Theory]
    [InlineData("PT1H", 3600)]
    [InlineData("PT45M", 2700)]
    [InlineData("P1DT2H30M", 95400)]
    [InlineData("P2W", 1209600)]
    [InlineData("-PT15M", -900)]
    public void DurationsParse(string text, int seconds) => Assert.Equal(seconds, IcsParser.Duration(text)!.Value.TotalSeconds);

    [Fact]
    public void BadDurationIsNull() { Assert.Null(IcsParser.Duration("1H")); Assert.Null(IcsParser.Duration("PT")); Assert.Null(IcsParser.Duration("P1X")); }

    [Fact]
    public void TextEscapesAreUndone() => Assert.Equal("a, b; c\nd\\e", IcsParser.Unescape("a\\, b\\; c\\nd\\\\e"));

    [Fact]
    public void DatesAndTimesParse()
    {
        Assert.True(IcsTime.Parse("20261205")!.Value.IsDate);
        var utc = IcsTime.Parse("20261205T093000Z")!.Value;
        Assert.True(utc.Utc); Assert.Equal(new TimeOnly(9, 30), utc.Time);
        Assert.Null(IcsTime.Parse("20261305"));
        Assert.Null(IcsTime.Parse("garbage"));
    }

    // ---- Single events ----

    [Fact]
    public void TimedEventWithTzidAndEnd()
    {
        var events = Expand(Feed("UID:a@x\nSUMMARY:Design review\nDTSTART;TZID=Europe/Copenhagen:20261207T100000\nDTEND;TZID=Europe/Copenhagen:20261207T110000"), "2026-12-07", "2026-12-08");
        var e = Assert.Single(events);
        Assert.Equal("Design review", e.Title);
        Assert.Equal("2026-12-07 10:00", Local(e.Start)); Assert.Equal("2026-12-07 11:00", Local(e.End));
        Assert.False(e.AllDay); Assert.True(e.Busy);
        Assert.Equal("Test calendar", e.CalendarName);
    }

    [Fact]
    public void UtcEventIsConvertedToTheZone()
    {
        var e = Assert.Single(Expand(Feed("UID:u\nSUMMARY:Call\nDTSTART:20261207T090000Z\nDURATION:PT30M"), "2026-12-07", "2026-12-08"));
        Assert.Equal("2026-12-07 10:00", Local(e.Start));   // Copenhagen is UTC+1 in December
        Assert.Equal(TimeSpan.FromMinutes(30), e.End - e.Start);
    }

    [Fact]
    public void FloatingEventReadsInTheFloatingZone()
    {
        var e = Assert.Single(Expand(Feed("UID:f\nSUMMARY:Lunch\nDTSTART:20261207T120000\nDTEND:20261207T130000"), "2026-12-07", "2026-12-08"));
        Assert.Equal("2026-12-07 12:00", Local(e.Start));
    }

    [Fact]
    public void WindowsZoneNamesAreUnderstood()
    {
        var e = Assert.Single(Expand(Feed("UID:w\nSUMMARY:Standup\nDTSTART;TZID=Romance Standard Time:20261207T090000\nDTEND;TZID=Romance Standard Time:20261207T091500"), "2026-12-07", "2026-12-08"));
        Assert.Equal("2026-12-07 09:00", Local(e.Start));
        var w = Assert.Single(Expand(Feed("UID:w2\nSUMMARY:Standup\nDTSTART;TZID=W. Europe Standard Time:20261207T090000\nDTEND;TZID=W. Europe Standard Time:20261207T091500"), "2026-12-07", "2026-12-08"));
        Assert.Equal("2026-12-07 09:00", Local(w.Start));
    }

    [Fact]
    public void ZoneOtherThanTheFloatingOneIsConverted()
    {
        var e = Assert.Single(Expand(Feed("UID:ny\nSUMMARY:East coast call\nDTSTART;TZID=America/New_York:20261207T090000\nDTEND;TZID=America/New_York:20261207T100000"), "2026-12-07", "2026-12-08"));
        Assert.Equal("2026-12-07 15:00", Local(e.Start));
        var win = Assert.Single(Expand(Feed("UID:ny2\nSUMMARY:East coast call\nDTSTART;TZID=Eastern Standard Time:20261207T090000\nDTEND;TZID=Eastern Standard Time:20261207T100000"), "2026-12-07", "2026-12-08"));
        Assert.Equal("2026-12-07 15:00", Local(win.Start));
    }

    [Fact]
    public void PathStyleZoneNamesAreUnderstood()
    {
        var e = Assert.Single(Expand(Feed("UID:p\nSUMMARY:Path\nDTSTART;TZID=/mozilla.org/20050101_1/Europe/Paris:20261207T090000\nDTEND;TZID=/mozilla.org/20050101_1/Europe/Paris:20261207T100000"), "2026-12-07", "2026-12-08"));
        Assert.Equal("2026-12-07 09:00", Local(e.Start));
    }

    [Fact]
    public void ZoneDefinedByTheFeedItselfIsUsed()
    {
        var ics = "BEGIN:VCALENDAR\r\nBEGIN:VTIMEZONE\r\nTZID:Invented Office Time\r\n" +
            "BEGIN:STANDARD\r\nDTSTART:19701025T030000\r\nRRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU\r\nTZOFFSETFROM:+0200\r\nTZOFFSETTO:+0100\r\nEND:STANDARD\r\n" +
            "BEGIN:DAYLIGHT\r\nDTSTART:19700329T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nEND:DAYLIGHT\r\nEND:VTIMEZONE\r\n" +
            "BEGIN:VEVENT\r\nUID:c\r\nSUMMARY:Winter\r\nDTSTART;TZID=Invented Office Time:20261207T090000\r\nDTEND;TZID=Invented Office Time:20261207T100000\r\nEND:VEVENT\r\n" +
            "BEGIN:VEVENT\r\nUID:d\r\nSUMMARY:Summer\r\nDTSTART;TZID=Invented Office Time:20260707T090000\r\nDTEND;TZID=Invented Office Time:20260707T100000\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var parsed = IcsParser.Parse(ics, TimeZoneInfo.Utc);
        var all = IcsExpander.Expand(parsed, "c", "C", null, At("2026-01-01"), At("2027-01-01"));
        Assert.Equal(new DateTime(2026, 7, 7, 7, 0, 0), all.First(e => e.Title == "Summer").Start.UtcDateTime);   // +02:00
        Assert.Equal(new DateTime(2026, 12, 7, 8, 0, 0), all.First(e => e.Title == "Winter").Start.UtcDateTime);   // +01:00
    }

    [Fact]
    public void AllDayEventSpansWholeDaysAndEndIsExclusive()
    {
        var events = Expand(Feed("UID:ad\nSUMMARY:Conference\nDTSTART;VALUE=DATE:20261208\nDTEND;VALUE=DATE:20261210\nTRANSP:OPAQUE"), "2026-12-07", "2026-12-12");
        var e = Assert.Single(events);
        Assert.True(e.AllDay);
        Assert.Equal("2026-12-08 00:00", Local(e.Start)); Assert.Equal("2026-12-10 00:00", Local(e.End));
        Assert.True(e.Busy);
        Assert.Empty(Expand(Feed("UID:ad\nSUMMARY:Conference\nDTSTART;VALUE=DATE:20261208\nDTEND;VALUE=DATE:20261210"), "2026-12-10", "2026-12-12"));
    }

    [Fact]
    public void AllDayWithoutEndIsOneDay()
    {
        var e = Assert.Single(Expand(Feed("UID:ad1\nSUMMARY:Day off\nDTSTART;VALUE=DATE:20261208"), "2026-12-07", "2026-12-12"));
        Assert.Equal("2026-12-09 00:00", Local(e.End));
    }

    [Fact]
    public void AllDayEventThatSaysNothingIsFreeButOpaqueIsBusy()
    {
        var quiet = Assert.Single(Expand(Feed("UID:q\nSUMMARY:Anna's birthday\nDTSTART;VALUE=DATE:20261208"), "2026-12-07", "2026-12-12"));
        Assert.False(quiet.Busy);
        var out_ = Assert.Single(Expand(Feed("UID:o\nSUMMARY:Out of office\nDTSTART;VALUE=DATE:20261208\nTRANSP:OPAQUE"), "2026-12-07", "2026-12-12"));
        Assert.True(out_.Busy);
    }

    [Fact]
    public void TransparentAndOutlookFreeAreNotBusy()
    {
        Assert.False(Assert.Single(Expand(Feed("UID:t\nSUMMARY:Hold\nDTSTART:20261207T090000Z\nDURATION:PT1H\nTRANSP:TRANSPARENT"), "2026-12-07", "2026-12-08")).Busy);
        Assert.False(Assert.Single(Expand(Feed("UID:t2\nSUMMARY:Hold\nDTSTART:20261207T090000Z\nDURATION:PT1H\nX-MICROSOFT-CDO-BUSYSTATUS:FREE"), "2026-12-07", "2026-12-08")).Busy);
        Assert.True(Assert.Single(Expand(Feed("UID:t3\nSUMMARY:Tentative\nDTSTART:20261207T090000Z\nDURATION:PT1H\nX-MICROSOFT-CDO-BUSYSTATUS:TENTATIVE"), "2026-12-07", "2026-12-08")).Busy);
    }

    [Fact]
    public void CancelledEventIsDropped() =>
        Assert.Empty(Expand(Feed("UID:x\nSUMMARY:Gone\nDTSTART:20261207T090000Z\nDURATION:PT1H\nSTATUS:CANCELLED"), "2026-12-07", "2026-12-08"));

    [Fact]
    public void PrivateEventIsMarked()
    {
        var e = Assert.Single(Expand(Feed("UID:pr\nSUMMARY:Dentist\nDTSTART:20261207T090000Z\nDURATION:PT1H\nCLASS:PRIVATE"), "2026-12-07", "2026-12-08"));
        Assert.True(e.Private);
    }

    [Fact]
    public void EventOutsideTheWindowIsNotReturned() =>
        Assert.Empty(Expand(Feed("UID:o\nSUMMARY:Later\nDTSTART:20261220T090000Z\nDURATION:PT1H"), "2026-12-07", "2026-12-08"));

    [Fact]
    public void EventWithNoStartIsSkippedAndTheRestRead()
    {
        var events = Expand(Feed("UID:bad\nSUMMARY:No start", "UID:ok\nSUMMARY:Fine\nDTSTART:20261207T090000Z\nDURATION:PT1H"), "2026-12-07", "2026-12-08");
        Assert.Equal("Fine", Assert.Single(events).Title);
    }

    [Fact]
    public void AlarmInsideAnEventIsIgnored()
    {
        var ics = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:al\r\nSUMMARY:With alarm\r\nDTSTART:20261207T090000Z\r\nDURATION:PT1H\r\nBEGIN:VALARM\r\nTRIGGER:-PT15M\r\nACTION:DISPLAY\r\nDESCRIPTION:Reminder\r\nEND:VALARM\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        Assert.Equal("With alarm", Assert.Single(Expand(ics, "2026-12-07", "2026-12-08")).Title);
    }

    // ---- Recurrence ----

    [Fact]
    public void DailyWithCount()
    {
        var events = Expand(Feed("UID:d\nSUMMARY:Standup\nDTSTART;TZID=Europe/Copenhagen:20261207T090000\nDTEND;TZID=Europe/Copenhagen:20261207T091500\nRRULE:FREQ=DAILY;COUNT=3"), "2026-12-01", "2026-12-31");
        Assert.Equal(["2026-12-07 09:00", "2026-12-08 09:00", "2026-12-09 09:00"], events.Select(e => Local(e.Start)));
    }

    [Fact]
    public void DailyWithIntervalAndUntil()
    {
        var events = Expand(Feed("UID:d\nSUMMARY:Every other day\nDTSTART;TZID=Europe/Copenhagen:20261201T090000\nDTEND;TZID=Europe/Copenhagen:20261201T100000\nRRULE:FREQ=DAILY;INTERVAL=2;UNTIL=20261207T235959Z"), "2026-12-01", "2026-12-31");
        Assert.Equal(["2026-12-01", "2026-12-03", "2026-12-05", "2026-12-07"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void UntilAsADateIncludesThatDay()
    {
        var events = Expand(Feed("UID:d\nSUMMARY:Daily\nDTSTART;TZID=Europe/Copenhagen:20261201T090000\nDTEND;TZID=Europe/Copenhagen:20261201T100000\nRRULE:FREQ=DAILY;UNTIL=20261203"), "2026-12-01", "2026-12-31");
        Assert.Equal(3, events.Count);
    }

    [Fact]
    public void WeeklyByDayWithInterval()
    {
        // Every second week on Monday and Thursday, starting Monday 7 December 2026.
        var events = Expand(Feed("UID:w\nSUMMARY:Sprint\nDTSTART;TZID=Europe/Copenhagen:20261207T130000\nDTEND;TZID=Europe/Copenhagen:20261207T140000\nRRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,TH;COUNT=6"), "2026-12-01", "2027-02-28");
        Assert.Equal(["2026-12-07", "2026-12-10", "2026-12-21", "2026-12-24", "2027-01-04", "2027-01-07"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void WeeklyWithoutByDayUsesTheStartWeekday()
    {
        var events = Expand(Feed("UID:w\nSUMMARY:Weekly\nDTSTART;TZID=Europe/Copenhagen:20261209T130000\nDTEND;TZID=Europe/Copenhagen:20261209T140000\nRRULE:FREQ=WEEKLY"), "2026-12-01", "2026-12-31");
        Assert.Equal(["2026-12-09", "2026-12-16", "2026-12-23", "2026-12-30"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void WeeklyHonoursWeekStart()
    {
        // WKST=SU changes which days fall in a biweekly week. Start Sunday 6 Dec; SU,MO every 2 weeks.
        var sunday = Expand(Feed("UID:w\nSUMMARY:S\nDTSTART;TZID=Europe/Copenhagen:20261206T100000\nDTEND;TZID=Europe/Copenhagen:20261206T110000\nRRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=SU,MO;WKST=SU;COUNT=4"), "2026-12-01", "2027-02-28");
        Assert.Equal(["2026-12-06", "2026-12-07", "2026-12-20", "2026-12-21"], sunday.Select(e => Local(e.Start)[..10]));
        var monday = Expand(Feed("UID:w\nSUMMARY:S\nDTSTART;TZID=Europe/Copenhagen:20261206T100000\nDTEND;TZID=Europe/Copenhagen:20261206T110000\nRRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=SU,MO;WKST=MO;COUNT=4"), "2026-12-01", "2027-02-28");
        Assert.Equal(["2026-12-06", "2026-12-14", "2026-12-20", "2026-12-28"], monday.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void MonthlyByMonthDay()
    {
        var events = Expand(Feed("UID:m\nSUMMARY:Invoices\nDTSTART;TZID=Europe/Copenhagen:20261115T090000\nDTEND;TZID=Europe/Copenhagen:20261115T100000\nRRULE:FREQ=MONTHLY;BYMONTHDAY=15,-1"), "2026-11-01", "2027-02-01");
        Assert.Equal(["2026-11-15", "2026-11-30", "2026-12-15", "2026-12-31", "2027-01-15", "2027-01-31"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void MonthlyOnTheThirtyFirstSkipsShortMonths()
    {
        var events = Expand(Feed("UID:m\nSUMMARY:Month end\nDTSTART;TZID=Europe/Copenhagen:20260131T090000\nDTEND;TZID=Europe/Copenhagen:20260131T100000\nRRULE:FREQ=MONTHLY"), "2026-01-01", "2026-06-01");
        Assert.Equal(["2026-01-31", "2026-03-31", "2026-05-31"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void MonthlyByOrdinalWeekday()
    {
        // The second Tuesday and the last Friday of each month.
        var events = Expand(Feed("UID:m\nSUMMARY:Board\nDTSTART;TZID=Europe/Copenhagen:20261208T150000\nDTEND;TZID=Europe/Copenhagen:20261208T160000\nRRULE:FREQ=MONTHLY;BYDAY=2TU,-1FR"), "2026-12-01", "2027-02-01");
        Assert.Equal(["2026-12-08", "2026-12-25", "2027-01-12", "2027-01-29"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void MonthlyBySetPosPicksTheLastWeekday()
    {
        var events = Expand(Feed("UID:m\nSUMMARY:Last weekday\nDTSTART;TZID=Europe/Copenhagen:20261130T090000\nDTEND;TZID=Europe/Copenhagen:20261130T100000\nRRULE:FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1"), "2026-11-01", "2027-02-01");
        Assert.Equal(["2026-11-30", "2026-12-31", "2027-01-29"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void MonthlyWithInterval()
    {
        var events = Expand(Feed("UID:m\nSUMMARY:Quarterly\nDTSTART;TZID=Europe/Copenhagen:20260105T090000\nDTEND;TZID=Europe/Copenhagen:20260105T100000\nRRULE:FREQ=MONTHLY;INTERVAL=3"), "2026-01-01", "2027-02-01");
        Assert.Equal(["2026-01-05", "2026-04-05", "2026-07-05", "2026-10-05", "2027-01-05"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void YearlyBirthdayStyle()
    {
        var events = Expand(Feed("UID:y\nSUMMARY:Anniversary\nDTSTART;VALUE=DATE:20200314\nRRULE:FREQ=YEARLY"), "2026-01-01", "2028-12-31");
        Assert.Equal(["2026-03-14", "2027-03-14", "2028-03-14"], events.Select(e => Local(e.Start)[..10]));
        Assert.All(events, e => Assert.True(e.AllDay));
    }

    [Fact]
    public void YearlyByMonthAndOrdinalWeekday()
    {
        // The fourth Thursday of November.
        var events = Expand(Feed("UID:y\nSUMMARY:Feast\nDTSTART;TZID=Europe/Copenhagen:20261126T180000\nDTEND;TZID=Europe/Copenhagen:20261126T200000\nRRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=4TH"), "2026-01-01", "2028-12-31");
        Assert.Equal(["2026-11-26", "2027-11-25", "2028-11-23"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void YearlyOnFebruary29SkipsOtherYears()
    {
        var events = Expand(Feed("UID:y\nSUMMARY:Leap\nDTSTART;VALUE=DATE:20240229\nRRULE:FREQ=YEARLY"), "2024-01-01", "2033-01-01");
        Assert.Equal(["2024-02-29", "2028-02-29", "2032-02-29"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void WallClockIsKeptAcrossDaylightSavingChange()
    {
        // 09:00 every day around the clock change on 25 October 2026.
        var events = Expand(Feed("UID:d\nSUMMARY:Standup\nDTSTART;TZID=Europe/Copenhagen:20261023T090000\nDTEND;TZID=Europe/Copenhagen:20261023T094500\nRRULE:FREQ=DAILY;COUNT=5"), "2026-10-20", "2026-11-05");
        Assert.All(events, e => Assert.EndsWith("09:00", Local(e.Start)));
        Assert.Equal(5, events.Count);
        Assert.Equal(TimeSpan.FromHours(25), events[2].Start - events[1].Start);   // 24th to 25th October: the clocks go back
    }

    [Fact]
    public void WindowFarFromTheStartStillFindsOccurrences()
    {
        // A weekly event started years ago must not need a walk from the start, and must still land on the right days.
        var events = Expand(Feed("UID:old\nSUMMARY:Old series\nDTSTART;TZID=Europe/Copenhagen:20150105T090000\nDTEND;TZID=Europe/Copenhagen:20150105T100000\nRRULE:FREQ=WEEKLY;BYDAY=MO"), "2026-12-07", "2026-12-21");
        Assert.Equal(["2026-12-07", "2026-12-14"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void CountIsCountedFromTheStartNotTheWindow()
    {
        var events = Expand(Feed("UID:c\nSUMMARY:Ten times\nDTSTART;TZID=Europe/Copenhagen:20261201T090000\nDTEND;TZID=Europe/Copenhagen:20261201T100000\nRRULE:FREQ=DAILY;COUNT=10"), "2026-12-08", "2026-12-31");
        Assert.Equal(3, events.Count);   // 8, 9, 10 December
    }

    [Fact]
    public void ExdateRemovesOneOccurrence()
    {
        var events = Expand(Feed("UID:e\nSUMMARY:Standup\nDTSTART;TZID=Europe/Copenhagen:20261207T090000\nDTEND;TZID=Europe/Copenhagen:20261207T091500\nRRULE:FREQ=DAILY;COUNT=4\nEXDATE;TZID=Europe/Copenhagen:20261208T090000"), "2026-12-01", "2026-12-31");
        Assert.Equal(["2026-12-07", "2026-12-09", "2026-12-10"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void ExdateWithSeveralValuesAndLines()
    {
        var events = Expand(Feed("UID:e\nSUMMARY:Standup\nDTSTART:20261207T080000Z\nDTEND:20261207T081500Z\nRRULE:FREQ=DAILY;COUNT=6\nEXDATE:20261208T080000Z,20261209T080000Z\nEXDATE:20261211T080000Z"), "2026-12-01", "2026-12-31");
        Assert.Equal(["2026-12-07", "2026-12-10", "2026-12-12"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void AllDayExdateRemovesTheDay()
    {
        var events = Expand(Feed("UID:e\nSUMMARY:Trash day\nDTSTART;VALUE=DATE:20261207\nRRULE:FREQ=WEEKLY;COUNT=3\nEXDATE;VALUE=DATE:20261214"), "2026-12-01", "2026-12-31");
        Assert.Equal(["2026-12-07", "2026-12-21"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void RecurrenceIdOverrideReplacesOneOccurrence()
    {
        var ics = Feed("UID:s\nSUMMARY:Weekly sync\nDTSTART;TZID=Europe/Copenhagen:20261207T100000\nDTEND;TZID=Europe/Copenhagen:20261207T110000\nRRULE:FREQ=WEEKLY;COUNT=3",
            "UID:s\nSUMMARY:Weekly sync (moved)\nRECURRENCE-ID;TZID=Europe/Copenhagen:20261214T100000\nDTSTART;TZID=Europe/Copenhagen:20261214T150000\nDTEND;TZID=Europe/Copenhagen:20261214T160000");
        var events = Expand(ics, "2026-12-01", "2026-12-31");
        Assert.Equal(["2026-12-07 10:00 Weekly sync", "2026-12-14 15:00 Weekly sync (moved)", "2026-12-21 10:00 Weekly sync"], events.Select(e => Local(e.Start) + " " + e.Title));
    }

    [Fact]
    public void OverrideCanMoveAnOccurrenceIntoTheWindowFromOutside()
    {
        var ics = Feed("UID:s\nSUMMARY:Series\nDTSTART;TZID=Europe/Copenhagen:20261207T100000\nDTEND;TZID=Europe/Copenhagen:20261207T110000\nRRULE:FREQ=WEEKLY;COUNT=2",
            "UID:s\nSUMMARY:Series (moved)\nRECURRENCE-ID;TZID=Europe/Copenhagen:20261214T100000\nDTSTART;TZID=Europe/Copenhagen:20270105T100000\nDTEND;TZID=Europe/Copenhagen:20270105T110000");
        Assert.Equal("Series (moved)", Assert.Single(Expand(ics, "2027-01-01", "2027-01-10")).Title);
        Assert.Equal(["Series"], Expand(ics, "2026-12-01", "2026-12-31").Select(e => e.Title));
    }

    [Fact]
    public void CancelledOverrideRemovesTheOccurrence()
    {
        var ics = Feed("UID:s\nSUMMARY:Series\nDTSTART;TZID=Europe/Copenhagen:20261207T100000\nDTEND;TZID=Europe/Copenhagen:20261207T110000\nRRULE:FREQ=WEEKLY;COUNT=3",
            "UID:s\nSUMMARY:Series\nRECURRENCE-ID;TZID=Europe/Copenhagen:20261214T100000\nDTSTART;TZID=Europe/Copenhagen:20261214T100000\nDTEND;TZID=Europe/Copenhagen:20261214T110000\nSTATUS:CANCELLED");
        Assert.Equal(["2026-12-07", "2026-12-21"], Expand(ics, "2026-12-01", "2026-12-31").Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void RdateAddsAnOccurrence()
    {
        var events = Expand(Feed("UID:r\nSUMMARY:Extra\nDTSTART;TZID=Europe/Copenhagen:20261207T100000\nDTEND;TZID=Europe/Copenhagen:20261207T110000\nRDATE;TZID=Europe/Copenhagen:20261212T100000"), "2026-12-01", "2026-12-31");
        Assert.Equal(["2026-12-07", "2026-12-12"], events.Select(e => Local(e.Start)[..10]));
    }

    [Fact]
    public void MultiDayRecurringAllDayEventCoversEachOccurrence()
    {
        var events = Expand(Feed("UID:t\nSUMMARY:Trip\nDTSTART;VALUE=DATE:20261207\nDTEND;VALUE=DATE:20261209\nRRULE:FREQ=WEEKLY;COUNT=2"), "2026-12-01", "2026-12-31");
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(TimeSpan.FromHours(48), e.End - e.Start));
    }

    [Fact]
    public void EventStartedBeforeTheWindowThatReachesIntoItIsReturned()
    {
        var events = Expand(Feed("UID:n\nSUMMARY:Night shift\nDTSTART;TZID=Europe/Copenhagen:20261206T220000\nDTEND;TZID=Europe/Copenhagen:20261207T060000\nRRULE:FREQ=DAILY;COUNT=2"), "2026-12-07", "2026-12-08");
        Assert.Equal(["2026-12-06 22:00", "2026-12-07 22:00"], events.Select(e => Local(e.Start)));
        Assert.Equal(2, Expand(Feed("UID:n\nSUMMARY:Night shift\nDTSTART;TZID=Europe/Copenhagen:20261206T220000\nDTEND;TZID=Europe/Copenhagen:20261207T060000\nRRULE:FREQ=DAILY;COUNT=2"), "2026-12-07", "2026-12-09").Count);
    }

    [Fact]
    public void UnsupportedFrequencyKeepsTheFirstOccurrenceOnly()
    {
        var events = Expand(Feed("UID:h\nSUMMARY:Hourly\nDTSTART;TZID=Europe/Copenhagen:20261207T100000\nDTEND;TZID=Europe/Copenhagen:20261207T103000\nRRULE:FREQ=HOURLY;COUNT=5"), "2026-12-01", "2026-12-31");
        Assert.Single(events);
    }

    [Fact]
    public void EventIdsAreStablePerOccurrence()
    {
        var a = Expand(Feed("UID:z\nSUMMARY:S\nDTSTART:20261207T080000Z\nDTEND:20261207T081500Z\nRRULE:FREQ=DAILY;COUNT=2"), "2026-12-01", "2026-12-31");
        var b = Expand(Feed("UID:z\nSUMMARY:S\nDTSTART:20261207T080000Z\nDTEND:20261207T081500Z\nRRULE:FREQ=DAILY;COUNT=2"), "2026-12-08", "2026-12-09");
        Assert.NotEqual(a[0].Id, a[1].Id);
        Assert.Equal(a[1].Id, b[0].Id);
        Assert.StartsWith("cal:z:", a[0].Id);
    }

    [Fact]
    public void CalendarNameIsRead() => Assert.Equal("Test calendar", IcsParser.Parse(Feed("UID:a\nDTSTART:20261207T080000Z"), Cph).Name);

    [Fact]
    public void GarbageDoesNotThrow()
    {
        Assert.Empty(IcsParser.Parse("this is not a calendar", Cph).Events);
        Assert.Empty(IcsParser.Parse("", Cph).Events);
        Assert.Empty(IcsParser.Parse("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nDTSTART:nonsense\r\nEND:VEVENT\r\nEND:VCALENDAR", Cph).Events);
    }
}
