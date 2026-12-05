namespace Taskfold.Core;

/// <summary>
/// The facts shown on the Privacy screen (Swift <c>PrivacyFacts</c>), written once so every app says the same thing. Each statement is tied to how
/// the code behaves; the text is ported verbatim from the Mac and iOS apps. UNVERIFIED for Windows: items that name Apple technology
/// (Apple Intelligence, EventKit, LinkPresentation, Keychain, Apple Calendar) describe the Apple apps and need a product and legal review before the
/// Windows app shows them.
/// </summary>
public static class PrivacyFacts
{
    /// <summary>Where the data in an item lives.</summary>
    public enum Location { OnDevice, Syncs, OtherServices, None }

    /// <summary>The label shown beside an item.</summary>
    public static string Label(Location l) => l switch
    {
        Location.OnDevice => "On device", Location.Syncs => "Syncs to Taskfold", Location.OtherServices => "Other services", _ => "Not collected",
    };

    /// <summary>A name for an icon (the Apple symbol names used on the Mac); the caller maps them to its own icon set.</summary>
    public static string Symbol(Location l) => l switch
    {
        Location.OnDevice => "lock.fill", Location.Syncs => "icloud", Location.OtherServices => "network", _ => "eye.slash",
    };

    /// <summary>One statement block.</summary>
    public sealed record Item(string Id, string Title, Location Where, string Summary, IReadOnlyList<string> Points)
    {
        /// <summary>Read aloud as one element, so a screen reader hears the placement first.</summary>
        public string AccessibilityLabel => string.Join(" ", new[] { Title + ". " + Label(Where) + ".", Summary }.Concat(Points));
    }

    /// <summary>One thing the person can do about their data.</summary>
    public sealed record Control(string Id, string Title, string Detail);

    /// <summary>Screen identifier for UI tests.</summary>
    public const string ScreenIdentifier = "privacyScreen";
    /// <summary>Badge identifier for UI tests.</summary>
    public const string BadgeIdentifier = "onDeviceBadge";
    /// <summary>Screen title.</summary>
    public const string Title = "Privacy";
    /// <summary>Badge text.</summary>
    public const string BadgeLabel = "On-device";
    /// <summary>Badge accessibility text.</summary>
    public const string BadgeAccessibilityLabel = "On-device. Nothing leaves this device.";
    /// <summary>Footer.</summary>
    public const string Footer = "This summary describes how the app is built. It is not legal advice or a contract; the Taskfold privacy policy governs.";

    /// <summary>The intro line, naming the device ("this Mac", "this iPhone", "this iPad", "this device").</summary>
    public static string Intro(string deviceNoun) => $"Suggestions run on {deviceNoun}. Your tasks leave it only if you sign in to sync.";

    /// <summary>The items, with <paramref name="deviceNoun"/> in the sentences that name the device.</summary>
    public static IReadOnlyList<Item> Items(string deviceNoun) =>
    [
        new("ai", "AI suggestions", Location.OnDevice, $"Suggestions use Apple Intelligence on {deviceNoun}. Brain dump, step suggestions and rescheduling work without sending your words anywhere.",
        [
            "Without Apple Intelligence, simpler rules run instead.",
            "Tasks you accept are saved like any other, and sync only if you sign in.",
        ]),
        new("sync", "Your cloud workspace", Location.Syncs, "When you sign in, your workspace is stored on Taskfold’s server (hosted on Supabase) so it can sync across your devices.",
        [
            "Synced: tasks, projects, sections, labels, saved views and favorites, view order and preferences, This Evening and Someday planning, habits, reminder preferences, project templates, focus sessions, and your profile name and photo.",
            "In shared projects, comments and mentions are stored there too and are visible to the people in that project.",
            "Only if you choose them: files attached to tasks, voice comments you publish, and remote reminders, which register this device with Taskfold.",
            "Sync runs only while you are signed in to an account.",
        ]),
        new("local", "Local mode", Location.OnDevice, "Local mode keeps your workspace in a file on this device, without an account.",
        [
            "In local mode no sync runs, so your tasks are not uploaded.",
            "Signing in later does not upload your local tasks automatically.",
            "Features that need an account, such as project collaboration, are unavailable.",
            "Local mode doesn’t switch off optional features that contact other services directly, such as link titles, holiday calendars or a calendar you connect. They are listed below.",
        ]),
        new("calendar", "Calendar", Location.OnDevice, "Taskfold reads your calendars to show busy time when you plan your day or reschedule tasks. If you turn on Show time blocks in Calendar, it also writes your planned tasks to one calendar.",
        [
            "Apple Calendar events are read on this device through Apple’s EventKit, and only after you allow access.",
            "Calendar events are not part of the workspace data that syncs to Taskfold or of its backups, so they are not uploaded.",
            "If you connect Google Calendar or Outlook, Taskfold reads busy time directly from Google or Microsoft with read-only access. The sign-in token stays in this device’s Keychain and the data does not pass through Taskfold’s server.",
            "Show time blocks in Calendar is off until you switch it on. It then asks for full calendar access, because Taskfold reads back its own events to update and remove them.",
            "When it is on, each planned task that has a start time and a duration becomes an event in a calendar named Taskfold, or in a writable calendar you choose, for today and the next 13 days. The event title is the task title. Task notes are never copied.",
            "Those events then sync like any other event in that calendar, through the account it belongs to, such as iCloud, Google or Exchange. Taskfold does not send them to its own servers.",
            "Taskfold changes only events it created in that calendar, which it recognises by a marker in the event, and never your other events. Taskfold’s own events are left out of busy time.",
            "Turning it off asks whether to remove Taskfold’s events from the calendar.",
        ]),
        new("location", "Location", Location.OnDevice, "Places for location reminders are saved privately on the device that delivers the reminder.",
        [
            "A saved place (name, coordinates and radius) lives in a private file on the iPhone or iPad. It is kept out of tasks, widgets, templates, exported backups and shared captures.",
            "Reminders use the system’s arrive and leave triggers. The app asks for your current position once, when you use it while choosing a place.",
            "Searching for a place sends your search words to Apple’s maps search.",
            "Exception: if you choose to send a place draft from a Mac to your iPhone or iPad, its name, coordinates and radius are uploaded to your Taskfold account so your iPhone or iPad can collect it. Each draft has an expiry time.",
        ]),
        new("voice", "Voice and audio", Location.OnDevice, "Dictation is processed on this device.",
        [
            "Dictation, for example in Brain dump, requires on-device speech recognition. If a language can’t be recognised on the device, dictation is refused instead of using a server.",
            "Dictation audio is not saved or uploaded. Only the text appears in your draft.",
            "Voice comments on tasks start as private drafts on this device. If you publish one, the audio file is uploaded to Taskfold’s storage so people in that project can play it.",
        ]),
        new("analytics", "Analytics and tracking", Location.None, "No third-party analytics.",
        [
            "Taskfold includes no third-party analytics, advertising or crash-reporting SDK.",
            "The only third-party package in the project is AppAuth, used to connect Google Calendar and Outlook.",
        ]),
        new("links", "Link previews", Location.OtherServices, "Link titles are fetched only for links in your own tasks that aren’t shared.",
        [
            "For a link in a task you created, in a project that isn’t shared, Taskfold fetches the page title straight from that website using Apple’s LinkPresentation. The request does not go through Taskfold’s server, and the website can see it.",
            "Links in shared projects, or in tasks shared with you, are not fetched automatically. They show only the website name.",
            "Fetched titles are cached on this device.",
        ]),
        new("holidays", "Holiday calendars", Location.OtherServices, "Choosing a holiday calendar for a reminder asks a public holiday service for dates.",
        [
            "Taskfold requests the list of countries, or one country’s holidays for a year, from nagerholidays.com. The request names the country and year and contains no account details or task content.",
            "While a reminder skips a country’s holidays, Taskfold asks for the next year’s dates ahead of time, so the reminder keeps skipping them without another step.",
        ]),
    ];

    /// <summary>The three controls: export, use without an account, delete the account.</summary>
    public static IReadOnlyList<Control> Controls { get; } =
    [
        new("export", "Export your workspace", "Save a portable JSON copy of your workspace. Exported files contain your data, so keep them somewhere private."),
        new("local", "Use Taskfold without an account", "On the sign-in screen, choose the option to use Taskfold on this device. Your workspace then stays here and does not sync."),
        new("delete", "Delete your account", "Removes your tasks, projects and profile from Taskfold’s servers. This cannot be undone. Exports and copies on other devices are not erased."),
    ];

    /// <summary>One item by id, or null.</summary>
    public static Item? Find(string id, string deviceNoun) => Items(deviceNoun).FirstOrDefault(i => i.Id == id);
    /// <summary>One control by id.</summary>
    public static Control ControlById(string id) => Controls.First(c => c.Id == id);
}
