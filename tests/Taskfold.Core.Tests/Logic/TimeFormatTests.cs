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

    [Theory]
    [InlineData(0, "0m")] [InlineData(5, "5m")] [InlineData(45, "45m")] [InlineData(60, "1h")] [InlineData(90, "1h 30m")] [InlineData(125, "2h 5m")] [InlineData(-10, "0m")]
    public void DurationIsOneFormat(int minutes, string expected) => Assert.Equal(expected, TimeFormat.Duration(minutes));

    [Fact] public void DurationDoesNotFollowTheCulture()
    {
        var old = CultureInfo.CurrentCulture;
        try { CultureInfo.CurrentCulture = Dk; Assert.Equal("1h 30m", TimeFormat.Duration(90)); } finally { CultureInfo.CurrentCulture = old; }
    }

    [Fact] public void SharedDurationHelpersAgree()
    {
        foreach (var m in new[] { 0, 15, 60, 90, 240 })
        {
            Assert.Equal(TimeFormat.Duration(m), DayPlan.Duration(m));
            Assert.Equal(TimeFormat.Duration(m), DueDateDisplay.Estimate(m));
            Assert.Equal(TimeFormat.Duration(m), SchedulePlan.Duration(m));
            Assert.Equal(TimeFormat.Duration(m), FeatureSupport.Duration(m));
        }
    }

    [Fact] public void DayAndTimeFollowsTheCultureClock()
    {
        var at = new DateTime(2026, 12, 13, 15, 0, 0);
        Assert.Equal("13 Dec 2026, 3:00 PM", TimeFormat.DayAndTime(at, true, Us));
        Assert.Equal("13 Dec, 3:00 PM", TimeFormat.DayAndTime(at, false, Us));
        Assert.EndsWith("15.00", TimeFormat.DayAndTime(at, true, Dk));
    }

    [Fact] public void PriorityLabelsShortAndLong()
    {
        Assert.Equal(["P1", "P2", "P3", "", ""], new[] { 1, 2, 3, 4, 0 }.Select(PriorityLabel.Short));
        Assert.Equal(["Priority 1", "Priority 2", "Priority 3", "No priority", "No priority"], new[] { 1, 2, 3, 4, 9 }.Select(PriorityLabel.Long));
        Assert.True(PriorityLabel.HasChip(2)); Assert.False(PriorityLabel.HasChip(4));
    }
}
