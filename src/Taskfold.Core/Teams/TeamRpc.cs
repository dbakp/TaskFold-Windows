using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The service answered that the team functions do not exist (PostgREST <c>PGRST202</c>): teams are not available for this account yet.
/// The Mac's <c>TeamWorkspaceUnavailable</c>. A view shows <see cref="TeamMessages.Unavailable"/>, never an error.
/// </summary>
public sealed class TeamWorkspaceUnavailable() : Exception(TeamMessages.Unavailable);

/// <summary>Wording the team screens share with the Mac.</summary>
public static class TeamMessages
{
    public const string Unavailable = "Teams aren’t available for this account yet.";
    public const string SignInAgain = "Sign in again to view your teams.";
    public const string RefreshFailed = "Team details couldn’t be refreshed. Try again when you’re connected.";
    public const string DetailsInvalid = "Team details couldn’t be verified. Refresh to try again.";

    /// <summary>The message a read failure shows (the Mac's <c>TeamOrganizationBrowser</c> rule): unavailable, sign in, or a generic refresh failure.</summary>
    public static string ForReadFailure(Exception error) => error switch
    {
        TeamWorkspaceUnavailable => Unavailable,
        BackendException { Kind: BackendErrorKind.AuthRequired } => SignInAgain,
        _ => RefreshFailed,
    };
}

/// <summary>
/// One call to a hosted team function, <c>POST /rest/v1/rpc/{function}</c>, the way every Mac team call is sent: the signed-in account
/// must be the one the caller started with, the answer is bounded, caching is refused, and the timeout is 25 seconds.
/// A missing function (<c>PGRST202</c>) is reported as <see cref="TeamWorkspaceUnavailable"/>; every other failure stays a
/// <see cref="BackendException"/> carrying the server <see cref="BackendException.Code"/> for the caller to translate.
/// </summary>
public static class TeamRpc
{
    /// <summary>The account server as an origin (the same value the Mac binds every team command to).</summary>
    public static string Origin(Backend backend) => ManagementCalls.BackendOrigin(backend);

    /// <summary>Sends the call and returns the JSON object answer.</summary>
    public static async Task<JsonObject> CallAsync(Backend backend, string function, JsonObject body, string account, int maximumBytes = 256_000, CancellationToken ct = default)
    {
        if (!string.Equals(backend.Session?.User.Id, account, StringComparison.OrdinalIgnoreCase)) throw new OperationCanceledException("The account changed.");
        var generation = backend.SessionGeneration;
        string text;
        try
        {
            text = await backend.RequestAsync(HttpMethod.Post, "/rest/v1/rpc/" + function, body, true, CloudWire.NoStore, ct, timeout: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
        }
        catch (BackendException e) when (e.Code == "PGRST202") { throw new TeamWorkspaceUnavailable(); }
        if (generation != backend.SessionGeneration) throw new OperationCanceledException("The account changed.");
        if (Encoding.UTF8.GetByteCount(text) > maximumBytes) throw new BackendException(BackendErrorKind.Rejected, "The team response is too large. Refresh to try again.");
        try { return Rec.Parse(text) as JsonObject ?? throw new FormatException(); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw TeamValue.Invalid; }
    }

    /// <summary>The Mac's <c>{"_action": action, "_body": body}</c> envelope used by <c>taskfold_teams</c>, <c>taskfold_team_projects</c> and the completion functions.</summary>
    public static JsonObject Action(string action, JsonObject body) => new() { ["_action"] = action, ["_body"] = body };

    /// <summary>The Mac's <c>{"_operation": operation, "_body": body}</c> envelope used by <c>taskfold_team_templates</c> and <c>taskfold_team_task_move</c>.</summary>
    public static JsonObject Operation(string operation, JsonObject body) => new() { ["_operation"] = operation, ["_body"] = body };
}
