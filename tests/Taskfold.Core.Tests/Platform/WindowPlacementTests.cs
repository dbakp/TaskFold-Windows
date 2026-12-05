using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests.Platform;

public class WindowPlacementTests
{
    static readonly ScreenArea Main = new(new PixelBox(0, 0, 1920, 1040), 1.0);
    static readonly ScreenArea Right = new(new PixelBox(1920, 0, 2560, 1400), 1.25);
    static readonly ScreenArea Left = new(new PixelBox(-1280, 100, 1280, 960), 1.0);

    static PlacementResult Resolve(WindowPlacement? saved, params ScreenArea[] screens)
        => WindowPlacementLogic.Resolve(saved, screens, 1380, 840, 820, 520);

    [Fact]
    public void NothingSavedUsesDefaultSizeAndLetsWindowsCentre()
    {
        var r = Resolve(null, Main);
        Assert.False(r.HasPosition);
        Assert.Equal(1380, r.Width); Assert.Equal(840, r.Height); Assert.False(r.Maximized);
    }

    [Fact]
    public void ValidPlacementIsKept()
    {
        var r = Resolve(new WindowPlacement(100, 80, 1200, 700, false), Main);
        Assert.True(r.HasPosition);
        Assert.Equal((100, 80), (r.X, r.Y));
        Assert.Equal((1200, 700), (r.Width, r.Height));
    }

    [Fact]
    public void MaximizedFlagSurvives()
        => Assert.True(Resolve(new WindowPlacement(100, 80, 1200, 700, true), Main).Maximized);

    [Fact]
    public void PositionOnAMonitorThatIsGoneIsIgnoredButSizeKept()
    {
        var r = Resolve(new WindowPlacement(2500, 100, 1300, 800, false), Main);
        Assert.False(r.HasPosition);
        Assert.Equal((1300, 800), (r.Width, r.Height));
    }

    [Fact]
    public void PositionOnASecondMonitorIsKept()
    {
        var r = Resolve(new WindowPlacement(2000, 50, 1300, 800, false, 1.25), Main, Right);
        Assert.True(r.HasPosition);
        Assert.Equal(2000, r.X);
    }

    [Fact]
    public void NegativeCoordinatesOnALeftMonitorAreValid()
    {
        var r = Resolve(new WindowPlacement(-1200, 150, 1000, 700, false), Main, Left);
        Assert.True(r.HasPosition);
        Assert.Equal(-1200, r.X);
    }

    [Fact]
    public void TitleBarAboveTheScreenIsRejected()
        => Assert.False(Resolve(new WindowPlacement(100, -400, 1200, 700, false), Main).HasPosition);

    [Fact]
    public void WindowMostlyOffScreenButTitleReachableIsKept()
    {
        var r = Resolve(new WindowPlacement(1500, 900, 1200, 700, false), Main);
        Assert.True(r.HasPosition);
    }

    [Fact]
    public void OnlyASliverVisibleIsRejected()
        => Assert.False(Resolve(new WindowPlacement(1890, 100, 1200, 700, false), Main).HasPosition);

    [Fact]
    public void WindowBelowTheWorkAreaIsRejected()
        => Assert.False(Resolve(new WindowPlacement(100, 1030, 1200, 700, false), Main).HasPosition);

    [Fact]
    public void SizeLargerThanTheScreenIsClamped()
    {
        var small = new ScreenArea(new PixelBox(0, 0, 1024, 728), 1.0);
        var r = Resolve(new WindowPlacement(0, 0, 1900, 1000, false), small);
        Assert.Equal(1024, r.Width); Assert.Equal(728, r.Height);
    }

    [Fact]
    public void HighDpiClampUsesDeviceIndependentUnits()
    {
        var r = Resolve(new WindowPlacement(0, 0, 5000, 3000, false, 2.0), new ScreenArea(new PixelBox(0, 0, 3840, 2100), 2.0));
        Assert.Equal(1920, r.Width); Assert.Equal(1050, r.Height);
    }

    [Theory]
    [InlineData(double.NaN, 700)]
    [InlineData(100, 700)]
    [InlineData(1200, -5)]
    [InlineData(1200, double.PositiveInfinity)]
    public void NonsenseSizeFallsBackToDefault(double w, double h)
    {
        var r = Resolve(new WindowPlacement(10, 10, w, h, false), Main);
        if (!double.IsFinite(w) || w < 820) Assert.Equal(1380, r.Width);
        if (!double.IsFinite(h) || h < 520) Assert.Equal(840, r.Height);
    }

    [Fact]
    public void NoScreensKnownKeepsEverything()
    {
        var r = Resolve(new WindowPlacement(5, 6, 1000, 700, true));
        Assert.Equal((5, 6), (r.X, r.Y)); Assert.True(r.Maximized);
    }

    [Fact]
    public void StoreRoundTrips()
    {
        var p = new WindowPlacement(-20, 30, 1111.5, 777, true, 1.5);
        Assert.Equal(p, WindowPlacementStore.FromJson(JsonNode.Parse(WindowPlacementStore.ToJson(p).ToJsonString())));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"x\":\"a\",\"y\":1,\"width\":2,\"height\":3}")]
    [InlineData("{\"x\":99999999,\"y\":1,\"width\":800,\"height\":600}")]
    public void StoreRejectsDamagedData(string json) => Assert.Null(WindowPlacementStore.FromJson(JsonNode.Parse(json)));

    [Fact]
    public void StoreRejectsNull() => Assert.Null(WindowPlacementStore.FromJson(null));

    [Fact]
    public void FlyoutAboveTheTaskbarClickKeepsInsideWorkArea()
    {
        var (x, y) = FlyoutPlacement.Place(1900, 1060, 360, 480, new PixelBox(0, 0, 1920, 1040));
        Assert.Equal(1920 - 360 - 12, x);
        Assert.Equal(1040 - 480 - 12, y); // the anchor sits on the taskbar, below the work area
    }

    [Fact]
    public void FlyoutForATopTrayOpensBelow()
    {
        var (x, y) = FlyoutPlacement.Place(500, 5, 360, 480, new PixelBox(0, 40, 1920, 1040));
        Assert.Equal(500 - 180, x);
        Assert.Equal(40 + 12, y); // below the anchor but never above the work area
    }

    [Fact]
    public void FlyoutTallerThanWorkAreaStaysAtTop()
    {
        var (_, y) = FlyoutPlacement.Place(100, 700, 300, 2000, new PixelBox(0, 0, 1000, 800));
        Assert.Equal(12, y);
    }
}
