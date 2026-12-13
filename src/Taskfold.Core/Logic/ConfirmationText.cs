namespace Taskfold.Core;

/// <summary>
/// The words of the confirmation strip, as on the Mac: they name the task and where it went
/// ("Completed “Write report”", "Moved to Tomorrow", "Moved 3 tasks to Work", "Deleted “X”").
/// A long title is cut at the tail so the strip stays one line.
/// </summary>
public static class ConfirmationText
{
    /// <summary>The longest title shown in the strip before it is cut with an ellipsis.</summary>
    public const int TitleLimit = 36;

    /// <summary>“Title” in curly quotes, cut at the tail when long; an empty title reads "Untitled task".</summary>
    public static string Quoted(string? title)
    {
        var text = (title ?? "").Trim();
        if (text.Length == 0) return "Untitled task";
        if (text.Length > TitleLimit) text = text[..(TitleLimit - 1)].TrimEnd() + "…";
        return "“" + text + "”";
    }

    static string Count(int n) => n == 1 ? "1 task" : $"{n} tasks";

    /// <summary>"Completed “X”" or "Completed 3 tasks".</summary>
    public static string Completed(IReadOnlyList<string> titles) => Verb("Completed", titles);

    /// <summary>"Reopened “X”" or "Reopened 3 tasks".</summary>
    public static string Reopened(IReadOnlyList<string> titles) => Verb("Reopened", titles);

    /// <summary>"Deleted “X”" or "Deleted 3 tasks".</summary>
    public static string Deleted(IReadOnlyList<string> titles) => Verb("Deleted", titles);

    /// <summary>"Duplicated “X”" or "Duplicated 3 tasks".</summary>
    public static string Duplicated(IReadOnlyList<string> titles) => Verb("Duplicated", titles);

    /// <summary>"Added “X”".</summary>
    public static string Added(string title) => "Added " + Quoted(title);

    /// <summary>"Added to Today" (the quick add in the tray and the pop-up).</summary>
    public static string AddedTo(string destination) => "Added to " + destination;

    /// <summary>"Moved to Tomorrow" / "Moved 3 tasks to Work": the destination is a day word or a project name.</summary>
    public static string MovedTo(int count, string destination)
        => count <= 1 ? "Moved to " + destination : $"Moved {count} tasks to {destination}";

    /// <summary>"Removed date" / "Removed dates".</summary>
    public static string RemovedDates(int count) => count <= 1 ? "Removed date" : "Removed dates";

    /// <summary>"Priority 2 set" / "Priority cleared".</summary>
    public static string Priority(int priority) => priority >= 4 ? "Priority cleared" : $"Priority {priority} set";

    static string Verb(string verb, IReadOnlyList<string> titles)
        => titles.Count == 1 ? verb + " " + Quoted(titles[0]) : $"{verb} {Count(titles.Count)}";
}
