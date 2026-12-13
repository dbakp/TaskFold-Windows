using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.App.Views.Settings;

namespace Taskfold.App.Platform;

/// <summary>
/// Looks up the latest GitHub release of the public repository. One anonymous GET, a generic User-Agent, nothing about the user or
/// their data is sent. Tests pass a fake <see cref="HttpMessageHandler"/>, so they never reach the network.
/// </summary>
public sealed class GitHubUpdateChecker : IUpdateChecker
{
    public const string LatestUrl = "https://api.github.com/repos/dbakp/TaskFold-Windows/releases/latest";
    public const string ReleasesPage = "https://github.com/dbakp/TaskFold-Windows/releases/latest";

    readonly HttpMessageHandler? _handler;
    readonly string _current;

    public GitHubUpdateChecker(string currentVersion, HttpMessageHandler? handler = null)
    {
        _current = currentVersion;
        _handler = handler;
    }

    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var client = _handler is null ? new HttpClient() : new HttpClient(_handler, disposeHandler: false);
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Taskfold-Windows");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var response = await client.GetAsync(LatestUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), _current);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Reads a releases/latest reply; null when it is a draft, a pre-release, malformed or not newer than <paramref name="current"/>.</summary>
    public static UpdateInfo? Parse(string json, string current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
        var tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (tag is null || !TryParseVersion(tag, out var latest) || !TryParseVersion(current, out var running)) return null;
        if (latest.CompareTo(running) <= 0) return null;
        var url = root.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        // Only ever offer a page on github.com.
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != "github.com") url = ReleasesPage;
        var notes = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
        return new UpdateInfo(latest.ToString(), url, string.IsNullOrWhiteSpace(notes) ? null : notes);
    }

    /// <summary>"v1.2.3", "1.2.3+abc" or "1.2.3.0" to a <see cref="Version"/> (major.minor.patch). Pre-release suffixes (-beta) are refused.</summary>
    public static bool TryParseVersion(string text, out Version version)
    {
        version = new Version(0, 0, 0);
        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        if (s.Contains('-')) return false;
        if (!Version.TryParse(s, out var v)) return false;
        version = new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        return true;
    }
}
