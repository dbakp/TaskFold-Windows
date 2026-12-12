using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// Links in task titles and notes (Mac: Links.swift): the page-title cache, the rule for which pages may be fetched without a click,
/// and Open, Copy and Share. Until <see cref="UseNetwork"/> runs (the real app only) nothing is fetched, so previews and tests never
/// touch the network; they install a fake with <see cref="Install"/>.
/// </summary>
public static class LinkService
{
    sealed class OfflineFetcher : ILinkPageFetcher
    {
        public Task<LinkPage?> FetchAsync(string url, System.Threading.CancellationToken cancellation) => Task.FromResult<LinkPage?>(null);
    }

    /// <summary>The page titles. Offline until <see cref="UseNetwork"/>.</summary>
    public static LinkTitleCache Titles { get; private set; } = new(new OfflineFetcher());

    /// <summary>The links opened or shared (tests read it; the real app launches the browser).</summary>
    public static Action<string>? OpenOverride { get; set; }

    /// <summary>Fetch titles over http(s) and remember them in the cache folder.</summary>
    public static void UseNetwork(AppPaths paths)
    {
        var file = Path.Combine(paths.Cache, "link-titles.json");
        string? loaded = null;
        try { if (File.Exists(file)) loaded = File.ReadAllText(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        Titles = new LinkTitleCache(new HttpLinkPageFetcher(), loaded, text =>
        {
            Directory.CreateDirectory(paths.Cache);
            var temp = file + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, file, true);
        });
    }

    /// <summary>Replaces the cache (tests and previews pass one over a fake fetcher).</summary>
    public static void Install(LinkTitleCache cache) => Titles = cache;

    /// <summary>
    /// Page titles load on their own only for the current user's own tasks in projects that are not shared; for others the link's menu
    /// offers "Load page title" (so a shared task cannot make this PC visit an address by itself).
    /// </summary>
    public static bool MayAutoFetch(JsonObject? task)
    {
        if (task is null) return false;
        var host = AppHost.Current;
        var project = task.StrOr("project_id");
        var record = project.Length > 0 ? host.Find("projects", project) : null;
        var shared = LinkTitleRules.ProjectIsShared(project, record is not null, record is not null && MemberDirectory.IsShared(record, host.Snapshot, host.UserId));
        return LinkTitleRules.MayAutoFetch(task.StrOr("user_id"), host.UserId, shared);
    }

    /// <summary>Opens a link in the default browser (http and https only).</summary>
    public static async Task OpenAsync(Visual anchor, string url)
    {
        if (NoteMarkup.SafeUrl(url) is not { } safe) return;
        if (OpenOverride is not null) { OpenOverride(safe); return; }
        if (Uri.TryCreate(safe, UriKind.Absolute, out var uri) && TopLevel.GetTopLevel(anchor)?.Launcher is { } launcher) await launcher.LaunchUriAsync(uri);
    }

    /// <summary>Puts the address on the clipboard and says so.</summary>
    public static async Task CopyAsync(Visual anchor, string url)
    {
        if (TopLevel.GetTopLevel(anchor)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(url);
        Shell.Toast?.Invoke("Copied link");
    }

    /// <summary>
    /// Opens the Windows share sheet for the link (the unpackaged-app route through IDataTransferManagerInterop). When the sheet cannot be
    /// opened the link is copied instead and the strip says so.
    /// </summary>
    public static async Task ShareAsync(Visual anchor, string url)
    {
#if WINDOWS
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && TopLevel.GetTopLevel(anchor) is Window window && window.TryGetPlatformHandle()?.Handle is { } handle
            && Platform.WindowsShare.Show(handle, Titles.TitleFor(url) ?? "", url)) return;
#endif
        if (TopLevel.GetTopLevel(anchor)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(url);
        Shell.Toast?.Invoke("Sharing is not available here. Copied the link instead.");
    }
}
