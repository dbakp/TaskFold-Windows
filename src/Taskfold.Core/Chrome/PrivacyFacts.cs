namespace Taskfold.Core;

/// <summary>
/// The facts on the Privacy screen, written once. Each statement is tied to what the Windows app does today; the Mac wording is
/// kept where it applies and left out where this app has no such feature.
/// </summary>
public static class PrivacyFacts
{
    /// <summary>Where the data in an item lives.</summary>
    public enum Location { OnDevice, Syncs, OtherServices, None }

    /// <summary>One topic.</summary>
    public sealed record Item(string Id, string Title, Location Where, string Summary, IReadOnlyList<string> Points);

    /// <summary>One control the user has.</summary>
    public sealed record Control(string Id, string Title, string Detail);

    /// <summary>Badge text of a location.</summary>
    public static string Label(Location l) => l switch { Location.OnDevice => "On device", Location.Syncs => "Syncs to Taskfold", Location.OtherServices => "Other services", _ => "Not collected" };

    /// <summary>Opening line.</summary>
    public const string Intro = "Suggestions run on this PC. Your tasks leave it only if you sign in to sync.";
    /// <summary>Closing line.</summary>
    public const string Footer = "This summary describes how the app is built. It is not legal advice or a contract; the Taskfold privacy policy governs.";

    /// <summary>The topics.</summary>
    public static readonly IReadOnlyList<Item> Items =
    [
        new("ai", "Suggestions", Location.OnDevice, "Brain dump, step suggestions and rescheduling use simple rules that run on this PC.",
            ["Nothing you type there is sent anywhere.", "Tasks you accept are saved like any other, and sync only if you sign in."]),
        new("sync", "Your cloud workspace", Location.Syncs, "When you sign in, your workspace is stored on Taskfold’s server (hosted on Supabase) so it can sync across your devices.",
            ["Synced: tasks, projects, sections, labels, saved views and favorites, view order and preferences, This Evening and Someday planning, habits, reminder preferences, project templates, focus sessions, and your profile name and photo.",
             "In shared projects, comments and mentions are stored there too and are visible to the people in that project.",
             "Sync runs only while you are signed in to an account."]),
        new("local", "Local mode", Location.OnDevice, "Local mode keeps your workspace in a file on this PC, without an account.",
            ["In local mode no sync runs, so your tasks are not uploaded.",
             "When you sign in later, Taskfold asks whether to bring your local tasks into the account. Nothing is uploaded unless you say yes.",
             "Features that need an account, such as project collaboration, are unavailable."]),
        new("analytics", "Analytics and tracking", Location.None, "No third-party analytics.",
            ["Taskfold includes no third-party analytics, advertising or crash-reporting SDK."]),
        new("holidays", "Holiday calendars", Location.OtherServices, "Choosing a holiday calendar for a reminder asks a public holiday service for dates.",
            ["Taskfold requests the list of countries, or one country’s holidays for a year, from nagerholidays.com. The request names the country and year and contains no account details or task content."]),
    ];

    /// <summary>The user's controls.</summary>
    public static readonly IReadOnlyList<Control> Controls =
    [
        new("export", "Export your workspace", "Save a portable JSON copy of your workspace. Exported files contain your data, so keep them somewhere private."),
        new("local", "Use Taskfold without an account", "On the sign-in screen, choose the option to use Taskfold on this PC. Your workspace then stays here and does not sync."),
        new("delete", "Delete your account", "Removes your tasks, projects and profile from Taskfold’s servers. This cannot be undone. Exports and copies on other devices are not erased."),
    ];
}
