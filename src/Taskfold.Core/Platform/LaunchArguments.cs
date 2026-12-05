namespace Taskfold.Core;

/// <summary>The meaning of a command line (first launch or arguments forwarded from a second launch).</summary>
public sealed record LaunchArguments
{
    /// <summary><c>--background</c>: started at sign-in, stay in the tray without showing the main window.</summary>
    public bool Background { get; init; }
    /// <summary><c>--quick-add</c> (or a <c>taskfold://quick-add</c> / <c>taskfold://add</c> link): show the quick-add window.</summary>
    public bool QuickAdd { get; init; }
    /// <summary>Pre-filled title for quick add, when given via <c>--quick-add "text"</c> or <c>taskfold://add?title=</c>.</summary>
    public string? QuickAddTitle { get; init; }
    /// <summary>Every <c>taskfold://</c> link found in the arguments.</summary>
    public IReadOnlyList<TaskfoldLink> Links { get; init; } = Array.Empty<TaskfoldLink>();
    /// <summary>True when the arguments only ask to surface the app (nothing else to do but show the main window).</summary>
    public bool JustActivate => !Background && !QuickAdd && Links.Count == 0;

    /// <summary>Parses raw arguments; unknown arguments are ignored.</summary>
    public static LaunchArguments Parse(IEnumerable<string>? args)
    {
        var list = (args ?? Array.Empty<string>()).ToList();
        var links = new List<TaskfoldLink>();
        bool background = false, quick = false;
        string? title = null;
        for (var i = 0; i < list.Count; i++)
        {
            var a = list[i];
            if (a.Equals("--background", StringComparison.OrdinalIgnoreCase)) background = true;
            else if (a.Equals("--quick-add", StringComparison.OrdinalIgnoreCase))
            {
                quick = true;
                if (i + 1 < list.Count && !list[i + 1].StartsWith('-') && !TaskfoldLink.IsTaskfoldUrl(list[i + 1])) title = list[++i];
            }
            else if (TaskfoldLink.Parse(a) is { } link)
            {
                links.Add(link);
                if (link.Kind is TaskfoldLinkKind.Add) { quick = true; title ??= link.Title; }
                else if (link.Kind is TaskfoldLinkKind.QuickAdd) quick = true;
            }
        }
        return new LaunchArguments { Background = background, QuickAdd = quick, QuickAddTitle = title, Links = links };
    }
}
