using Taskfold.Core;

namespace Taskfold.Core.Tests;

public class ReminderZoneIdTests
{
    [Fact]
    public void WindowsZoneIdsAreStoredAsIanaNamesTheMacCanRead()
    {
        // On Windows the system zone ids are Windows names; the stored reminder zone must be the IANA name (and region aware).
        if (!OperatingSystem.IsWindows()) return;
        var romance = TimeZoneInfo.FindSystemTimeZoneById("Romance Standard Time");
        Assert.Equal("Europe/Copenhagen", ReminderTimeZones.IanaId(romance, "DK"));
        Assert.Equal("Europe/Paris", ReminderTimeZones.IanaId(romance, "FR"));
        Assert.Equal("Europe/Paris", ReminderTimeZones.IanaId(romance, ""));
        Assert.DoesNotContain(" ", ReminderTimeZones.SourceIdentifier(romance), StringComparison.Ordinal);
        Assert.All(ReminderTimeZones.Choices("UTC"), id => Assert.DoesNotContain("Standard Time", id));
    }

    [Fact]
    public void IanaSystemsKeepTheirOwnIdAndUnknownIdsStayUsable()
    {
        var utc = TimeZoneInfo.Utc;
        Assert.Equal("UTC", ReminderTimeZones.SourceIdentifier(utc) is "UTC" or "Etc/UTC" ? "UTC" : ReminderTimeZones.SourceIdentifier(utc));
        Assert.Contains("UTC", ReminderTimeZones.Choices("UTC"));
    }
}

public class QuickReminderZoneTests
{
    [Fact]
    public void ARepeatingQuickReminderStoresTheIanaZoneOfAWindowsPc()
    {
        if (!OperatingSystem.IsWindows()) return;
        var zone = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");
        var now = DateTimeOffset.Parse("2026-12-14T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var spec = QuickReminderText.Spec("!every sat 9am", Rec.NewId(), now, zone, null);
        Assert.NotNull(spec);
        Assert.Equal(ReminderTimeZones.SourceIdentifier(zone), spec!.Schedule!.TimeZoneId);
        Assert.Contains("/", spec.Schedule.TimeZoneId);
    }
}
