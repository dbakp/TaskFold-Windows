namespace Taskfold.Core.Tests.Platform;

public class TrayTitleTests
{
    static NowNextItem Focus(string title, double remaining, bool paused = false) => NowNextItem.OfFocus(new NowNextFocus("t1", title, remaining, paused));
    static NowNextItem Next(string title, string? time = null, bool now = false) => NowNextItem.OfNext(new NowNextNext("t2", title, time, now));

    [Fact]
    public void FocusShowsTheTaskAndTimeLeft()
    {
        var text = TrayTitle.Tooltip(Focus("Write report", 18 * 60), "3 left today", true);
        Assert.Equal("Taskfold · ▸ Write report · 18m · 3 left today", text);
    }

    [Fact]
    public void PausedFocusSaysSo() => Assert.Contains("paused 12m", TrayTitle.Tooltip(Focus("Write report", 12 * 60, paused: true), "", true));

    [Fact]
    public void NextTaskShowsItsTime() => Assert.Equal("Taskfold · 15:00 Call Sam · 2 left today", TrayTitle.Tooltip(Next("Call Sam", "15:00"), "2 left today", true));

    [Fact]
    public void ClearDayOrSettingOffShowsTheCountOnly()
    {
        Assert.Equal("Taskfold · All clear for today", TrayTitle.Tooltip(NowNextItem.Clear, "All clear for today", true));
        Assert.Equal("Taskfold · 3 left today", TrayTitle.Tooltip(Focus("Write report", 600), "3 left today", false));
        Assert.Equal("Taskfold", TrayTitle.Tooltip(NowNextItem.Clear, "", true));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    [InlineData(300)]
    public void TooltipNeverExceedsTheWindowsLimit(int titleLength)
    {
        var title = new string('w', titleLength);
        foreach (var item in new[] { Focus(title, 5400), Focus(title, 30, paused: true), Next(title, "09:30", now: true), Next(title) })
            foreach (var count in new[] { "", "3 left today", new string('c', 200) })
                Assert.True(TrayTitle.Tooltip(item, count, true).Length <= TrayTitle.TooltipLimit);
    }

    [Fact]
    public void ALongCountLineGivesWayAndALongTitleIsCutFirst()
    {
        var text = TrayTitle.Tooltip(Focus(new string('x', 200), 600), "4 left today · 1 overdue", true);
        Assert.StartsWith("Taskfold · ▸ ", text);
        Assert.EndsWith("4 left today · 1 overdue", text);
        Assert.Contains("…", text);
    }

    [Fact]
    public void FitDoesNotSplitASurrogatePair()
    {
        var text = new string('a', TrayTitle.TooltipLimit - 2) + "😀😀";
        var fitted = TrayTitle.Fit(text);
        Assert.True(fitted.Length <= TrayTitle.TooltipLimit);
        Assert.False(char.IsHighSurrogate(fitted[^2]));
        Assert.EndsWith("…", fitted);
    }

    [Fact]
    public void HeaderLineMatchesTheSpokenSummary()
    {
        Assert.Equal("Focusing on Write report, 18m left", TrayTitle.Header(Focus("Write report", 18 * 60)));
        Assert.Equal("Next: Call Sam at 15:00", TrayTitle.Header(Next("Call Sam", "15:00")));
        Assert.Equal("Now: Standup at 09:30", TrayTitle.Header(Next("Standup", "09:30", now: true)));
        Assert.Null(TrayTitle.Header(NowNextItem.Clear));
    }
}
