using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class BoardEdgeScrollTests
{
    const double W = 1000;

    [Theory]
    [InlineData(200)] [InlineData(500)] [InlineData(800)] [InlineData(-1)] [InlineData(1001)]
    public void NoScrollInTheMiddleOrOutside(double x) => Assert.Equal(0, BoardEdgeScroll.Velocity(x, W));

    [Fact]
    public void NoScrollWithoutViewport() => Assert.Equal(0, BoardEdgeScroll.Velocity(0, 0));

    [Fact]
    public void FullSpeedAtTheEdges()
    {
        Assert.Equal(-BoardEdgeScroll.MaxSpeed, BoardEdgeScroll.Velocity(0, W));
        Assert.Equal(BoardEdgeScroll.MaxSpeed, BoardEdgeScroll.Velocity(W, W));
    }

    [Fact]
    public void ZeroAtTheZoneBoundary()
    {
        Assert.Equal(0, BoardEdgeScroll.Velocity(BoardEdgeScroll.ZoneWidth, W));
        Assert.Equal(0, BoardEdgeScroll.Velocity(W - BoardEdgeScroll.ZoneWidth, W));
    }

    [Fact]
    public void ProportionalToDepth()
    {
        var z = BoardEdgeScroll.ZoneWidth;
        Assert.True(BoardEdgeScroll.Velocity(0.25 * z, W) < BoardEdgeScroll.Velocity(0.75 * z, W));
        Assert.True(BoardEdgeScroll.Velocity(W - 0.25 * z, W) > BoardEdgeScroll.Velocity(W - 0.75 * z, W));
        Assert.Equal(-BoardEdgeScroll.MaxSpeed / 2, BoardEdgeScroll.Velocity(z / 2, W), 6);
    }

    [Fact]
    public void ZoneIsCappedToAThirdOfANarrowViewport() => Assert.Equal(0, BoardEdgeScroll.Velocity(150, 300));

    [Theory]
    [InlineData(10, -50, 3000, 1000, 0)]
    [InlineData(1900, 500, 3000, 1000, 2000)]
    [InlineData(0, 50, 500, 1000, 0)]
    [InlineData(100, 50, 3000, 1000, 150)]
    public void OffsetStaysInsideTheContent(double current, double delta, double content, double viewport, double expected) =>
        Assert.Equal(expected, BoardEdgeScroll.Offset(current, delta, content, viewport));
}
