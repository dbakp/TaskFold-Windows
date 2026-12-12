using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>What a fetched page gives back. Only the title is read: no images, scripts, styles or other resources.</summary>
/// <param name="Title">The cleaned page title.</param>
public sealed record LinkPage(string Title);

/// <summary>Reads the title of a web page. The app uses <see cref="HttpLinkPageFetcher"/>; tests use a fake.</summary>
public interface ILinkPageFetcher
{
    /// <summary>The page at <paramref name="url"/>, or null when it could not be read (not a web page, too slow, too large, refused).</summary>
    Task<LinkPage?> FetchAsync(string url, CancellationToken cancellation);
}

/// <summary>Pure rules behind link titles (Mac: ClientHardening): what may be fetched, how a title is cleaned and how a link reads.</summary>
public static class LinkTitleRules
{
    /// <summary>A stored title is cut to this many characters (with an ellipsis).</summary>
    public const int MaximumStoredTitle = 70;
    /// <summary>A shown title is cut to this many characters (with an ellipsis).</summary>
    public const int MaximumShownTitle = 60;

    static readonly HashSet<int> Blocked = new() { 0x061C, 0x200E, 0x200F, 0x2028, 0x2029, 0x202A, 0x202B, 0x202C, 0x202D, 0x202E, 0x2066, 0x2067, 0x2068, 0x2069, 0xFEFF };

    /// <summary>A fetched title is untrusted text: drop control and bidirectional-override characters, turn any whitespace into one space.</summary>
    public static string? SanitizeTitle(string? title)
    {
        if (title is null) return null;
        var cleaned = new StringBuilder();
        foreach (var rune in title.EnumerateRunes())
        {
            if (Blocked.Contains(rune.Value)) continue;
            if (Rune.IsWhiteSpace(rune)) cleaned.Append(' ');
            else if (!Rune.IsControl(rune)) cleaned.Append(rune.ToString());
        }
        var collapsed = string.Join(' ', cleaned.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length == 0 ? null : collapsed;
    }

    /// <summary>The visible label of a link: the real host is always part of it, so a title can never fully replace it.</summary>
    public static string Label(string host, string? title, string fallback)
    {
        if (SanitizeTitle(title) is not { } clean) return fallback.Length == 0 ? host : fallback;
        var shown = Length(clean) > MaximumShownTitle ? Cut(clean, MaximumShownTitle - 3) + "…" : clean;
        return string.Equals(shown, host, StringComparison.OrdinalIgnoreCase) ? host : shown + " · " + host;
    }

    /// <summary>A title as it is stored: sanitized and cut to <see cref="MaximumStoredTitle"/>.</summary>
    public static string? Stored(string? title)
    {
        if (SanitizeTitle(title) is not { } clean) return null;
        return Length(clean) > MaximumStoredTitle ? Cut(clean, MaximumStoredTitle - 3) + "…" : clean;
    }

    static int Length(string s) => new StringInfo(s).LengthInTextElements;
    static string Cut(string s, int elements)
    {
        var info = new StringInfo(s);
        return info.SubstringByTextElements(0, Math.Min(elements, info.LengthInTextElements));
    }

    /// <summary>True when a link's shown text is just its address (so a page title may stand in for it), not words the author chose.</summary>
    public static bool IsBare(string text, string url)
    {
        static string Plain(string s)
        {
            s = s.Trim();
            foreach (var scheme in new[] { "https://", "http://" }) if (s.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) { s = s[scheme.Length..]; break; }
            return s.TrimEnd('/').ToLowerInvariant();
        }
        return text.Trim().Length > 0 && Plain(text) == Plain(url);
    }

    /// <summary>A task's project counts as shared when the team cache knows it, or when the task names a project whose record is missing (fail closed).</summary>
    public static bool ProjectIsShared(string projectId, bool projectRecordExists, bool inTeamCache)
        => inTeamCache || (projectId.Length > 0 && !projectRecordExists);

    /// <summary>Pages are fetched on their own only for the current user's own tasks in projects that are not shared.</summary>
    public static bool MayAutoFetch(string taskOwner, string currentUser, bool shared)
        => !shared && currentUser.Length > 0 && taskOwner == currentUser;

    /// <summary>
    /// Only public web addresses are fetched: http or https, no credentials in the address, a dotted host name that is not a
    /// local or internal name and not a loopback, private or link-local address.
    /// </summary>
    public static bool IsFetchable(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (uri.UserInfo.Length > 0) return false;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0) return false;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return IsPublic(ip);
        if (!host.Contains('.')) return false;
        return !(host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.Ordinal)
                 || host.EndsWith(".internal", StringComparison.Ordinal) || host.EndsWith(".lan", StringComparison.Ordinal) || host.EndsWith(".home.arpa", StringComparison.Ordinal));
    }

    static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        var b = ip.GetAddressBytes();
        if (b.Length == 4)
            return !(b[0] == 10 || b[0] == 0 || b[0] >= 224 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                     || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127));
        return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (b[0] & 0xFE) == 0xFC);
    }

    static readonly Regex TitleTag = new(@"<title\b[^>]*>(.*?)</title\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    static readonly Regex MetaTag = new(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    static readonly Regex Attribute = new(@"(\w[\w:-]*)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The title of an HTML page: its <c>og:title</c> when it has one, else its <c>title</c> element. Nothing else is read.</summary>
    public static string? ExtractTitle(string html)
    {
        try
        {
            foreach (Match meta in MetaTag.Matches(html))
            {
                string? key = null, content = null;
                foreach (Match a in Attribute.Matches(meta.Value))
                {
                    var name = a.Groups[1].Value.ToLowerInvariant();
                    var value = a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Success ? a.Groups[3].Value : a.Groups[4].Value;
                    if (name is "property" or "name") key ??= value.ToLowerInvariant();
                    else if (name == "content") content = value;
                }
                if (key == "og:title" && Stored(WebUtility.HtmlDecode(content ?? "")) is { } og) return og;
            }
            var tag = TitleTag.Match(html);
            return tag.Success ? Stored(WebUtility.HtmlDecode(tag.Groups[1].Value)) : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }
}

/// <summary>
/// Reads a page title over http(s): a short timeout, a size cap, only web pages (HTML) and nothing but the title.
/// No cookies or credentials are sent. Tests pass a stub handler; they never touch the network.
/// </summary>
public sealed class HttpLinkPageFetcher : ILinkPageFetcher
{
    /// <summary>At most this many bytes of the page are read.</summary>
    public const int MaximumBytes = 256 * 1024;
    /// <summary>The whole request is given up after this long.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    readonly HttpClient _client;

    /// <summary>Creates the fetcher over the default handler (no cookies, five redirects) or <paramref name="handler"/>.</summary>
    public HttpLinkPageFetcher(HttpMessageHandler? handler = null)
        => _client = new HttpClient(handler ?? new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = true, MaxAutomaticRedirections = 5, ConnectTimeout = Timeout }, true)
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    /// <inheritdoc />
    public async Task<LinkPage?> FetchAsync(string url, CancellationToken cancellation)
    {
        if (!LinkTitleRules.IsFetchable(url)) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
            request.Headers.UserAgent.ParseAdd("Taskfold-link-title/1.0");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            if (response.RequestMessage?.RequestUri is { } final && !LinkTitleRules.IsFetchable(final.AbsoluteUri)) return null;
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is not ("text/html" or "application/xhtml+xml")) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            var buffer = new byte[MaximumBytes];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), limit.Token).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }
            var html = Decode(buffer.AsSpan(0, read), response.Content.Headers.ContentType);
            return LinkTitleRules.ExtractTitle(html) is { } title ? new LinkPage(title) : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException) { return null; }
    }

    static string Decode(ReadOnlySpan<byte> bytes, MediaTypeHeaderValue? type)
    {
        Encoding encoding = Encoding.UTF8;
        try { if (type?.CharSet is { Length: > 0 } charset) encoding = Encoding.GetEncoding(charset.Trim('"')); }
        catch (ArgumentException) { }
        return encoding.GetString(bytes);
    }
}

/// <summary>
/// Page titles by address: fetched once, remembered (and saved through <c>save</c>) so tasks read "Design resources" rather than
/// a URL. A fetch starts on its own only when the caller says the link may be fetched; the link's menu asks for the others.
/// </summary>
public sealed class LinkTitleCache
{
    readonly ILinkPageFetcher _fetcher;
    readonly Action<string>? _save;
    readonly int _maximum;
    readonly object _gate = new();
    readonly OrderedDictionary<string, string> _titles = new(StringComparer.Ordinal);
    readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    readonly Dictionary<string, Task<string?>> _running = new(StringComparer.Ordinal);

    /// <summary>Creates the cache. <paramref name="loaded"/> is the saved text from an earlier run; <paramref name="save"/> receives the new text after each change.</summary>
    public LinkTitleCache(ILinkPageFetcher fetcher, string? loaded = null, Action<string>? save = null, int maximum = 400)
    {
        _fetcher = fetcher; _save = save; _maximum = maximum;
        if (loaded is { Length: > 0 })
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(loaded);
                if (saved is not null) foreach (var (url, title) in saved) if (LinkTitleRules.Stored(title) is { } t) _titles[url] = t;
            }
            catch (JsonException) { }
        }
    }

    /// <summary>Raised (on a worker thread) with the address whose title just became known or whose fetch just failed.</summary>
    public event Action<string>? Changed;

    /// <summary>The remembered title, or null.</summary>
    public string? TitleFor(string url) { lock (_gate) return _titles.TryGetValue(url, out var t) ? t : null; }

    /// <summary>True while the page is being fetched.</summary>
    public bool Loading(string url) { lock (_gate) return _inFlight.Contains(url); }

    /// <summary>True when the last fetch found no title (it is not retried on its own).</summary>
    public bool HasFailed(string url) { lock (_gate) return _failed.Contains(url); }

    /// <summary>How the link reads: the page title with the real host, or a short stand-in until the title is known.</summary>
    public string LabelFor(string url) => LinkTitleRules.Label(Linkify.Host(url), TitleFor(url), Linkify.ShortLabel(url));

    /// <summary>Starts a fetch when the title is unknown, not already loading and has not failed. Never throws.</summary>
    public void Prefetch(string url)
    {
        lock (_gate) if (_titles.ContainsKey(url) || _inFlight.Contains(url) || _failed.Contains(url)) return;
        _ = RequestAsync(url);
    }

    /// <summary>An explicit request (the link's menu): fetches now, also after an earlier failure. Returns the title, or null.</summary>
    public Task<string?> RequestAsync(string url, CancellationToken cancellation = default)
    {
        lock (_gate)
        {
            if (_titles.TryGetValue(url, out var known)) return Task.FromResult<string?>(known);
            if (_running.TryGetValue(url, out var running)) return running;
            if (!LinkTitleRules.IsFetchable(url)) { _failed.Add(url); return Task.FromResult<string?>(null); }
            _failed.Remove(url);
            _inFlight.Add(url);
            var task = Task.Run(() => FetchAsync(url, cancellation));
            _running[url] = task;
            return task;
        }
    }

    async Task<string?> FetchAsync(string url, CancellationToken cancellation)
    {
        string? title = null;
        try { title = LinkTitleRules.Stored((await _fetcher.FetchAsync(url, cancellation).ConfigureAwait(false))?.Title); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        string? text = null;
        lock (_gate)
        {
            _inFlight.Remove(url); _running.Remove(url);
            if (title is null) _failed.Add(url);
            else
            {
                _titles.Remove(url); _titles[url] = title;
                if (_titles.Count > _maximum) while (_titles.Count > _maximum * 3 / 4) _titles.RemoveAt(0);
                text = JsonSerializer.Serialize(_titles.ToDictionary(p => p.Key, p => p.Value));
            }
        }
        if (text is not null) { try { _save?.Invoke(text); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        Changed?.Invoke(url);
        return title;
    }
}
