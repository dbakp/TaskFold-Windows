using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The signed-in account as GoTrue describes it. Unknown keys are kept verbatim.</summary>
public sealed class SessionUser
{
    public JsonObject Raw { get; }
    public SessionUser(JsonObject raw) => Raw = raw;

    public string Id => Raw.StrOr("id");
    public string? Email => Raw.Str("email");
    public JsonObject? UserMetadata => Raw.Obj("user_metadata");
    public JsonObject? AppMetadata => Raw.Obj("app_metadata");
    public JsonArray? Identities => Raw.Arr("identities");

    /// <summary>Provider avatar for Google accounts; display data only, never authorization data.</summary>
    public string? GoogleAvatarUrl
    {
        get
        {
            JsonObject? google = Identities?.OfType<JsonObject>().FirstOrDefault(i => i.Str("provider") == "google");
            var providers = AppMetadata?.Strings("providers") ?? new List<string>();
            if (google is null && AppMetadata?.Str("provider") != "google" && !providers.Contains("google")) return null;
            foreach (var meta in new[] { google?.Obj("identity_data"), UserMetadata })
                foreach (var key in new[] { "avatar_url", "picture" })
                    if (meta?.Str(key) is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps) return url;
            return null;
        }
    }
}

/// <summary>
/// A GoTrue session. <see cref="ExpiresAt"/> is epoch seconds. Refresh tokens rotate, so the
/// newest session must always be persisted before it is used.
/// </summary>
public sealed class Session
{
    public string AccessToken { get; }
    public string RefreshToken { get; }
    public double ExpiresAt { get; }
    public SessionUser User { get; }

    public Session(string accessToken, string refreshToken, double expiresAt, SessionUser user)
    {
        AccessToken = accessToken; RefreshToken = refreshToken; ExpiresAt = expiresAt; User = user;
    }

    /// <summary>True when the access token expires within <paramref name="marginSeconds"/> of <paramref name="now"/>.</summary>
    public bool ExpiresWithin(DateTimeOffset now, double marginSeconds = 90) => ExpiresAt < now.ToUnixTimeMilliseconds() / 1000.0 + marginSeconds;

    public Session WithUser(SessionUser user) => new(AccessToken, RefreshToken, ExpiresAt, user);

    /// <summary>The persisted form: access_token, refresh_token, expires_at, user.</summary>
    public JsonObject ToJson() => new()
    {
        ["access_token"] = AccessToken,
        ["refresh_token"] = RefreshToken,
        ["expires_at"] = ExpiresAt,
        ["user"] = User.Raw.DeepClone(),
    };

    /// <summary>
    /// Decodes a token response or persisted session. Returns null when the payload is incomplete.
    /// A missing <c>expires_at</c> becomes now plus <c>expires_in</c> (default 3600 s).
    /// </summary>
    public static Session? TryParse(JsonObject? o, DateTimeOffset now)
    {
        if (o is null) return null;
        var access = o.Str("access_token"); var refresh = o.Str("refresh_token"); var user = o.Obj("user");
        if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh) || user is null || string.IsNullOrEmpty(user.Str("id"))) return null;
        var expires = o.Double("expires_at") ?? now.ToUnixTimeMilliseconds() / 1000.0 + (o.Double("expires_in") ?? 3600);
        return new Session(access, refresh, expires, new SessionUser(user.Clone()));
    }

    public static Session? TryParse(string json, DateTimeOffset now)
    {
        try { return TryParse(Rec.Parse(json) as JsonObject, now); } catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { return null; }
    }
}

/// <summary>Secure storage for the session. Writes are durable before they return.</summary>
public interface ISessionVault
{
    Task<Session?> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(Session session, CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);
}

/// <summary>
/// File-backed vault. On Windows the bytes are protected with DPAPI (current user scope);
/// elsewhere the JSON is written to a file readable only by its owner (mode 0600).
/// The path is injected. Writes are atomic (temp file then move).
/// </summary>
public sealed class FileSessionVault : ISessionVault
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("com.taskfold.windows.session.v1");
    readonly string _path;
    readonly TimeProvider _time;
    readonly SemaphoreSlim _gate = new(1, 1);

    public FileSessionVault(string path, TimeProvider? time = null) { _path = path; _time = time ?? TimeProvider.System; }

    public async Task<Session?> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path)) return null;
            var bytes = await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
            if (bytes.Length == 0) return null;
            byte[]? plain = OperatingSystem.IsWindows() ? Dpapi.Unprotect(bytes, Entropy) : bytes;
            if (plain is null) return null;
            return Session.TryParse(Encoding.UTF8.GetString(plain), _time.GetUtcNow());
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(Session session, CancellationToken ct = default)
    {
        var plain = Encoding.UTF8.GetBytes(session.ToJson().ToJsonString(Rec.Compact));
        byte[] data = OperatingSystem.IsWindows() ? Dpapi.Protect(plain, Entropy) : plain;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(tmp, options))
            {
                await stream.WriteAsync(data, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            // Antivirus or the search indexer can hold the old file for a moment: retry briefly, and never leave the temp file behind.
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, _path, overwrite: true); break; }
                catch (Exception e) when (attempt < 5 && e is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(40 * (attempt + 1), ct).ConfigureAwait(false);
                }
                catch
                {
                    try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    throw;
                }
            }
        }
        finally { _gate.Release(); }
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { if (File.Exists(_path)) File.Delete(_path); }
        finally { _gate.Release(); }
    }

    [SupportedOSPlatform("windows")]
    static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        struct DataBlob { public int cbData; public IntPtr pbData; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr handle);

        const int UiForbidden = 0x1;

        public static byte[] Protect(byte[] plain, byte[] entropy)
        {
            return Run(plain, entropy, (ref DataBlob i, ref DataBlob e, out DataBlob o) => CryptProtectData(ref i, "Taskfold session", ref e, IntPtr.Zero, IntPtr.Zero, UiForbidden, out o))
                ?? throw new CryptographicException("Could not protect the session.");
        }

        public static byte[]? Unprotect(byte[] protectedBytes, byte[] entropy)
        {
            return Run(protectedBytes, entropy, (ref DataBlob i, ref DataBlob e, out DataBlob o) => CryptUnprotectData(ref i, IntPtr.Zero, ref e, IntPtr.Zero, IntPtr.Zero, UiForbidden, out o));
        }

        delegate bool Operation(ref DataBlob input, ref DataBlob entropy, out DataBlob output);

        static byte[]? Run(byte[] input, byte[] entropy, Operation op)
        {
            var inPtr = Marshal.AllocHGlobal(Math.Max(1, input.Length));
            var entPtr = Marshal.AllocHGlobal(Math.Max(1, entropy.Length));
            try
            {
                Marshal.Copy(input, 0, inPtr, input.Length);
                Marshal.Copy(entropy, 0, entPtr, entropy.Length);
                var inBlob = new DataBlob { cbData = input.Length, pbData = inPtr };
                var entBlob = new DataBlob { cbData = entropy.Length, pbData = entPtr };
                if (!op(ref inBlob, ref entBlob, out var outBlob)) return null;
                try
                {
                    var result = new byte[outBlob.cbData];
                    Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                    return result;
                }
                finally { LocalFree(outBlob.pbData); }
            }
            finally { Marshal.FreeHGlobal(inPtr); Marshal.FreeHGlobal(entPtr); }
        }
    }
}

/// <summary>The Google sign-in callback, <c>taskfold://auth/callback?code=...</c>.</summary>
public static class OAuthCallback
{
    /// <summary>Returns the authorization code, or null when the URL is not a valid, error-free callback.</summary>
    public static string? ParseCode(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, "taskfold", StringComparison.Ordinal) || !string.Equals(uri.Host, "auth", StringComparison.Ordinal) || uri.AbsolutePath != "/callback") return null;
        var items = ParseQuery(uri.Query);
        if (items.Any(i => i.Key == "error")) return null;
        var code = items.FirstOrDefault(i => i.Key == "code").Value;
        return string.IsNullOrEmpty(code) ? null : code;
    }

    internal static List<KeyValuePair<string, string>> ParseQuery(string query)
    {
        var result = new List<KeyValuePair<string, string>>();
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var name = Uri.UnescapeDataString((eq < 0 ? part : part[..eq]).Replace('+', ' '));
            var value = eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            result.Add(new(name, value));
        }
        return result;
    }
}

/// <summary>PKCE helpers for Google sign-in: verifier, S256 challenge and the authorize URL.</summary>
public static class GooglePkce
{
    /// <summary>32 random bytes, base64url without padding.</summary>
    public static string CreateVerifier() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>base64url(SHA256(verifier)) without padding.</summary>
    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>The browser URL that starts Google sign-in.</summary>
    public static string AuthorizeUrl(BackendConfig config, string challenge)
    {
        static string E(string s) => Uri.EscapeDataString(s);
        return config.Url.TrimEnd('/') + "/auth/v1/authorize?provider=google&redirect_to=" + E(BackendConfig.OAuthRedirect)
            + "&code_challenge=" + E(challenge) + "&code_challenge_method=s256";
    }
}

/// <summary>Client-side password rule shared by sign-up, reset and change password.</summary>
public static class PasswordRules
{
    public const int MinimumLength = 10;
    public static bool IsAcceptable(string? password) => new StringInfo(password ?? "").LengthInTextElements >= MinimumLength;
    public static string Requirement => string.Create(CultureInfo.InvariantCulture, $"at least {MinimumLength} characters");
}
