using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class WeeklyReviewReminderTests
{
    static readonly TimeZoneInfo Zone = Civil.Zone("Europe/Copenhagen")!;

    static DateTimeOffset At(string day, string hhmm)
    {
        var p = hhmm.Split(':').Select(int.Parse).ToArray();
        return Civil.WallTime(Civil.Parse(day)!.Value, p[0], p[1], Zone)!.Value;
    }

    [Fact]
    public void DefaultsMatchTheMacAndKeysAreTheSame()
    {
        Assert.Equal(6, WeeklyReview.DefaultReminderWeekday);
        Assert.Equal(960, WeeklyReview.DefaultReminderMinutes);
        Assert.Equal("weeklyReviewReminder", WeeklyReviewReminder.EnabledKey);
        Assert.Equal("weeklyReviewReminderWeekday", WeeklyReviewReminder.WeekdayKey);
        Assert.Equal("weeklyReviewReminderMinutes", WeeklyReviewReminder.MinutesKey);
        Assert.Equal("taskfold.weekly-review", WeeklyReview.ReminderIdentifier);
    }

    [Fact]
    public void PreviousIsTheLatestOccurrenceAtOrBeforeNow()
    {
        // 2026-11-13 is a Friday.
        Assert.Equal(At("2026-11-13", "16:00"), WeeklyReviewReminder.Previous(At("2026-11-13", "16:00"), 6, 960, Zone));
        Assert.Equal(At("2026-11-13", "16:00"), WeeklyReviewReminder.Previous(At("2026-11-15", "10:00"), 6, 960, Zone));
        Assert.Equal(At("2026-11-06", "16:00"), WeeklyReviewReminder.Previous(At("2026-11-13", "15:59"), 6, 960, Zone));
        Assert.Null(WeeklyReviewReminder.Previous(At("2026-11-13", "16:00"), 9, 960, Zone));
        Assert.Null(WeeklyReviewReminder.Previous(At("2026-11-13", "16:00"), 6, 1440, Zone));
    }

    [Fact]
    public void FiresOnceWhenTheTimeHasJustPassed()
    {
        var shown = new HashSet<string>();
        var d = WeeklyReviewReminder.Evaluate(true, 6, 960, At("2026-11-13", "16:00"), Zone, shown.Contains);
        Assert.Equal(At("2026-11-13", "16:00"), d.Fire);
        Assert.Equal(At("2026-11-20", "16:00"), d.NextAt);
        shown.Add(WeeklyReviewReminder.Signature(d.Fire!.Value));
        Assert.Null(WeeklyReviewReminder.Evaluate(true, 6, 960, At("2026-11-13", "16:30"), Zone, shown.Contains).Fire);
    }

    [Fact]
    public void AMissedOccurrenceIsShownWithinTheGraceAndSkippedAfter()
    {
        Assert.NotNull(WeeklyReviewReminder.Evaluate(true, 6, 960, At("2026-11-13", "21:30"), Zone, _ => false).Fire);
        Assert.Null(WeeklyReviewReminder.Evaluate(true, 6, 960, At("2026-11-13", "22:30"), Zone, _ => false).Fire);
        Assert.Null(WeeklyReviewReminder.Evaluate(true, 6, 960, At("2026-11-14", "09:00"), Zone, _ => false).Fire);
    }

    [Fact]
    public void OffOrInvalidSchedulesNothing()
    {
        var off = WeeklyReviewReminder.Evaluate(false, 6, 960, At("2026-11-13", "16:00"), Zone, _ => false);
        Assert.Null(off.Fire); Assert.Null(off.NextAt);
        Assert.Null(WeeklyReviewReminder.Evaluate(true, 0, 960, At("2026-11-13", "16:00"), Zone, _ => false).NextAt);
    }

    [Fact]
    public void TheToastOpensTheReviewAndHasNoTaskButtons()
    {
        var request = new ToastRequest(ToastKind.WeeklyReview, WeeklyReview.ReminderIdentifier, null, WeeklyReviewReminder.Title, WeeklyReviewReminder.Body);
        var xml = ToastXml.Build(request, scheduled: true);
        Assert.Contains("action=weekly", xml);
        Assert.DoesNotContain("<actions", xml);
        Assert.DoesNotContain("scenario", xml);
        Assert.Equal("taskfold.weekly-review", request.Tag);
        Assert.Equal(NotificationActionKind.OpenWeeklyReview, NotificationAction.Parse("action=weekly")!.Kind);
    }
}
