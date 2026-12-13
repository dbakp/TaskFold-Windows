using System.Globalization;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class TimeFormatTests
{
    static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");
    static readonly CultureInfo Gb = CultureInfo.GetCultureInfo("en-GB");
    static readonly CultureInfo Dk = CultureInfo.GetCultureInfo("da-DK");

    [Fact] public void TwelveHourCulture() => Assert.Equal("3:00 PM", TimeFormat.Short(new TimeOnly(15, 0), Us));
    [Fact] public void TwentyFourHourCulture() => Assert.Equal("09:30", TimeFormat.Short(new TimeOnly(9, 30), Gb));
    [Fact] public void DanishKeepsItsSeparatorAndPadding() => Assert.Equal("09.30", TimeFormat.Short(new TimeOnly(9, 30), Dk));
    [Fact] public void NoNarrowNoBreakSpace() => Assert.DoesNotContain('\u202F', TimeFormat.Short(new TimeOnly(21, 5), Us));
    [Fact] public void StoredClock() => Assert.Equal("9:30 AM", TimeFormat.Short("09:30", Us));
    [Fact] public void StoredClockWithSeconds() => Assert.Equal("17:45", TimeFormat.Short("17:45:00", Gb));
    [Fact] public void BadStoredClock() => Assert.Null(TimeFormat.Short("soon", Us));
    [Fact] public void InstantInZone()
    {
        var utc = TimeZoneInfo.Utc;
        Assert.Equal("13:00", TimeFormat.Short(new DateTimeOffset(2026, 12, 13, 13, 0, 0, TimeSpan.Zero), utc, Gb));
    }
    [Fact] public void DateTimeOverload() => Assert.Equal("2:05 PM", TimeFormat.Short(new DateTime(2026, 1, 1, 14, 5, 0), Us));
}
