using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Shared helpers for the cloud feature clients: request building that matches the Mac byte for byte.</summary>
public static class CloudWire
{
    /// <summary>Headers the Mac adds to automation, webhook and email-route calls (no caching of secrets).</summary>
    public static readonly IReadOnlyDictionary<string, string> NoStore = new Dictionary<string, string> { ["Cache-Control"] = "no-store" };

    /// <summary>
    /// A value placed in a URL path or query the way the Mac writes it for identifiers: letters, digits and
    /// hyphen stay as they are (so a UUID is untouched); everything else is percent-encoded.
    /// </summary>
    public static string Id(string value)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (b < 128 && (char.IsAsciiLetterOrDigit(c) || c == '-')) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>Parses a response body that must be a JSON object.</summary>
    public static JsonObject Object(string text, string what = "The server sent an unreadable answer.")
    {
        try { return Rec.Parse(text) as JsonObject ?? throw new FormatException(); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        { throw new BackendException(BackendErrorKind.Rejected, what, inner: e); }
    }

    /// <summary>Parses a response body that must be a JSON array of objects (non-objects are dropped).</summary>
    public static List<JsonObject> Rows(string text)
    {
        try { return Backend.Detach(Rec.ParseArray(text)); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        { throw new BackendException(BackendErrorKind.Rejected, "The server sent an unreadable answer.", inner: e); }
    }

    /// <summary>The 'Prefer: return=representation' header.</summary>
    public static readonly IReadOnlyDictionary<string, string> ReturnRepresentation = new Dictionary<string, string> { ["Prefer"] = "return=representation" };

    /// <summary>True when the text parses as a (case-insensitive) UUID.</summary>
    public static bool IsUuid(string? s) => s is not null && Guid.TryParse(s, out _);
}

/// <summary>A raw HTTP answer: status, headers and bytes (used where the body is binary or a header matters).</summary>
public sealed record CloudResponse(int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    /// <summary>The body as UTF-8 text.</summary>
    public string Text => Encoding.UTF8.GetString(Body);
    /// <summary>A header value (case-insensitive), or null.</summary>
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

/// <summary>
/// Sends requests that need the raw body or response headers, which <c>Backend.RequestAsync</c> does not expose. It uses the backend's
/// configuration and (refreshed) session, sends the same <c>apikey</c> and bearer headers, never follows a redirect, and retries once
/// after a 401 with a refreshed token.
/// </summary>
public sealed class CloudTransport : IDisposable
{
    readonly Backend _backend;
    readonly HttpClient _http;

    /// <summary>Creates a transport over <paramref name="backend"/>; tests pass the fake handler.</summary>
    public CloudTransport(Backend backend, HttpMessageHandler? handler = null)
    {
        _backend = backend;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Sends one authenticated request; the response is read up to <paramref name="maximumBytes"/>.</summary>
    public async Task<CloudResponse> SendAsync(HttpMethod method, string path, byte[]? body, IReadOnlyDictionary<string, string>? headers = null,
        int maximumBytes = 1_000_000, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var session = await _backend.GetFreshSessionAsync(ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, _backend.Config.Url.TrimEnd('/') + path);
            request.Headers.TryAddWithoutValidation("apikey", _backend.Config.Key);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + session.AccessToken);
            if (headers is not null) foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            }
            var answer = await ExchangeAsync(request, maximumBytes, timeout, ct).ConfigureAwait(false);
            if (answer.Status == 401 && attempt == 0) { await _backend.ForceRefreshAsync(session.AccessToken, ct).ConfigureAwait(false); continue; }
            return answer;
        }
    }

    /// <summary>
    /// Sends one request with exactly the given bearer credential: no session lookup, no refresh and no retry. Used by flows that
    /// hold their own authorization (account removal), which must never silently switch credentials.
    /// </summary>
    public Task<CloudResponse> SendAuthorizedAsync(HttpMethod method, string url, byte[]? body, string authorization, IReadOnlyDictionary<string, string>? headers = null,
        int maximumBytes = 4096, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("apikey", _backend.Config.Key);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + authorization);
        if (headers is not null) foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }
        return ExchangeAndDisposeAsync(request, maximumBytes, timeout, ct);
    }

    async Task<CloudResponse> ExchangeAndDisposeAsync(HttpRequestMessage request, int maximumBytes, TimeSpan? timeout, CancellationToken ct)
    {
        using (request) return await ExchangeAsync(request, maximumBytes, timeout, ct).ConfigureAwait(false);
    }

    async Task<CloudResponse> ExchangeAsync(HttpRequestMessage request, int maximumBytes, TimeSpan? timeout, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30), _backend.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            var collected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in response.Headers) collected[h.Key] = string.Join(",", h.Value);
            foreach (var h in response.Content.Headers) collected[h.Key] = string.Join(",", h.Value);
            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384]; int read;
            while ((read = await stream.ReadAsync(chunk, linked.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maximumBytes) throw new BackendException(BackendErrorKind.Rejected, "The response is larger than allowed.");
                buffer.Write(chunk, 0, read);
            }
            return new CloudResponse((int)response.StatusCode, collected, buffer.ToArray());
        }
        catch (HttpRequestException e) { throw BackendException.Offline(e); }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw BackendException.Timeout(e); }
    }

    /// <summary>Throws the standard <see cref="BackendException"/> for a non-2xx answer.</summary>
    public static CloudResponse Require(CloudResponse r)
    {
        if (r.Status is >= 200 and < 300) return r;
        throw BackendException.FromResponse(r.Status, r.Text);
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();
}
