using System.Globalization;

namespace Taskfold.Core.Tests;

public class RowDatesTests
{
    static readonly DateOnly Today = new(2026, 11, 18);

    [Theory]
    [InlineData(-5, DueRole.Overdue)]
    [InlineData(-1, DueRole.Overdue)]
    [InlineData(0, DueRole.Today)]
    [InlineData(1, DueRole.Tomorrow)]
    [InlineData(2, DueRole.ThisWeek)]
    [InlineData(6, DueRole.ThisWeek)]
    [InlineData(7, DueRole.Later)]
    [InlineData(40, DueRole.Later)]
    public void RoleFollowsTheDistanceFromToday(int offset, DueRole expected) => Assert.Equal(expected, RowDates.Role(Today.AddDays(offset), Today));

    [Fact]
    public void QuietLineNamesBothEndsOfTheRun()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try { Assert.Equal("Mon 23 – Fri 27 · nothing planned", RowDates.QuietLine(new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 27))); }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
