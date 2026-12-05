using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>What went wrong, in terms a caller can act on.</summary>
public enum BackendErrorKind
{
    /// <summary>Anything the server refused that has no more specific meaning.</summary>
    Rejected,
    InvalidCredentials,
    EmailNotConfirmed,
    AlreadyRegistered,
    /// <summary>Too many attempts (HTTP 429 or a rate-limit message). Retry later.</summary>
    RateLimited,
    /// <summary>The email sender's limit; separate from password attempts.</summary>
    EmailRateLimited,
    /// <summary>The emailed code expired or is wrong.</summary>
    ExpiredCode,
    /// <summary>SQLSTATE PT409 or a TASKFOLD_CONFLICT message: the row moved on; rebase or review.</summary>
    Conflict,
    /// <summary>The session is rejected; the user must sign in again.</summary>
    AuthRequired,
    /// <summary>HTTP 408 or 5xx, or a timeout: retry later with the same request.</summary>
    Transient,
    /// <summary>No connection to the server.</summary>
    Offline,
    /// <summary>The local configuration is unusable (missing or non-https URL).</summary>
    Misconfigured,
    /// <summary>The write was refused locally before any request (read-only table, missing baseline shape).</summary>
    InvalidRequest,
    /// <summary>The service has no workspace boundary function (a legacy server).</summary>
    WorkspaceUnavailable,
    /// <summary>The team service is only partly installed; refuse to sync rather than lose the boundary.</summary>
    WorkspaceServiceIncomplete,
    /// <summary>Access changed on every attempt to read; try again later.</summary>
    WorkspaceChanged,
    /// <summary>The server's answer could not be confirmed as the write that was sent.</summary>
    Unconfirmed,
}

/// <summary>A failed backend call, classified.</summary>
public sealed class BackendException : Exception
{
    public BackendErrorKind Kind { get; }
    public int? StatusCode { get; }
    /// <summary>The server's error code, such as <c>PT409</c>, <c>28000</c> or <c>invalid_credentials</c>.</summary>
    public string? Code { get; }
    public string? ServerMessage { get; }

    public BackendException(BackendErrorKind kind, string message, int? statusCode = null, string? code = null, string? serverMessage = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind; StatusCode = statusCode; Code = code; ServerMessage = serverMessage;
    }

    /// <summary>True when the same request may succeed later and should be retried unchanged.</summary>
    public bool IsTransient => Kind is BackendErrorKind.Transient or BackendErrorKind.Offline or BackendErrorKind.RateLimited or BackendErrorKind.EmailRateLimited or BackendErrorKind.Unconfirmed;
    public bool IsConflict => Kind == BackendErrorKind.Conflict;
    public bool NeedsSignIn => Kind == BackendErrorKind.AuthRequired;

    static readonly string[] RefreshRevoked = ["refresh_token_not_found", "refresh_token_already_used", "session_expired", "session_not_found"];

    internal static bool IsRevokedRefreshCode(string? code) => code is not null && RefreshRevoked.Contains(code.ToLowerInvariant());

    internal static string FirstMessage(JsonObject? body)
    {
        if (body is null) return "";
        foreach (var key in new[] { "msg", "message", "error_description", "error" })
            if (body.Str(key) is { Length: > 0 } m) return m;
        return "";
    }

    /// <summary>The "error_code" (raw GoTrue) wins over "code" (PostgREST, may be a numeric status).</summary>
    internal static string ErrorCode(JsonObject? body)
    {
        if (body is null) return "";
        if (body.Str("error_code") is { Length: > 0 } e) return e;
        if (body.Str("code") is { Length: > 0 } c) return c;
        return "";
    }

    /// <summary>
    /// Classifies an HTTP failure. Substring rules follow the Mac client: "invalid login credentials",
    /// "not confirmed", "already registered", "rate limit", "expired or is invalid".
    /// </summary>
    public static BackendException FromResponse(int status, string bodyText, bool isRefresh = false)
    {
        JsonObject? body = null;
        try { body = Rec.Parse(bodyText) as JsonObject; } catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { }
        var message = FirstMessage(body);
        var code = ErrorCode(body);
        var lower = message.ToLowerInvariant();
        var lowerCode = code.ToLowerInvariant();

        if (isRefresh && status is 400 or 401 or 422 && RefreshRevoked.Contains(lowerCode))
            return new BackendException(BackendErrorKind.AuthRequired, "Sign in again to continue.", status, code, message);
        if (code == "PT409" || message.Contains("TASKFOLD_CONFLICT", StringComparison.Ordinal) || message.Contains("TASKFOLD_FOCUS_CONFLICT", StringComparison.Ordinal))
            return new BackendException(BackendErrorKind.Conflict, "This item changed elsewhere.", status, code, message);
        if (status == 401 || code == "28000")
            return new BackendException(BackendErrorKind.AuthRequired, "Sign in again to continue.", status, code, message);

        if (lower.Contains("invalid login credentials") || lower.Contains("invalid_credentials") || lowerCode == "invalid_credentials")
            return new BackendException(BackendErrorKind.InvalidCredentials, "That email and password don't match.", status, code, message);
        if (lower.Contains("not confirmed") || lower.Contains("email_not_confirmed") || lowerCode == "email_not_confirmed")
            return new BackendException(BackendErrorKind.EmailNotConfirmed, "Confirm your email first.", status, code, message);
        if (lower.Contains("already registered") || lower.Contains("already been registered") || lowerCode == "user_already_exists")
            return new BackendException(BackendErrorKind.AlreadyRegistered, "That email already has an account.", status, code, message);
        if (lower.Contains("email rate limit") || lower.Contains("security purposes") || lowerCode == "over_email_send_rate_limit")
            return new BackendException(BackendErrorKind.EmailRateLimited, "Too many emails. Try again in a minute.", status, code, message);
        if (status == 429 || lower.Contains("rate limit") || lower.Contains("too many") || lowerCode.Contains("rate_limit"))
            return new BackendException(BackendErrorKind.RateLimited, "Too many attempts. Wait a minute and try again.", status, code, message);
        if (status == 408 || status >= 500)
            return new BackendException(BackendErrorKind.Transient, "The server is busy. Try again.", status, code, message);
        if (lower.Contains("expired or is invalid") || lower.Contains("otp") || lowerCode is "otp_expired" or "validation_failed" && lower.Contains("token"))
            return new BackendException(BackendErrorKind.ExpiredCode, "That code didn't work. Check it or send a new one.", status, code, message);
        return new BackendException(BackendErrorKind.Rejected, message.Length > 0 ? message : "The server could not complete this request. Please try again.", status, code, message);
    }

    internal static BackendException Offline(Exception inner) => new(BackendErrorKind.Offline, "You're offline.", inner: inner);
    internal static BackendException Timeout(Exception inner) => new(BackendErrorKind.Transient, "The request took too long.", code: "timeout", inner: inner);
    internal static BackendException Invalid(string message) => new(BackendErrorKind.InvalidRequest, message);
    internal static BackendException ConflictLocal(string message) => new(BackendErrorKind.Conflict, "TASKFOLD_CONFLICT: " + message, code: "TASKFOLD_CONFLICT", serverMessage: message);
}

/// <summary>Plain-words feedback for a sign-in error, as the Mac sign-in sheet shows it.</summary>
public static class AuthFeedback
{
    public static string? Text(BackendException e) => e.Kind switch
    {
        BackendErrorKind.Offline => "Can't reach Taskfold. Check your connection and try again.",
        BackendErrorKind.InvalidCredentials => "That email and password don't match.",
        BackendErrorKind.EmailNotConfirmed => "Confirm your email first. Enter the 6-digit code we sent you, or send a new one.",
        BackendErrorKind.AlreadyRegistered => "That email already has an account. Try signing in.",
        BackendErrorKind.Misconfigured => "Taskfold couldn't start sign-in. Please update the app.",
        BackendErrorKind.EmailRateLimited => "Too many emails. Try again in a minute.",
        BackendErrorKind.RateLimited => "Too many attempts. Wait a minute and try again.",
        BackendErrorKind.ExpiredCode => "That code didn't work. Check it or send a new one.",
        _ => "Something went wrong. Please try again.",
    };
}
