using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One HTTP request to a calendar or identity service.</summary>
public sealed record CloudHttpRequest(string Method, string Url, IReadOnlyDictionary<string, string>? Headers = null, string? Body = null, string? ContentType = null);

/// <summary>The answer: status, text body (capped) and the headers that matter.</summary>
public sealed record CloudHttpResponse(int Status, string Body, IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>All network traffic of the cloud calendars goes through this seam. The app uses <see cref="CloudHttp"/>; tests use a fake.</summary>
public interface ICloudHttp
{
    /// <summary>Sends the request. A network problem is a <see cref="CloudCalendarException"/> of kind Unavailable.</summary>
    Task<CloudHttpResponse> SendAsync(CloudHttpRequest request, CancellationToken cancel);
}

/// <summary>The real transport: no redirects (a bearer token never follows one), no cookies, 30 s timeout, 6 MB cap.</summary>
public sealed class CloudHttp : ICloudHttp
{
    /// <summary>The largest body read.</summary>
    public const int MaxBytes = 6 * 1024 * 1024;
    readonly HttpClient http;

    /// <summary>Creates the transport; <paramref name="handler"/> is for tests.</summary>
    public CloudHttp(HttpMessageHandler? handler = null)
    {
        http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <inheritdoc/>
    public async Task<CloudHttpResponse> SendAsync(CloudHttpRequest request, CancellationToken cancel)
    {
        try
        {
            using var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url);
            if (request.Headers is not null) foreach (var (k, v) in request.Headers) message.Headers.TryAddWithoutValidation(k, v);
            message.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (request.Body is not null) message.Content = new StringContent(request.Body, Encoding.UTF8, request.ContentType ?? "application/json");
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is > MaxBytes) throw new CloudCalendarException(CloudFailure.TooMany);
            await using var stream = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920]; int read;
            while ((read = await stream.ReadAsync(chunk, cancel).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxBytes) throw new CloudCalendarException(CloudFailure.TooMany);
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (response.Headers.RetryAfter?.Delta is { } d) headers["Retry-After"] = ((int)d.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new CloudHttpResponse((int)response.StatusCode, Encoding.UTF8.GetString(buffer.ToArray()), headers);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (CloudCalendarException) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException) { throw new CloudCalendarException(CloudFailure.Unavailable); }
    }
}

/// <summary>PKCE (RFC 7636): a one-time secret the app proves it holds when it trades the code for tokens.</summary>
public sealed record Pkce(string Verifier, string Challenge)
{
    /// <summary>Makes a fresh pair: a 64 character verifier and its S256 challenge.</summary>
    public static Pkce Create(Func<int, byte[]>? random = null)
    {
        var verifier = Base64Url((random ?? RandomNumberGenerator.GetBytes)(48));
        return new Pkce(verifier, ChallengeFor(verifier));
    }

    /// <summary>BASE64URL(SHA256(ASCII(verifier))).</summary>
    public static string ChallengeFor(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    /// <summary>Base64 without padding, with - and _ (RFC 4648 section 5).</summary>
    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>What the token endpoint returned. The access token lives in memory only; the refresh token goes to the DPAPI vault.</summary>
public sealed record OAuthTokens(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt, string Scope);

/// <summary>The loopback listener that receives the browser's redirect (<c>http://127.0.0.1:port/</c>).</summary>
public interface ILoopbackReceiver : IDisposable
{
    /// <summary>The redirect address to send to the identity provider.</summary>
    string RedirectUri { get; }
    /// <summary>Waits for the redirect and returns its query parameters.</summary>
    Task<IReadOnlyDictionary<string, string>> WaitForCallbackAsync(CancellationToken cancel);
}

/// <summary>Starts a loopback listener on a random free port.</summary>
public interface ILoopbackFactory
{
    /// <summary>Starts listening.</summary>
    ILoopbackReceiver Start();
}

/// <summary>Opens an address in the system browser.</summary>
public interface IBrowserLauncher
{
    /// <summary>Opens the https address.</summary>
    void Open(string url);
}

/// <summary>The real loopback listener: a bare TCP listener on 127.0.0.1 and a random port, so no administrator rights or URL reservation is needed.</summary>
public sealed class TcpLoopbackFactory : ILoopbackFactory
{
    /// <inheritdoc/>
    public ILoopbackReceiver Start() => new Receiver();

    sealed class Receiver : ILoopbackReceiver
    {
        readonly System.Net.Sockets.TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
        readonly string host;

        public Receiver()
        {
            listener.Start();
            host = "127.0.0.1:" + ((System.Net.IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            RedirectUri = "http://" + host + "/";
        }

        public string RedirectUri { get; }

        public async Task<IReadOnlyDictionary<string, string>> WaitForCallbackAsync(CancellationToken cancel)
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(cancel).ConfigureAwait(false);
                client.ReceiveTimeout = client.SendTimeout = 5000;
                var stream = client.GetStream();
                var buffer = new byte[8192]; var length = 0;
                try
                {
                    while (length < buffer.Length)
                    {
                        var n = await stream.ReadAsync(buffer.AsMemory(length), cancel).ConfigureAwait(false);
                        if (n == 0) break;
                        length += n;
                        if (Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                    }
                }
                catch (IOException) { continue; }
                var parsed = Parse(Encoding.ASCII.GetString(buffer, 0, length), host);
                var ok = parsed is not null;
                var page = ok ? Page("You are signed in", "You can close this tab and return to Taskfold.") : Page("Taskfold", "Nothing to do here.");
                var bytes = Encoding.UTF8.GetBytes(page);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(ok ? 200 : 404)} {(ok ? "OK" : "Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                try { await stream.WriteAsync(head, cancel).ConfigureAwait(false); await stream.WriteAsync(bytes, cancel).ConfigureAwait(false); await stream.FlushAsync(cancel).ConfigureAwait(false); }
                catch (IOException) { }
                if (parsed is not null) return parsed;
            }
        }

        public void Dispose() { try { listener.Stop(); } catch (System.Net.Sockets.SocketException) { } }

        static string Page(string title, string line) =>
            $"<!doctype html><meta charset=\"utf-8\"><title>{title}</title><body style=\"font-family:Segoe UI,system-ui,sans-serif;margin:15vh auto;max-width:28rem;text-align:center;color:#222\"><h2>{title}</h2><p>{line}</p></body>";
    }

    /// <summary>
    /// The query of a redirect request, or null when the request is not the redirect (another path, another method, or a Host header that is
    /// not the loopback address, which rules out DNS-rebinding pages).
    /// </summary>
    public static IReadOnlyDictionary<string, string>? Parse(string request, string expectedHost)
    {
        var lines = request.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2 || first[0] != "GET") return null;
        var hostHeader = lines.Skip(1).FirstOrDefault(l => l.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))?[5..].Trim();
        if (hostHeader is not null && !string.Equals(hostHeader, expectedHost, StringComparison.OrdinalIgnoreCase)) return null;
        var target = first[1];
        var q = target.IndexOf('?');
        var path = q < 0 ? target : target[..q];
        if (path != "/" || q < 0) return null;
        var result = new Dictionary<string, string>();
        foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            if (key.Length is > 0 and <= 64 && value.Length <= 4096) result[key] = value;
        }
        return result.ContainsKey("code") || result.ContainsKey("error") ? result : null;
    }
}

/// <summary>
/// OAuth 2.0 authorization code with PKCE for a desktop app: the system browser, a loopback redirect, no client secret that matters.
/// Google and the Microsoft identity platform both document this pattern for installed apps.
/// </summary>
public sealed class OAuthClient(ICloudHttp http)
{
    /// <summary>The address to open in the browser.</summary>
    public static string AuthorizationUrl(CloudProvider provider, CloudClient client, IEnumerable<string> scopes, string redirectUri, string state, Pkce pkce)
    {
        var query = new List<(string, string)>
        {
            ("client_id", client.ClientId), ("redirect_uri", redirectUri), ("response_type", "code"), ("scope", string.Join(' ', scopes)),
            ("state", state), ("code_challenge", pkce.Challenge), ("code_challenge_method", "S256"),
        };
        if (provider == CloudProvider.Google) { query.Add(("access_type", "offline")); query.Add(("include_granted_scopes", "true")); query.Add(("prompt", "consent")); }
        else { query.Add(("response_mode", "query")); query.Add(("prompt", "select_account")); }
        return provider.AuthorizeUrl(client.Tenant) + "?" + string.Join('&', query.Select(p => Uri.EscapeDataString(p.Item1) + "=" + Uri.EscapeDataString(p.Item2)));
    }

    /// <summary>Trades the code (and the PKCE verifier) for tokens.</summary>
    public Task<OAuthTokens> ExchangeAsync(CloudProvider provider, CloudClient client, string code, string redirectUri, string verifier, DateTimeOffset now, CancellationToken cancel)
        => PostAsync(provider, client, new List<(string, string)> { ("grant_type", "authorization_code"), ("code", code), ("redirect_uri", redirectUri), ("code_verifier", verifier) }, now, null, cancel);

    /// <summary>Gets a new access token from a refresh token. The result carries the new refresh token when the service rotated it.</summary>
    public Task<OAuthTokens> RefreshAsync(CloudProvider provider, CloudClient client, string refreshToken, IEnumerable<string> scopes, DateTimeOffset now, CancellationToken cancel)
        => PostAsync(provider, client, new List<(string, string)> { ("grant_type", "refresh_token"), ("refresh_token", refreshToken) }, now, provider == CloudProvider.Microsoft ? string.Join(' ', scopes) : null, cancel);

    async Task<OAuthTokens> PostAsync(CloudProvider provider, CloudClient client, List<(string, string)> form, DateTimeOffset now, string? scope, CancellationToken cancel)
    {
        form.Insert(0, ("client_id", client.ClientId));
        if (provider == CloudProvider.Google && !string.IsNullOrEmpty(client.ClientSecret)) form.Add(("client_secret", client.ClientSecret));
        if (scope is not null) form.Add(("scope", scope));
        var body = string.Join('&', form.Select(p => Uri.EscapeDataString(p.Item1) + "=" + Uri.EscapeDataString(p.Item2)));
        var response = await http.SendAsync(new CloudHttpRequest("POST", provider.TokenUrl(client.Tenant), Body: body, ContentType: "application/x-www-form-urlencoded"), cancel).ConfigureAwait(false);
        return Parse(response, now);
    }

    /// <summary>Reads a token response. Errors become failures; the body is never put in a message.</summary>
    public static OAuthTokens Parse(CloudHttpResponse response, DateTimeOffset now)
    {
        JsonObject? json = null;
        try { json = JsonNode.Parse(response.Body) as JsonObject; } catch (System.Text.Json.JsonException) { }
        if (response.Status != 200 || json is null)
        {
            var error = json?["error"]?.GetValue<string>() ?? "";
            throw error switch
            {
                "invalid_grant" or "interaction_required" or "consent_required" or "login_required" => new CloudCalendarException(CloudFailure.SignIn),
                "access_denied" => new CloudCalendarException(CloudFailure.Cancelled),
                "invalid_client" or "unauthorized_client" or "invalid_request" or "redirect_uri_mismatch" =>
                    new CloudCalendarException(CloudFailure.NotConfigured, "The sign-in app is not set up correctly. Check the client id and the redirect address in the app registration."),
                _ => new CloudCalendarException(response.Status is 429 ? CloudFailure.Throttled : response.Status == 0 || response.Status >= 500 ? CloudFailure.Unavailable : CloudFailure.InvalidResponse),
            };
        }
        var access = json["access_token"] is JsonValue a && a.TryGetValue<string>(out var at) ? at : null;
        if (string.IsNullOrEmpty(access) || access.Length > 32768 || access.Any(char.IsControl)) throw new CloudCalendarException(CloudFailure.InvalidResponse);
        var refresh = json["refresh_token"] is JsonValue r && r.TryGetValue<string>(out var rt) && rt.Length > 0 ? rt : null;
        var seconds = json["expires_in"] is JsonValue e && e.TryGetValue<long>(out var s) ? s : json["expires_in"] is JsonValue e2 && e2.TryGetValue<string>(out var ss) && long.TryParse(ss, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var s2) ? s2 : 3600;
        var scope = json["scope"] is JsonValue sc && sc.TryGetValue<string>(out var scs) ? scs : "";
        return new OAuthTokens(access, refresh, now.AddSeconds(Math.Clamp(seconds, 60, 86400)), scope);
    }
}

/// <summary>The whole browser sign-in: open the browser, wait for the redirect on the loopback port, check the state, trade the code.</summary>
public sealed class OAuthSignIn(OAuthClient oauth, ILoopbackFactory loopback, IBrowserLauncher browser, Func<DateTimeOffset> clock)
{
    /// <summary>How long the person has to finish in the browser.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    /// <summary>Signs in with the given scopes. Cancelling <paramref name="cancel"/> (or the timeout) closes the listener.</summary>
    public async Task<OAuthTokens> RunAsync(CloudProvider provider, CloudClient client, IReadOnlyList<string> scopes, CancellationToken cancel, Func<int, byte[]>? random = null)
    {
        using var receiver = loopback.Start();
        var pkce = Pkce.Create(random);
        var state = Pkce.Base64Url((random ?? System.Security.Cryptography.RandomNumberGenerator.GetBytes)(16));
        browser.Open(OAuthClient.AuthorizationUrl(provider, client, scopes, receiver.RedirectUri, state, pkce));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Timeout);
        IReadOnlyDictionary<string, string> query;
        try { query = await receiver.WaitForCallbackAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new CloudCalendarException(CloudFailure.Cancelled, "Sign-in timed out. Try again."); }
        if (!query.TryGetValue("state", out var echoed) || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(echoed), Encoding.ASCII.GetBytes(state)))
            throw new CloudCalendarException(CloudFailure.InvalidResponse, "Sign-in did not match this request. Try again.");
        if (query.ContainsKey("error")) throw new CloudCalendarException(query["error"] == "access_denied" ? CloudFailure.Cancelled : CloudFailure.NotConfigured, query["error"] == "access_denied" ? null : "The sign-in app is not set up correctly. Check the client id and the redirect address in the app registration.");
        if (!query.TryGetValue("code", out var code) || code.Length == 0) throw new CloudCalendarException(CloudFailure.InvalidResponse);
        return await oauth.ExchangeAsync(provider, client, code, receiver.RedirectUri, pkce.Verifier, clock(), cancel).ConfigureAwait(false);
    }
}
