using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The cloud calendar services Taskfold can sign in to (alongside the read-only .ics subscriptions).</summary>
public enum CloudProvider
{
    /// <summary>Google Calendar (Google Workspace and gmail.com accounts).</summary>
    Google,
    /// <summary>Outlook calendars: Microsoft 365 work or school accounts and Outlook.com accounts, through Microsoft Graph.</summary>
    Microsoft,
}

/// <summary>Why a cloud calendar call failed. Each has a plain sentence for the page; no message ever carries a token or an address.</summary>
public enum CloudFailure
{
    /// <summary>The sign-in expired or was revoked: connect again.</summary>
    SignIn,
    /// <summary>The account did not allow what was asked (a missing scope).</summary>
    Permission,
    /// <summary>The service could not be reached or answered with an error.</summary>
    Unavailable,
    /// <summary>The service asked us to slow down.</summary>
    Throttled,
    /// <summary>The service answered with something unexpected.</summary>
    InvalidResponse,
    /// <summary>The calendar or event is gone.</summary>
    NotFound,
    /// <summary>No client id is set for this build.</summary>
    NotConfigured,
    /// <summary>The person closed the browser tab or denied the request.</summary>
    Cancelled,
    /// <summary>Too much data to read safely.</summary>
    TooMany,
}

/// <summary>A cloud calendar failure with a sentence that is safe to show.</summary>
public sealed class CloudCalendarException(CloudFailure kind, string? message = null) : Exception(message ?? CloudMessages.For(kind))
{
    /// <summary>What went wrong.</summary>
    public CloudFailure Kind { get; } = kind;
}

/// <summary>The sentences shown for each failure.</summary>
public static class CloudMessages
{
    /// <summary>The plain sentence for a failure.</summary>
    public static string For(CloudFailure kind) => kind switch
    {
        CloudFailure.SignIn => "Sign in again to refresh this calendar.",
        CloudFailure.Permission => "Calendar access changed. Sign in again and allow access.",
        CloudFailure.Unavailable => "The calendar service could not be reached.",
        CloudFailure.Throttled => "The calendar service asked Taskfold to wait. It will try again later.",
        CloudFailure.InvalidResponse => "The calendar service sent something Taskfold could not read.",
        CloudFailure.NotFound => "That calendar or event is no longer there.",
        CloudFailure.NotConfigured => "Not set up in this build.",
        CloudFailure.Cancelled => "Sign-in was cancelled.",
        CloudFailure.TooMany => "This calendar has more events than Taskfold can safely load.",
        _ => "The calendar service could not be reached.",
    };
}

/// <summary>Fixed facts about a provider: names, scopes, endpoints. Scopes are the smallest set that does the job.</summary>
public static class CloudProviders
{
    /// <summary>Every provider, in the order the page lists them.</summary>
    public static readonly IReadOnlyList<CloudProvider> All = [CloudProvider.Google, CloudProvider.Microsoft];

    /// <summary>"google" or "microsoft": the key used in storage and in composite calendar ids.</summary>
    public static string Key(this CloudProvider p) => p == CloudProvider.Google ? "google" : "microsoft";

    /// <summary>The provider for a storage key, or null.</summary>
    public static CloudProvider? FromKey(string? key) => key switch { "google" => CloudProvider.Google, "microsoft" => CloudProvider.Microsoft, _ => null };

    /// <summary>"Google Calendar" or "Outlook".</summary>
    public static string Title(this CloudProvider p) => p == CloudProvider.Google ? "Google Calendar" : "Outlook";

    /// <summary>What the account is called in a sentence.</summary>
    public static string Accounts(this CloudProvider p) => p == CloudProvider.Google ? "Google account" : "Microsoft 365 or Outlook.com account";

    /// <summary>The host the calendar API lives on. Paging links and tokens never leave it.</summary>
    public static string ApiHost(this CloudProvider p) => p == CloudProvider.Google ? "www.googleapis.com" : "graph.microsoft.com";

    /// <summary>Read-only scopes (the default sign-in).</summary>
    public static IReadOnlyList<string> ReadScopes(this CloudProvider p) => p == CloudProvider.Google
        ? ["https://www.googleapis.com/auth/calendar.readonly"]
        : ["offline_access", "Calendars.Read"];

    /// <summary>The scopes needed to add, change and remove Taskfold's own time-block events. Asked for only when the person turns time blocks on.</summary>
    public static IReadOnlyList<string> WriteScopes(this CloudProvider p) => p == CloudProvider.Google
        ? ["https://www.googleapis.com/auth/calendar.readonly", "https://www.googleapis.com/auth/calendar.events"]
        : ["offline_access", "Calendars.ReadWrite"];

    /// <summary>True when a granted scope string includes write access.</summary>
    public static bool HasWrite(this CloudProvider p, string? grantedScopes)
    {
        var granted = (grantedScopes ?? "").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        return p == CloudProvider.Google
            ? granted.Any(s => s.EndsWith("/auth/calendar.events", StringComparison.OrdinalIgnoreCase) || s.EndsWith("/auth/calendar", StringComparison.OrdinalIgnoreCase))
            : granted.Any(s => s.EndsWith("Calendars.ReadWrite", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The authorization endpoint (opened in the system browser).</summary>
    public static string AuthorizeUrl(this CloudProvider p, string tenant) => p == CloudProvider.Google
        ? "https://accounts.google.com/o/oauth2/v2/auth"
        : $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/oauth2/v2.0/authorize";

    /// <summary>The token endpoint.</summary>
    public static string TokenUrl(this CloudProvider p, string tenant) => p == CloudProvider.Google
        ? "https://oauth2.googleapis.com/token"
        : $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/oauth2/v2.0/token";
}

/// <summary>An app registration's client: the id (public), Google's installed-app secret (not confidential by Google's own rules) and Microsoft's tenant.</summary>
public sealed record CloudClient(string ClientId, string? ClientSecret = null, string Tenant = "common");

/// <summary>
/// Where the client ids come from. Never in source: an environment variable per id, or <c>oauth-clients.json</c> in the app data folder.
/// With none set, the sign-in button reads "Not set up in this build". The environment wins over the file.
/// </summary>
public static class CloudClientConfig
{
    /// <summary>Environment variable: Google OAuth client id (Desktop app type).</summary>
    public const string GoogleIdVar = "TASKFOLD_GOOGLE_CLIENT_ID";
    /// <summary>Environment variable: Google OAuth client secret of a Desktop app client (Google requires it for token requests; it is not confidential).</summary>
    public const string GoogleSecretVar = "TASKFOLD_GOOGLE_CLIENT_SECRET";
    /// <summary>Environment variable: Microsoft application (client) id.</summary>
    public const string MicrosoftIdVar = "TASKFOLD_MICROSOFT_CLIENT_ID";
    /// <summary>Environment variable: Microsoft authority tenant (default <c>common</c>: work, school and personal accounts).</summary>
    public const string MicrosoftTenantVar = "TASKFOLD_MICROSOFT_TENANT";
    /// <summary>The file name in the app data folder.</summary>
    public const string FileName = "oauth-clients.json";

    /// <summary>The client for a provider, or null when none is configured.</summary>
    public static CloudClient? Resolve(CloudProvider provider, Func<string, string?> environment, string? fileText)
    {
        JsonObject? section = null;
        if (!string.IsNullOrWhiteSpace(fileText))
        {
            try { section = (JsonNode.Parse(fileText) as JsonObject)?[provider.Key()] as JsonObject; }
            catch (System.Text.Json.JsonException) { }
        }
        string? Pick(string variable, string field)
        {
            var value = environment(variable);
            if (string.IsNullOrWhiteSpace(value)) value = section?[field] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        if (Pick(provider == CloudProvider.Google ? GoogleIdVar : MicrosoftIdVar, "clientId") is not { } id || !PlausibleId(id)) return null;
        var secret = provider == CloudProvider.Google ? Pick(GoogleSecretVar, "clientSecret") : null;
        var tenant = provider == CloudProvider.Microsoft ? Pick(MicrosoftTenantVar, "tenant") ?? "common" : "common";
        if (tenant.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '.'))) tenant = "common";
        return new CloudClient(id, secret, tenant);
    }

    /// <summary>The real lookup: the process environment and the file under <paramref name="dataRoot"/>.</summary>
    public static CloudClient? Resolve(CloudProvider provider, string dataRoot)
    {
        string? text = null;
        try { var path = Path.Combine(dataRoot, FileName); if (File.Exists(path)) text = File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return Resolve(provider, Environment.GetEnvironmentVariable, text);
    }

    static bool PlausibleId(string id) => id.Length is >= 8 and <= 256 && id.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c));
}
