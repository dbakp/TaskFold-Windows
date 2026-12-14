namespace Taskfold.Core;

/// <summary>What a <c>taskfold://</c> link asks the app to do.</summary>
public enum TaskfoldLinkKind
{
    /// <summary>A <c>taskfold://</c> link the app does not understand (just bring the window forward).</summary>
    Unknown,
    /// <summary><c>taskfold://auth/callback?code=…&amp;error=…</c> (OAuth/PKCE redirect).</summary>
    AuthCallback,
    /// <summary><c>taskfold://task/&lt;id&gt;</c>.</summary>
    Task,
    /// <summary><c>taskfold://project/&lt;id&gt;</c>.</summary>
    Project,
    /// <summary><c>taskfold://add?title=…</c> (opens quick add pre-filled).</summary>
    Add,
    /// <summary><c>taskfold://quick-add</c> (opens quick add empty).</summary>
    QuickAdd,
    /// <summary><c>taskfold://today</c>.</summary>
    Today,
    /// <summary><c>taskfold://inbox</c>.</summary>
    Inbox,
    /// <summary><c>taskfold://upcoming</c>.</summary>
    Upcoming,
    /// <summary><c>taskfold://settings</c>.</summary>
    Settings,
    /// <summary><c>taskfold://search</c> (opens Search Everywhere).</summary>
    Search,
    /// <summary><c>taskfold://all</c> (every open task).</summary>
    All,
    /// <summary><c>taskfold://calendar</c>.</summary>
    Calendar,
    /// <summary><c>taskfold://focus</c> (opens the focus window).</summary>
    Focus,
    /// <summary><c>taskfold://invitations</c> (project invitations).</summary>
    Invitations,
    /// <summary><c>taskfold://label/&lt;id&gt;</c>.</summary>
    Label,
    /// <summary><c>taskfold://view/&lt;id&gt;</c> (a saved view or filter).</summary>
    View,
    /// <summary><c>taskfold://notify?action=…</c>, a toast button pressed while the app was not the activation target.</summary>
    Notification,
}

/// <summary>A parsed <c>taskfold://</c> URL. Use <see cref="Parse"/>; it never throws.</summary>
public sealed record TaskfoldLink
{
    /// <summary>The URL scheme without the colon.</summary>
    public const string Scheme = "taskfold";

    /// <summary>What the link asks for.</summary>
    public TaskfoldLinkKind Kind { get; init; }
    /// <summary>Task or project id for <see cref="TaskfoldLinkKind.Task"/> / <see cref="TaskfoldLinkKind.Project"/>.</summary>
    public string? Id { get; init; }
    /// <summary>OAuth authorization code of an auth callback.</summary>
    public string? Code { get; init; }
    /// <summary>OAuth error code of an auth callback.</summary>
    public string? Error { get; init; }
    /// <summary>OAuth error description of an auth callback.</summary>
    public string? ErrorDescription { get; init; }
    /// <summary>OAuth <c>state</c> parameter of an auth callback.</summary>
    public string? State { get; init; }
    /// <summary>Title for <see cref="TaskfoldLinkKind.Add"/>.</summary>
    public string? Title { get; init; }
    /// <summary>The toast action of a <see cref="TaskfoldLinkKind.Notification"/> link.</summary>
    public NotificationAction? Notification { get; init; }
    /// <summary>All query (and fragment) parameters, decoded, keys case-insensitive.</summary>
    public IReadOnlyDictionary<string, string> Query { get; init; } = new Dictionary<string, string>();

    /// <summary>Quick check whether text looks like a <c>taskfold:</c> URL.</summary>
    public static bool IsTaskfoldUrl(string? text) =>
        text is not null && Trim(text).StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses a <c>taskfold://</c> URL; null when the text is not a taskfold URL at all.</summary>
    public static TaskfoldLink? Parse(string? text)
    {
        if (text is null || !IsTaskfoldUrl(text)) return null;
        var rest = Trim(text)[(Scheme.Length + 1)..];
        if (rest.StartsWith("//", StringComparison.Ordinal)) rest = rest[2..];
        rest = rest.TrimStart('/');

        string fragment = "";
        var hash = rest.IndexOf('#');
        if (hash >= 0) { fragment = rest[(hash + 1)..]; rest = rest[..hash]; }
        string queryText = "";
        var q = rest.IndexOf('?');
        if (q >= 0) { queryText = rest[(q + 1)..]; rest = rest[..q]; }

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Fragment first so an explicit query value wins (Supabase implicit flow puts tokens in the fragment).
        foreach (var (k, v) in ParseQuery(fragment)) query[k] = v;
        foreach (var (k, v) in ParseQuery(queryText)) query[k] = v;

        var segments = rest.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => Unescape(p, plusIsSpace: false)).ToArray();
        var head = segments.Length > 0 ? segments[0].ToLowerInvariant() : "";
        string? Get(string key) => query.TryGetValue(key, out var v) && v.Length > 0 ? v : null;

        var link = new TaskfoldLink { Query = query };
        switch (head)
        {
            case "auth" when segments.Length >= 2 && segments[1].Equals("callback", StringComparison.OrdinalIgnoreCase):
                return link with
                {
                    Kind = TaskfoldLinkKind.AuthCallback,
                    Code = Get("code"), Error = Get("error"),
                    ErrorDescription = Get("error_description"), State = Get("state"),
                };
            case "task" when segments.Length >= 2 && segments[1].Length > 0:
                return link with { Kind = TaskfoldLinkKind.Task, Id = segments[1] };
            case "project" when segments.Length >= 2 && segments[1].Length > 0:
                return link with { Kind = TaskfoldLinkKind.Project, Id = segments[1] };
            case "add":
                return link with { Kind = TaskfoldLinkKind.Add, Title = Get("title") };
            case "quick-add" or "quickadd":
                return link with { Kind = TaskfoldLinkKind.QuickAdd };
            case "today": return link with { Kind = TaskfoldLinkKind.Today };
            case "inbox": return link with { Kind = TaskfoldLinkKind.Inbox };
            case "upcoming": return link with { Kind = TaskfoldLinkKind.Upcoming };
            case "settings": return link with { Kind = TaskfoldLinkKind.Settings };
            case "search": return link with { Kind = TaskfoldLinkKind.Search };
            case "all": return link with { Kind = TaskfoldLinkKind.All };
            case "calendar": return link with { Kind = TaskfoldLinkKind.Calendar };
            case "focus": return link with { Kind = TaskfoldLinkKind.Focus };
            case "invitations": return link with { Kind = TaskfoldLinkKind.Invitations };
            case "label" when segments.Length >= 2 && segments[1].Length > 0:
                return link with { Kind = TaskfoldLinkKind.Label, Id = segments[1] };
            case "view" when segments.Length >= 2 && segments[1].Length > 0:
                return link with { Kind = TaskfoldLinkKind.View, Id = segments[1] };
            case "notify":
            {
                var action = NotificationAction.Parse(queryText);
                return action is null ? link with { Kind = TaskfoldLinkKind.Unknown }
                                      : link with { Kind = TaskfoldLinkKind.Notification, Notification = action };
            }
            default:
                return link with { Kind = TaskfoldLinkKind.Unknown };
        }
    }

    /// <summary>
    /// Builds the URL for a link to a task, the Mac's format: <c>taskfold://task/&lt;id&gt;?account=&lt;account id&gt;</c>. The account scopes the link, so
    /// one opened under another sign-in is refused instead of showing a stranger's task (see <see cref="TaskLinkAccess"/>). Without an account the query is left out.
    /// </summary>
    public static string ForTask(string id, string? account = null)
        => $"{Scheme}://task/{Uri.EscapeDataString(id)}" + (string.IsNullOrEmpty(account) ? "" : "?account=" + Uri.EscapeDataString(account));

    /// <summary>The account a link was made under (<c>?account=</c>); null when the link carries none.</summary>
    public string? Account => Query.TryGetValue("account", out var v) && v.Length > 0 ? v : null;
    /// <summary>Builds the URL for a link to a project.</summary>
    public static string ForProject(string id) => $"{Scheme}://project/{Uri.EscapeDataString(id)}";
    /// <summary>The URL that opens the Today view.</summary>
    public const string TodayUrl = Scheme + "://today";
    /// <summary>The URL that opens quick add.</summary>
    public const string QuickAddUrl = Scheme + "://quick-add";
    /// <summary>The URL that opens Inbox.</summary>
    public const string InboxUrl = Scheme + "://inbox";
    /// <summary>The URL that opens Search Everywhere.</summary>
    public const string SearchUrl = Scheme + "://search";
    /// <summary>The URL that opens Upcoming.</summary>
    public const string UpcomingUrl = Scheme + "://upcoming";
    /// <summary>The URL that opens the Calendar.</summary>
    public const string CalendarUrl = Scheme + "://calendar";
    /// <summary>The URL that opens the focus window.</summary>
    public const string FocusUrl = Scheme + "://focus";
    /// <summary>Builds the URL for a label.</summary>
    public static string ForLabel(string id) => $"{Scheme}://label/{Uri.EscapeDataString(id)}";
    /// <summary>Builds the URL for a saved view.</summary>
    public static string ForView(string id) => $"{Scheme}://view/{Uri.EscapeDataString(id)}";

    /// <summary>Decodes an <c>a=b&amp;c=d</c> string (also used for toast arguments).</summary>
    internal static IEnumerable<(string Key, string Value)> ParseQuery(string text)
    {
        foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Unescape(eq >= 0 ? pair[..eq] : pair);
            var value = eq >= 0 ? Unescape(pair[(eq + 1)..]) : "";
            if (key.Length > 0) yield return (key, value);
        }
    }

    private static string Unescape(string s, bool plusIsSpace = true)
    {
        try { return Uri.UnescapeDataString(plusIsSpace ? s.Replace('+', ' ') : s); }
        catch (UriFormatException) { return s; }
    }

    private static string Trim(string s) => s.Trim().Trim('"', '\'', '<', '>').Trim();
}
