using Xunit;

namespace Taskfold.Core.Tests;

/// <summary>Port of ReminderIntervalScheduleTests.swift on the double-seconds API (Swift Date is a double).</summary>
public class ReminderIntervalScheduleTests
{
    const double A = 1_800_000_000;
    static ReminderIntervalSchedule? S(double start, int minutes, int? count = null, double? until = null) => ReminderIntervalSchedule.Create(start, minutes, count, until);

    [Fact]
    public void StartsAtAnchorThenUsesElapsedMinutesAndExclusiveBoundary()
    {
        var s = S(A, 30)!;
        Assert.Equal(new[] { A, A + 1800, A + 3600 }, s.DatesAfter(A - 1, 3));
        Assert.Equal(new[] { A + 1800, A + 3600 }, s.DatesAfter(A, 2));
        Assert.Equal(new[] { A + 1800 }, s.DatesAfter(A + 1799.999, 1));
    }

    [Fact]
    public void MissedSlotsConsumeCountWithoutCatchUp()
    {
        var s = S(A, 5, 4)!;
        Assert.Equal(new[] { A + 900 }, s.DatesAfter(A + 600, 60));
        Assert.Empty(s.DatesAfter(A + 900));
        var single = S(A, 5, 1)!;
        Assert.Equal(new[] { A }, single.DatesAfter(A - 1));
        Assert.Empty(single.DatesAfter(A));
    }

    [Fact]
    public void EndIsInclusiveAndEarlierOfCountAndEndWins()
    {
        var s = S(A, 5, 10, A + 600)!;
        Assert.Equal(new[] { A, A + 300, A + 600 }, s.DatesAfter(A - 1));
        Assert.Equal(2, S(A, 5, 2, A + 600)!.DatesAfter(A - 1).Count);
        Assert.Equal(new[] { A }, S(A, 5, null, A)!.DatesAfter(A - 1));
    }

    [Fact]
    public void ProjectionBudgetAndEmptyRequests()
    {
        var s = S(A, 5)!;
        Assert.Equal(60, s.DatesAfter(A, int.MaxValue).Count);
        Assert.Equal(3, s.DatesAfter(A, 3).Count);
        Assert.Empty(s.DatesAfter(A, 0));
        Assert.Empty(s.DatesAfter(A, -1));
    }

    [Fact]
    public void ValidationDoesNotClampInvalidChoices()
    {
        foreach (var m in new[] { int.MinValue, -1, 0, 1, 4, 10081, int.MaxValue }) Assert.Null(S(A, m));
        foreach (var c in new[] { int.MinValue, -1, 0, 1000, int.MaxValue }) Assert.Null(S(A, 5, c));
        Assert.Null(S(A, 5, null, A - 1));
        Assert.NotNull(S(A, 10080, 999));
    }

    [Fact]
    public void InvalidAndExtremeDateInputsAreBounded()
    {
        foreach (var x in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.MaxValue, -double.MaxValue })
        {
            Assert.Null(S(x, 5));
            Assert.Null(S(A, 5, null, x));
        }
        var s = S(A, 5)!;
        foreach (var x in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.MaxValue })
            Assert.Empty(s.DatesAfter(x));
        Assert.Equal(new[] { A }, s.DatesAfter(-double.MaxValue, 1));
    }

    [Fact]
    public void CalendarDomainEdgesCannotOverflowOrInventYearTenThousand()
    {
        const double latest = 253_402_300_799.999;
        var s = S(latest, 5)!;
        Assert.Equal(new[] { s.StartSeconds }, s.DatesAfter(latest - 1));
        Assert.Empty(s.DatesAfter(latest));
        const double earliest = -62_135_596_800;
        var ancient = S(earliest, 5)!;
        Assert.Equal(2, ancient.DatesAfter(A, 2).Count);
        Assert.Null(S(earliest - 1, 5));
        Assert.Null(S(latest + 1, 5));
    }

    [Fact]
    public void SpringAndAutumnTransitionsKeepElapsedSpacing()
    {
        var spring = ReminderIntervalSchedule.Create(RT.At("2026-03-29T00:30:00Z"), 60)!;
        var a = spring.Dates(spring.Start.AddSeconds(-1), 3);
        Assert.Equal(new[] { 1, 3, 4 }, a.Select(d => TimeZoneInfo.ConvertTime(d, RT.Copenhagen).Hour));
        Assert.Equal(3600, (a[1] - a[0]).TotalSeconds);
        var fall = ReminderIntervalSchedule.Create(RT.At("2026-10-25T00:30:00Z"), 60)!;
        var b = fall.Dates(fall.Start.AddSeconds(-1), 3);
        Assert.Equal(new[] { 2, 2, 3 }, b.Select(d => TimeZoneInfo.ConvertTime(d, RT.Copenhagen).Hour));
        Assert.Equal(3, b.Distinct().Count());
        Assert.Equal(3600, (b[1] - b[0]).TotalSeconds);
    }

    [Fact]
    public void MillisecondCanonicalizationAndSubmillisecondBoundary()
    {
        var s = S(A + 0.1234, 5)!;
        Assert.Equal(A + 0.123, s.StartSeconds, 4);
        Assert.Equal(new[] { s.StartSeconds }, s.DatesAfter(s.StartSeconds - 0.0001, 1));
        Assert.Equal(new[] { s.StartSeconds + 300 }, s.DatesAfter(s.StartSeconds, 1));
        Assert.NotEqual(s.SemanticFields, S(s.StartSeconds, 6)!.SemanticFields);
        Assert.NotEqual(s.SemanticFields, S(s.StartSeconds, 5, 1)!.SemanticFields);
        Assert.NotEqual(s.SemanticFields, S(s.StartSeconds, 5, null, s.StartSeconds)!.SemanticFields);
    }

    [Fact]
    public void ArithmeticSeekMatchesIndependentEnumeratedSchedule()
    {
        foreach (var minutes in new[] { 5, 17, 30, 1440, 10080 })
        {
            var all = Enumerable.Range(0, 80).Select(i => A + i * minutes * 60.0).ToList();
            var s = S(A, minutes, 80)!;
            foreach (var slot in new[] { -1, 0, 1, 25, 78, 79, 100 })
                foreach (var fraction in new[] { -0.01, 0, 0.01 })
                {
                    var now = A + slot * minutes * 60.0 + fraction;
                    Assert.Equal(all.Where(d => d > now).Take(9).ToList(), s.DatesAfter(now, 9));
                }
        }
    }

    [Fact]
    public void ReceiptRequiresExactSlotAndCurrentLimits()
    {
        var s = S(A + 0.123, 5, 3)!;
        foreach (var v in s.DatesAfter(A - 1))
        {
            Assert.True(s.Contains(v));
            Assert.False(s.Contains(v + 0.0001));
            Assert.False(s.Contains(v - 0.0001));
        }
        Assert.False(s.Contains(s.StartSeconds - 300));
        Assert.False(s.Contains(s.StartSeconds + 900));
        Assert.False(s.Contains(double.NaN));
        Assert.False(S(s.StartSeconds, 5, null, s.StartSeconds)!.Contains(s.StartSeconds + 300));
    }

    [Fact]
    public void RawRoundTripAndSummary()
    {
        var s = S(A, 45, 3)!;
        Assert.Equal(s, ReminderIntervalSchedule.FromRaw(s.Raw));
        Assert.Equal("Every 45 minutes · 3 alerts total", s.Summary);
        Assert.Equal("Every 2 hours", ReminderIntervalSchedule.IntervalDescription(120));
        Assert.Equal("Every 1 day", ReminderIntervalSchedule.IntervalDescription(1440));
        Assert.Null(ReminderIntervalSchedule.FromRaw(RT.Obj("""{"start_ms":1.5,"every_minutes":30}""")));
        Assert.Null(ReminderIntervalSchedule.FromRaw(RT.Obj("""{"start_ms":1800000000000,"every_minutes":4}""")));
    }
}
