using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

public enum TeamTemplateAction { Publish, Replace, Delete }

public static class TeamTemplateActions
{
    public static string Wire(this TeamTemplateAction action) => action switch { TeamTemplateAction.Publish => "publish", TeamTemplateAction.Replace => "replace", _ => "delete" };
    public static string Success(this TeamTemplateAction action) => action switch { TeamTemplateAction.Publish => "Template published", TeamTemplateAction.Replace => "Template updated", _ => "Template removed" };
    public static TeamTemplateAction? Parse(string? wire) => wire switch { "publish" => TeamTemplateAction.Publish, "replace" => TeamTemplateAction.Replace, "delete" => TeamTemplateAction.Delete, _ => null };
}

/// <summary>The service's confirmation of one library change: the exact receipt, kept as received.</summary>
public sealed class TeamTemplateReceipt(JsonObject raw) : IEquatable<TeamTemplateReceipt>
{
    public JsonObject Raw { get; } = raw;
    public bool Replayed => Raw["replayed"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    public double Revision => TeamTemplateValue.Number(Raw["revision"]) ?? 0;
    public bool Equals(TeamTemplateReceipt? other) => other is not null && Rec.Same(Raw, other.Raw);
    public override bool Equals(object? obj) => Equals(obj as TeamTemplateReceipt);
    public override int GetHashCode() => Raw.Str("request_id")?.GetHashCode() ?? 0;
}

/// <summary>
/// One reviewed library change (the Mac's <c>TeamTemplateCommand</c>): publish, replace or delete, with a stable request id that is saved
/// before sending and reused for every retry. A replace or delete carries the revision the person reviewed; nothing rebases it.
/// </summary>
public sealed class TeamTemplateCommand : IEquatable<TeamTemplateCommand>
{
    public const string StoragePrefix = "team-template-command-v1.";
    public const int MaximumStoredBytes = 2_100_000;
    public const string InvalidMessage = "Review this template change again before sending it.";
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);

    public string Account { get; }
    public string Origin { get; }
    public TeamTemplateAction Action { get; }
    public JsonObject Body { get; }
    public string Id => Body.Str("request_id")!;
    public string Team => Body.Str("team_id")!;
    public string Template => Body.Str("template_id")!;

    /// <summary>Builds a command from the reviewed parts. A definition with headings needs <paramref name="supportsHeadings"/>.</summary>
    public static TeamTemplateCommand Create(string account, string origin, TeamTemplateAction action, string team, string template, double? revision = null,
        string? name = null, JsonObject? document = null, bool supportsHeadings = false, string? requestId = null, ProjectTemplateHooks? hooks = null)
    {
        var body = new JsonObject { ["team_id"] = team, ["template_id"] = template, ["request_id"] = (requestId ?? Rec.NewId()).ToLowerInvariant() };
        if (revision is { } r) body["revision"] = r;
        if (name is not null) body["name"] = name.Trim();
        if (document is not null)
        {
            body["document"] = document.DeepClone();
            if (new ProjectTemplate(document, hooks).RequiresHeadingSupport)
            {
                if (!supportsHeadings) throw Invalid;
                body["workflow_types_protocol"] = 1;
            }
        }
        return new TeamTemplateCommand(account, origin, action, body, hooks);
    }

    public TeamTemplateCommand(string account, string origin, TeamTemplateAction action, JsonObject body, ProjectTemplateHooks? hooks = null)
    {
        TeamOrganizationValue.Scope(account, origin);
        var fields = new HashSet<string> { "team_id", "template_id", "request_id" };
        foreach (var key in fields) _ = TeamTemplateValue.Id(body[key]);
        if (action != TeamTemplateAction.Publish)
        {
            fields.Add("revision");
            var revision = TeamTemplateValue.Revision(body["revision"]);
            if (action != TeamTemplateAction.Delete && revision >= 9_007_199_254_740_991) throw Invalid;
        }
        if (action != TeamTemplateAction.Delete)
        {
            fields.UnionWith(["name", "document"]);
            var name = TeamTemplateValue.Name(body["name"]);
            if (name != name.Trim() || body["document"] is not JsonObject document) throw Invalid;
            if (new ProjectTemplate(document, hooks).RequiresHeadingSupport)
            {
                fields.Add("workflow_types_protocol");
                if (!TeamTemplateValue.Is(body["workflow_types_protocol"], 1)) throw Invalid;
            }
        }
        if (!fields.SetEquals(body.Select(p => p.Key)) || Encoding.UTF8.GetByteCount(body.ToJsonString(Rec.Compact)) > 2_050_000) throw Invalid;
        Account = account; Origin = origin; Action = action; Body = (JsonObject)body.DeepClone();
    }

    /// <summary>The stored form: <c>{account, origin, action, body}</c>.</summary>
    public string ToJson() => new JsonObject { ["account"] = Account, ["origin"] = Origin, ["action"] = Action.Wire(), ["body"] = Body.Clone() }.ToJsonString(Rec.Compact);

    public static TeamTemplateCommand FromJson(string json, ProjectTemplateHooks? hooks = null)
    {
        try
        {
            var o = Rec.ParseObject(json);
            if (!TeamTemplateValue.Keys(o, "account", "origin", "action", "body") || TeamTemplateActions.Parse(o.Str("action")) is not { } action || o["body"] is not JsonObject body
                || o.Str("account") is not { } account || o.Str("origin") is not { } origin) throw Invalid;
            return new TeamTemplateCommand(account, origin, action, body, hooks);
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidOperationException) { throw Invalid; }
    }

    /// <summary>The receipt, only when it matches this command exactly.</summary>
    public TeamTemplateReceipt Confirmed(JsonObject raw)
    {
        var revision = Action switch
        {
            TeamTemplateAction.Publish => 1d,
            TeamTemplateAction.Replace => TeamTemplateValue.Revision(Body["revision"]) + 1,
            _ => TeamTemplateValue.Revision(Body["revision"]),
        };
        var keys = new HashSet<string> { "library_protocol", "account", "team_id", "request_id", "operation", "template_id", "revision", "deleted", "replayed" };
        if (Body.ContainsKey("workflow_types_protocol"))
        {
            keys.Add("workflow_types_protocol");
            if (!TeamTemplateValue.Is(raw["workflow_types_protocol"], 1)) throw Invalid;
        }
        if (!keys.SetEquals(raw.Select(p => p.Key)) || !TeamTemplateValue.Is(raw["library_protocol"], 1) || raw.Str("account") != Account || raw.Str("team_id") != Team
            || raw.Str("request_id") != Id || raw.Str("operation") != Action.Wire() || raw.Str("template_id") != Template || !TeamTemplateValue.Is(raw["revision"], revision)
            || !TeamTemplateValue.Bool(raw["deleted"], out var deleted) || deleted != (Action == TeamTemplateAction.Delete) || !TeamTemplateValue.Bool(raw["replayed"], out _)) throw Invalid;
        return new TeamTemplateReceipt((JsonObject)raw.DeepClone());
    }

    public bool Equals(TeamTemplateCommand? other)
        => other is not null && Account == other.Account && Origin == other.Origin && Action == other.Action && Rec.Same(Body, other.Body);
    public override bool Equals(object? obj) => Equals(obj as TeamTemplateCommand);
    public override int GetHashCode() => Id.GetHashCode();
    /// <summary>Never prints the definition.</summary>
    public override string ToString() => "Private team template request";
}

/// <summary>
/// Sends library changes with the Mac's recovery rules (<c>TeamTemplateCommandModel</c>): a lost reply keeps the original request,
/// including the original revision. There is no automatic rebase, replacement id, overwrite or private copy.
/// </summary>
public sealed class TeamTemplateCommandModel(ITeamTemplateService service, TeamCommandVault vault, Func<bool>? current = null, ProjectTemplateHooks? hooks = null)
{
    readonly Func<bool> _current = current ?? (() => true);
    bool _closed;

    public string Account => service.Account;
    public string Origin => service.Origin;
    public TeamTemplateCommand? Pending { get; private set; }
    public bool RecoveryLoaded { get; private set; }
    public bool Busy { get; private set; }
    public string? Message { get; private set; }
    public string? Success { get; private set; }
    public TeamTemplateReceipt? Receipt { get; private set; }
    public bool Current => !_closed && _current();

    public void Close() { _closed = true; Pending = null; RecoveryLoaded = false; Message = null; Success = null; Receipt = null; }

    void Recover()
    {
        RecoveryLoaded = false; Pending = null;
        var saved = vault.Pending(Account, Origin);
        Pending = saved is null ? null : TeamTemplateCommand.FromJson(saved, hooks);
        RecoveryLoaded = true;
    }

    void Check() { if (!Current) throw new OperationCanceledException(); }

    public Task LoadAsync() => PerformAsync(() => { Recover(); return Task.CompletedTask; });

    /// <summary>Saves, then sends. <paramref name="canAuthor"/> is checked before saving and again before sending.</summary>
    public Task SendAsync(TeamTemplateCommand command, Func<bool> canAuthor) => PerformAsync(async () =>
    {
        Recover();
        if (Pending is not null || command.Account != Account || command.Origin != Origin || !canAuthor()) throw TeamTemplateCommand.Invalid;
        vault.Begin(Account, Origin, command.ToJson()); Check();
        Pending = command;
        if (!canAuthor()) throw TeamTemplateCommand.Invalid;
        await FinishAsync().ConfigureAwait(false);
    });

    public Task RetryAsync(TeamTemplateCommand reviewed) => PerformAsync(async () =>
    {
        Recover();
        if (!reviewed.Equals(Pending)) throw TeamTemplateCommand.Invalid;
        await FinishAsync().ConfigureAwait(false);
    });

    /// <summary>Stopping retry does not cancel a change the service already accepted.</summary>
    public Task StopRetryingAsync(TeamTemplateCommand reviewed) => PerformAsync(() =>
    {
        Recover();
        if (!reviewed.Equals(Pending)) throw TeamTemplateCommand.Invalid;
        vault.Clear(Account, Origin, reviewed.ToJson()); Check();
        Recover();
        return Task.CompletedTask;
    });

    async Task FinishAsync()
    {
        var command = Pending ?? throw TeamTemplateCommand.Invalid;
        Check();
        var result = await service.CommandAsync(command).ConfigureAwait(false); Check();
        if (!command.Confirmed(result.Raw).Equals(result)) throw TeamTemplateCommand.Invalid;
        Receipt = result;
        vault.Clear(Account, Origin, command.ToJson()); Check();
        Pending = null;
        Success = result.Replayed ? "Original change confirmed. The library may have changed since then." : command.Action.Success();
        Recover();
    }

    async Task PerformAsync(Func<Task> action)
    {
        if (Busy || _closed) return;
        if (!_current()) { Close(); return; }
        Busy = true; Message = null; Success = null; Receipt = null;
        try { Check(); await action().ConfigureAwait(false); Check(); }
        catch (Exception error)
        {
            if (!Current) { Close(); Busy = false; return; }
            Message = Receipt is not null ? "The change was confirmed. Refresh the library before making another change."
                : error is BackendException { Kind: BackendErrorKind.AuthRequired } ? "Sign in again before retrying your saved template request."
                : Pending is not null ? "This change couldn’t be confirmed. Your original request is saved. Refresh the library before retrying; stopping retry won’t undo a change already made."
                : "Your saved template request couldn’t be opened or prepared. Nothing new was sent.";
        }
        Busy = false;
    }
}
