using Taskfold.Core;

namespace Taskfold.Core.Tests.Views;

public class TimeGridGeometryTests
{
    const double H = 60; // one pixel per minute

    [Theory]
    [InlineData(7, 0)] [InlineData(8, 15)] [InlineData(22, 15)] [InlineData(23, 30)] [InlineData(37.4, 30)]
    public void Snap_rounds_to_quarter_hours(double minute, int expected) => Assert.Equal(expected, TimeGridGeometry.Snap(minute));

    [Fact]
    public void MinuteAt_and_YOf_round_trip_and_clamp()
    {
        Assert.Equal(90, TimeGridGeometry.MinuteAt(135, 90));
        Assert.Equal(135, TimeGridGeometry.YOf(90, 90));
        Assert.Equal(0, TimeGridGeometry.MinuteAt(-20, H));
        Assert.Equal(1440, TimeGridGeometry.MinuteAt(99999, H));
    }

    [Fact]
    public void MovedStart_snaps_and_stays_inside_the_day()
    {
        Assert.Equal(600, TimeGridGeometry.MovedStart(570, 45, 29, H)); // 570+29 = 599 -> 600
        Assert.Equal(0, TimeGridGeometry.MovedStart(30, 60, -500, H));
        Assert.Equal(1440 - 60, TimeGridGeometry.MovedStart(1300, 60, 500, H));
        Assert.Equal(1440 - 15, TimeGridGeometry.MovedStart(1300, 0, 500, H)); // no estimate counts as the minimum length
    }

    [Fact]
    public void ResizedLength_snaps_has_a_minimum_and_stops_at_midnight()
    {
        Assert.Equal(75, TimeGridGeometry.ResizedLength(540, 60, 14, H));
        Assert.Equal(15, TimeGridGeometry.ResizedLength(540, 60, -200, H));
        Assert.Equal(1440 - 1380, TimeGridGeometry.ResizedLength(1380, 30, 300, H));
    }

    [Fact]
    public void DraggedSlot_click_gives_default_length_and_drag_gives_range()
    {
        Assert.Equal((600, 30), TimeGridGeometry.DraggedSlot(611, 612, H));
        Assert.Equal((600, 90), TimeGridGeometry.DraggedSlot(603, 690, H));
        Assert.Equal((600, 90), TimeGridGeometry.DraggedSlot(690, 603, H)); // upward drag
        Assert.Equal((1425, 15), TimeGridGeometry.DraggedSlot(1439, 1440, H));
    }

    [Theory]
    [InlineData(10, 40, 440, 5, 0)] [InlineData(41, 40, 440, 5, 0)] [InlineData(41 + 80, 40, 440, 5, 1)]
    [InlineData(5000, 40, 440, 5, 4)] [InlineData(0, 40, 440, 5, 0)] [InlineData(200, 40, 440, 1, 0)]
    public void DayIndexAt_picks_the_column(double x, double gutter, double total, int days, int expected)
        => Assert.Equal(expected, TimeGridGeometry.DayIndexAt(x, gutter, total, days));

    [Fact]
    public void LaneRect_divides_the_column()
    {
        var (x0, w0) = TimeGridGeometry.LaneRect(0, 2, 200);
        var (x1, w1) = TimeGridGeometry.LaneRect(1, 2, 200);
        Assert.Equal(3, x0);
        Assert.True(x1 > x0 + w0 - 0.01 && x1 + w1 <= 197 + 0.01);
        Assert.Equal(w0, w1);
        Assert.Equal((3, 192), TimeGridGeometry.LaneRect(0, 1, 200));
    }

    [Fact]
    public void InstantOf_uses_the_wall_clock_of_the_zone()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("UTC");
        var at = TimeGridGeometry.InstantOf(new DateOnly(2026, 12, 5), 9 * 60 + 45, zone);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 9, 45, 0, TimeSpan.Zero), at);
    }

    [Theory]
    [InlineData(0, 0)] [InlineData(1, 1)] [InlineData(2, 2)] [InlineData(3, 3)] [InlineData(5, 3)] [InlineData(6, 4)] [InlineData(40, 4)]
    public void LoadLevel_buckets(int open, int level) => Assert.Equal(level, TimeGridGeometry.LoadLevel(open));

    [Fact]
    public void Span_labels()
    {
        Assert.Equal("9:30 – 10:15", TimeGridGeometry.Span(570, 45));
        Assert.Equal("9:30", TimeGridGeometry.Span(570, null));
    }
}
