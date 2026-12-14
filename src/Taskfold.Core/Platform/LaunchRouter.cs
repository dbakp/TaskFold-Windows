namespace Taskfold.Core;

/// <summary>What one launch argument or link asks the running app to do.</summary>
public enum LaunchActionKind
{
    /// <summary>Open (a dialog for) quick add; <see cref="LaunchAction.Value"/> is the prefilled title, if any.</summary>
    QuickAdd,
    /// <summary>Finish Google sign-in; <see cref="LaunchAction.Value"/> is the full callback URL.</summary>
    CompleteGoogleSignIn,
    /// <summary>Open a task; Value is its id, Account the account the link was made under (null for an older link).</summary>
    OpenTask,
    /// <summary>Open a project; Value is its id.</summary>
    OpenProject,
    /// <summary>Show Today.</summary>
    GoToday,
    /// <summary>Show Inbox.</summary>
    GoInbox,
    /// <summary>Show Upcoming.</summary>
    GoUpcoming,
    /// <summary>Open Settings.</summary>
    OpenSettings,
    /// <summary>A toast button or body was activated; see <see cref="LaunchAction.Notification"/>.</summary>
    Notification,
    /// <summary>Open Search Everywhere.</summary>
    Search,
    /// <summary>Show every open task.</summary>
    GoAll,
    /// <summary>Show the calendar.</summary>
    GoCalendar,
    /// <summary>Open the focus window.</summary>
    OpenFocus,
    /// <summary>Open the project invitations.</summary>
    OpenInvitations,
    /// <summary>Open a label; Value is its id.</summary>
    OpenLabel,
    /// <summary>Open a saved view; Value is its id.</summary>
    OpenView,
}

/// <summary>One thing to do for a launch.</summary>
public sealed record LaunchAction(LaunchActionKind Kind, string? Value = null, NotificationAction? Notification = null, string? Account = null);

/// <summary>The window behaviour and the actions for one launch (the first one, or a second instance forwarding its arguments).</summary>
public sealed record LaunchPlan(bool ShowWindow, IReadOnlyList<LaunchAction> Actions)
{
    /// <summary>True for <c>--quit</c>: the installer asks a running Taskfold to end (closing its window only hides it to the tray).</summary>
    public bool Quit { get; init; }
}

/// <summary>Turns command-line arguments (own launch or forwarded by a second instance) into a plan. Pure.</summary>
public static class LaunchRouter
{
    /// <summary>The argument that asks a running instance to quit.</summary>
    public const string QuitFlag = "--quit";

    /// <summary>Plans a launch. An empty argument list (the user started the app again) just shows the window.</summary>
    public static LaunchPlan Plan(IEnumerable<string>? args)
    {
        var list = (args ?? Array.Empty<string>()).ToList();
        if (list.Any(a => a.Equals(QuitFlag, StringComparison.OrdinalIgnoreCase))) return new LaunchPlan(false, Array.Empty<LaunchAction>()) { Quit = true };
        var parsed = LaunchArguments.Parse(list);
        var actions = new List<LaunchAction>();
        var show = false;

        if (parsed.QuickAdd) actions.Add(new LaunchAction(LaunchActionKind.QuickAdd, parsed.QuickAddTitle));

        foreach (var raw in list)
        {
            if (TaskfoldLink.Parse(raw) is not { } link) continue;
            switch (link.Kind)
            {
                case TaskfoldLinkKind.AuthCallback:
                    actions.Add(new LaunchAction(LaunchActionKind.CompleteGoogleSignIn, Clean(raw)));
                    show = true;
                    break;
                case TaskfoldLinkKind.Task when link.Id is not null:
                    actions.Add(new LaunchAction(LaunchActionKind.OpenTask, link.Id, Account: link.Account)); show = true; break;
                case TaskfoldLinkKind.Project when link.Id is not null:
                    actions.Add(new LaunchAction(LaunchActionKind.OpenProject, link.Id)); show = true; break;
                case TaskfoldLinkKind.Today: actions.Add(new LaunchAction(LaunchActionKind.GoToday)); show = true; break;
                case TaskfoldLinkKind.Inbox: actions.Add(new LaunchAction(LaunchActionKind.GoInbox)); show = true; break;
                case TaskfoldLinkKind.Upcoming: actions.Add(new LaunchAction(LaunchActionKind.GoUpcoming)); show = true; break;
                case TaskfoldLinkKind.Settings: actions.Add(new LaunchAction(LaunchActionKind.OpenSettings)); show = true; break;
                case TaskfoldLinkKind.Search: actions.Add(new LaunchAction(LaunchActionKind.Search)); show = true; break;
                case TaskfoldLinkKind.All: actions.Add(new LaunchAction(LaunchActionKind.GoAll)); show = true; break;
                case TaskfoldLinkKind.Calendar: actions.Add(new LaunchAction(LaunchActionKind.GoCalendar)); show = true; break;
                case TaskfoldLinkKind.Focus: actions.Add(new LaunchAction(LaunchActionKind.OpenFocus)); show = true; break;
                case TaskfoldLinkKind.Invitations: actions.Add(new LaunchAction(LaunchActionKind.OpenInvitations)); show = true; break;
                case TaskfoldLinkKind.Label when link.Id is not null: actions.Add(new LaunchAction(LaunchActionKind.OpenLabel, link.Id)); show = true; break;
                case TaskfoldLinkKind.View when link.Id is not null: actions.Add(new LaunchAction(LaunchActionKind.OpenView, link.Id)); show = true; break;
                case TaskfoldLinkKind.Notification when link.Notification is { } n:
                    actions.Add(new LaunchAction(LaunchActionKind.Notification, Notification: n));
                    show |= n.Kind is NotificationActionKind.Open or NotificationActionKind.OpenFocus;
                    break;
                case TaskfoldLinkKind.Add or TaskfoldLinkKind.QuickAdd:
                    break; // covered by parsed.QuickAdd above
                default:
                    show = true; // an unknown or incomplete link: at least bring the app forward
                    break;
            }
        }

        // Started again by hand (no arguments) or by an unrecognised argument: bring the window forward.
        if (list.Count == 0) show = true;
        else if (actions.Count == 0 && !parsed.Background) show = true;
        return new LaunchPlan(show, actions);
    }

    static string Clean(string raw) => raw.Trim().Trim('"', '\'', '<', '>').Trim();
}

/// <summary>What opening a <c>taskfold://task/…</c> link should do, given who is signed in and whether the task is there.</summary>
public enum TaskLinkOutcome
{
    /// <summary>Open the task.</summary>
    Open,
    /// <summary>The link was made under another account: say so, open nothing.</summary>
    OtherAccount,
    /// <summary>No such task (deleted, or not shared with this account): say so.</summary>
    Missing,
}

/// <summary>The rule for opening a task link (the Mac's <c>allowsWidgetRecordLink</c>): a link scoped to another account never opens.</summary>
public static class TaskLinkAccess
{
    /// <summary>Decides what to do with a task link. A link with no account (an older one) is judged by whether the task exists alone.</summary>
    public static TaskLinkOutcome Decide(string? linkAccount, string currentAccount, bool taskExists)
    {
        if (!string.IsNullOrEmpty(linkAccount) && !string.Equals(linkAccount, currentAccount, StringComparison.OrdinalIgnoreCase)) return TaskLinkOutcome.OtherAccount;
        return taskExists ? TaskLinkOutcome.Open : TaskLinkOutcome.Missing;
    }
}
