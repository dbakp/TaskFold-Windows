using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Taskfold.Core;

/// <summary>What the user did with a notification.</summary>
public enum NotificationActionKind
{
    /// <summary>The notification body was clicked: open the task (or the app).</summary>
    Open,
    /// <summary>"Complete" button.</summary>
    Complete,
    /// <summary>"Remind me in …" button; <see cref="NotificationAction.Minutes"/> says how long.</summary>
    Snooze,
    /// <summary>"Move to tomorrow" button.</summary>
    MoveToTomorrow,
    /// <summary>The focus-finished toast was clicked: open the focus view.</summary>
    OpenFocus,
    /// <summary>The weekly review reminder was clicked: open the Weekly Review.</summary>
    OpenWeeklyReview,
}

/// <summary>A user action on a toast, round-tripped through the toast's <c>arguments</c> string.</summary>
/// <param name="Kind">The action.</param>
/// <param name="TaskId">The task the notification is about.</param>
/// <param name="ReminderId">The reminder spec id, when the notification came from a reminder.</param>
/// <param name="Minutes">Snooze length for <see cref="NotificationActionKind.Snooze"/>.</param>
public sealed record NotificationAction(NotificationActionKind Kind, string? TaskId = null, string? ReminderId = null, int? Minutes = null)
{
    private static readonly (NotificationActionKind Kind, string Name)[] names =
    {
        (NotificationActionKind.Open, "open"), (NotificationActionKind.Complete, "complete"),
        (NotificationActionKind.Snooze, "snooze"), (NotificationActionKind.MoveToTomorrow, "tomorrow"),
        (NotificationActionKind.OpenFocus, "focus"), (NotificationActionKind.OpenWeeklyReview, "weekly"),
    };

    /// <summary>Encodes as <c>action=complete&amp;task=&lt;id&gt;[&amp;reminder=…][&amp;minutes=…]</c>.</summary>
    public string ToArguments()
    {
        var sb = new StringBuilder("action=").Append(names.First(n => n.Kind == Kind).Name);
        if (!string.IsNullOrEmpty(TaskId)) sb.Append("&task=").Append(Uri.EscapeDataString(TaskId));
        if (!string.IsNullOrEmpty(ReminderId)) sb.Append("&reminder=").Append(Uri.EscapeDataString(ReminderId));
        if (Minutes is { } m) sb.Append("&minutes=").Append(m);
        return sb.ToString();
    }

    /// <summary>Decodes toast arguments (also accepts a full <c>taskfold://notify?…</c> URL); null when malformed.</summary>
    public static NotificationAction? Parse(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return null;
        var text = arguments.Trim();
        var q = text.IndexOf('?');
        if (q >= 0 && TaskfoldLink.IsTaskfoldUrl(text)) text = text[(q + 1)..];
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in TaskfoldLink.ParseQuery(text)) map[k] = v;
        if (!map.TryGetValue("action", out var name)) return null;
        var match = names.FirstOrDefault(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (match.Name is null) return null;
        int? minutes = null;
        if (map.TryGetValue("minutes", out var ms))
        {
            if (!int.TryParse(ms, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 1440) return null;
            minutes = parsed;
        }
        if (match.Kind == NotificationActionKind.Snooze && minutes is null) return null;
        string? Get(string k) => map.TryGetValue(k, out var v) && v.Length > 0 ? v : null;
        return new NotificationAction(match.Kind, Get("task"), Get("reminder"), minutes);
    }
}

/// <summary>Purpose of a toast.</summary>
public enum ToastKind
{
    /// <summary>A task reminder (persistent, with Complete / Snooze / Move to tomorrow buttons).</summary>
    Reminder,
    /// <summary>A focus session finished (plain, no buttons).</summary>
    FocusFinished,
    /// <summary>The weekly review reminder (plain, no buttons; the body opens the review).</summary>
    WeeklyReview,
}

/// <summary>How toast activation reaches the app.</summary>
public enum ToastActivation
{
    /// <summary>Foreground for toasts shown now, protocol for scheduled ones (they may outlive the process).</summary>
    Auto,
    /// <summary>Raises <c>Activated</c> in the running process only.</summary>
    Foreground,
    /// <summary>Launches <c>taskfold://notify?…</c> via the registered protocol, which the single instance forwards.</summary>
    Protocol,
}

/// <summary>Everything needed to render one toast.</summary>
/// <param name="Kind">Reminder or focus-finished.</param>
/// <param name="TaskId">Task id; part of the stable tag and the activation arguments.</param>
/// <param name="ReminderId">Reminder spec id; part of the stable tag (null for focus toasts).</param>
/// <param name="Title">First line (the task title).</param>
/// <param name="Body">Second line (e.g. the due time or project), optional.</param>
public sealed record ToastRequest(ToastKind Kind, string TaskId, string? ReminderId, string Title, string? Body = null)
{
    /// <summary>Minutes used by the snooze button.</summary>
    public int SnoozeMinutes { get; init; } = 60;
    /// <summary>Whether the toast plays no sound.</summary>
    public bool Silent { get; init; }
    /// <summary>Activation routing.</summary>
    public ToastActivation Activation { get; init; } = ToastActivation.Auto;
    /// <summary>The stable tag (task + reminder) so rescheduling replaces rather than duplicates.</summary>
    public string Tag => ToastTags.Tag(TaskId, ReminderId, Kind);
    /// <summary>The group (task) so every toast of a task can be removed together.</summary>
    public string Group => ToastTags.Group(TaskId);
}

/// <summary>Stable toast tag/group strings. WinRT limits both to 64 characters, and two UUIDs do not fit.</summary>
public static class ToastTags
{
    /// <summary>Longest tag or group WinRT accepts.</summary>
    public const int MaxLength = 64;

    /// <summary>Tag for a task's reminder (or focus-finished toast). Identical inputs always give identical output.</summary>
    public static string Tag(string taskId, string? reminderId, ToastKind kind = ToastKind.Reminder)
    {
        var raw = (kind == ToastKind.FocusFinished ? "focus:" : "") + taskId + (reminderId is null ? "" : ":" + reminderId);
        return raw.Length <= MaxLength ? raw : "h" + Digest(raw);
    }

    /// <summary>Group for a task.</summary>
    public static string Group(string taskId) => taskId.Length <= MaxLength ? taskId : "h" + Digest(taskId);

    private static string Digest(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32].ToLowerInvariant();
}

/// <summary>Builds toast XML (pure, so it is unit tested on every OS).</summary>
public static class ToastXml
{
    /// <summary>"1 minute", "15 minutes", "1 hour", "2 hours", "24 hours" (same as the Mac app).</summary>
    public static string SnoozeLabel(int minutes) =>
        minutes == 1 ? "1 minute" : minutes == 60 ? "1 hour" : minutes % 60 == 0 ? $"{minutes / 60} hours" : $"{minutes} minutes";

    /// <summary>Renders the toast XML for a request.</summary>
    /// <param name="request">What to show.</param>
    /// <param name="scheduled">True when the toast is scheduled for later (selects protocol activation under <see cref="ToastActivation.Auto"/>).</param>
    public static string Build(ToastRequest request, bool scheduled)
    {
        var protocol = request.Activation switch
        {
            ToastActivation.Protocol => true,
            ToastActivation.Foreground => false,
            _ => scheduled,
        };
        var activationType = protocol ? "protocol" : "foreground";
        string Args(NotificationAction a) => protocol ? "taskfold://notify?" + a.ToArguments() : a.ToArguments();

        var bodyAction = request.Kind == ToastKind.FocusFinished
            ? new NotificationAction(NotificationActionKind.OpenFocus, request.TaskId)
            : request.Kind == ToastKind.WeeklyReview
                ? new NotificationAction(NotificationActionKind.OpenWeeklyReview)
                : new NotificationAction(NotificationActionKind.Open, request.TaskId, request.ReminderId);

        var toast = new XElement("toast",
            new XAttribute("launch", Args(bodyAction)),
            new XAttribute("activationType", activationType));
        if (request.Kind == ToastKind.Reminder) toast.Add(new XAttribute("scenario", "reminder"));

        var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"), new XElement("text", Clean(request.Title)));
        if (!string.IsNullOrWhiteSpace(request.Body)) binding.Add(new XElement("text", Clean(request.Body)));
        toast.Add(new XElement("visual", binding));

        if (request.Kind == ToastKind.Reminder)
        {
            var minutes = Math.Clamp(request.SnoozeMinutes, 1, 1440);
            XElement Button(string label, NotificationAction a) => new("action",
                new XAttribute("content", label), new XAttribute("arguments", Args(a)), new XAttribute("activationType", activationType));
            toast.Add(new XElement("actions",
                Button("Complete", new NotificationAction(NotificationActionKind.Complete, request.TaskId, request.ReminderId)),
                Button("Remind me in " + SnoozeLabel(minutes), new NotificationAction(NotificationActionKind.Snooze, request.TaskId, request.ReminderId, minutes)),
                Button("Move to tomorrow", new NotificationAction(NotificationActionKind.MoveToTomorrow, request.TaskId, request.ReminderId))));
        }
        if (request.Silent) toast.Add(new XElement("audio", new XAttribute("silent", "true")));

        return toast.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Strips characters that are not legal in XML 1.0 (XElement would throw on them).</summary>
    internal static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { sb.Append(c).Append(text[++i]); continue; }
            if (XmlConvert.IsXmlChar(c)) sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>Shows and schedules desktop notifications.</summary>
public interface INotifier
{
    /// <summary>Raised when the user clicks a notification or one of its buttons while the app runs. Not guaranteed on the UI thread.</summary>
    event Action<NotificationAction>? Activated;
    /// <summary>Shows a toast now, replacing any toast with the same tag.</summary>
    void Show(ToastRequest request);
    /// <summary>Schedules a toast for <paramref name="at"/>, replacing any scheduled toast with the same tag. Past times show immediately.</summary>
    void Schedule(ToastRequest request, DateTimeOffset at);
    /// <summary>Removes the scheduled and delivered toast with this tag.</summary>
    void Cancel(string tag);
    /// <summary>Removes every scheduled and delivered toast of a task.</summary>
    void CancelTask(string taskId);
    /// <summary>Removes every scheduled and delivered toast.</summary>
    void CancelAll();
}

/// <summary>Fallback notifier for non-Windows hosts: writes to the console and keeps an in-memory schedule (useful in tests).</summary>
public sealed class ConsoleNotifier : INotifier
{
    private readonly Action<string> log;
    private readonly Dictionary<string, (ToastRequest Request, DateTimeOffset At)> scheduled = new();

    /// <summary>Creates a notifier logging via <paramref name="log"/> (default <see cref="Console.WriteLine(string)"/>).</summary>
    public ConsoleNotifier(Action<string>? log = null) => this.log = log ?? Console.WriteLine;

    /// <inheritdoc />
    public event Action<NotificationAction>? Activated;

    /// <summary>The currently scheduled toasts by tag.</summary>
    public IReadOnlyDictionary<string, (ToastRequest Request, DateTimeOffset At)> Scheduled => scheduled;

    /// <summary>Simulates the user pressing an action (for tests and previews).</summary>
    public void Raise(NotificationAction action) => Activated?.Invoke(action);

    /// <inheritdoc />
    public void Show(ToastRequest request) => log($"[toast] {request.Title}");
    /// <inheritdoc />
    public void Schedule(ToastRequest request, DateTimeOffset at) { scheduled[request.Tag] = (request, at); log($"[toast scheduled {at:u}] {request.Title}"); }
    /// <inheritdoc />
    public void Cancel(string tag) => scheduled.Remove(tag);
    /// <inheritdoc />
    public void CancelTask(string taskId)
    {
        foreach (var tag in scheduled.Where(p => p.Value.Request.TaskId == taskId).Select(p => p.Key).ToList()) scheduled.Remove(tag);
    }
    /// <inheritdoc />
    public void CancelAll() => scheduled.Clear();
}
