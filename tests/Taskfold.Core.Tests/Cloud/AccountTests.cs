using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class AccountRemovalTests
{
    const string Owner = Fx.Account;
    const string Origin = Fx.Host;
    static readonly string Proof = "fixture." + new string('a', 43);

    static async Task<(Fx fx, CloudTransport transport, AccountRemovalClient client)> Make()
    {
        var fx = new Fx();
        var transport = new CloudTransport(fx.Backend, fx.Http);
        await Task.CompletedTask;
        return (fx, transport, new AccountRemovalClient(fx.Backend, transport));
    }

    [Fact]
    public async Task CommandCapturesTheSessionAndRedactsTheCredential()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = await client.CommandAsync();
        Assert.Equal(Owner, command.Account);
        Assert.Equal(Origin, command.Origin);
        Assert.Equal("access-1", command.Authorization);
        Assert.DoesNotContain("access-1", command.ToString());
        Assert.True(command.Valid);
    }

    [Fact]
    public async Task PrepareSendsTheMarkerHeadersAndReturnsTheProof()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        fx.Http.Reply("POST", "/functions/v1/delete-account", 200, $$"""{"prepared":true,"account":"{{Owner}}","proof":"{{Proof}}" }""");
        var command = await client.CommandAsync();
        Assert.Equal(Proof, await client.PrepareAsync(command));
        var req = fx.Http.Requests[0];
        Assert.Equal("https://example.test/functions/v1/delete-account", req.Url);
        Assert.Equal("POST", req.Method.Method);
        Assert.Equal("""{"action":"prepare"}""", req.Body);
        Assert.Equal("Bearer access-1", req.Header("Authorization"));
        Assert.Equal("anon-key", req.Header("apikey"));
        Assert.Equal("2", req.Header("X-Taskfold-Account-Removal"));
        Assert.Equal("no-store", req.Header("Cache-Control"));
        Assert.Null(req.Header("X-Taskfold-Account-Removal-Proof"));
    }

    [Fact]
    public async Task PerformSendsTheProofAndCommandIdAndNeedsAnExplicitBoolean()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = (await client.CommandAsync()).Prepared(Proof);
        foreach (var body in new[] { "", "{}", "null", "[]", """{"deleted":false}""", """{"deleted":"true"}""", "not JSON" })
        {
            fx.Http.Clear();
            fx.Http.Reply("POST", "/functions/v1/delete-account", 200, body);
            var e = await Assert.ThrowsAsync<FeatureFailure>(() => client.PerformAsync(command));
            Assert.Contains("did not confirm", e.Message);
        }
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/delete-account", 200, """{"deleted":true}""");
        await client.PerformAsync(command);
        var req = fx.Http.Requests[^1];
        Assert.Equal("{}", req.Body);
        Assert.Equal(Proof, req.Header("X-Taskfold-Account-Removal-Proof"));
        Assert.Equal(command.Id, req.Header("X-Taskfold-Account-Removal-Command"));
        Assert.Equal("2", req.Header("X-Taskfold-Account-Removal"));
    }

    [Fact]
    public async Task APreparationMustNameThisAccountAndAValidProof()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = await client.CommandAsync();
        foreach (var body in new[] { $$"""{"prepared":false,"account":"{{Owner}}","proof":"{{Proof}}" }""", $$"""{"prepared":true,"account":"someone-else","proof":"{{Proof}}" }""", $$"""{"prepared":true,"account":"{{Owner}}","proof":"short" }""" })
        {
            fx.Http.Clear();
            fx.Http.Reply("POST", "/functions/v1/delete-account", 200, body);
            await Assert.ThrowsAsync<FeatureFailure>(() => client.PrepareAsync(command));
        }
    }

    [Fact]
    public async Task ExecutionWithoutAProofNeverSendsARequest()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        await Assert.ThrowsAsync<FeatureFailure>(async () => await client.PerformAsync(await client.CommandAsync()));
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ACommandForAnotherServerOrAConfirmedOneSendsNothing()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var foreign = new AccountRemovalCommand(Owner, "https://another.test", "private-fixture");
        await Assert.ThrowsAsync<FeatureFailure>(() => client.PerformAsync(foreign));
        var confirmed = (await client.CommandAsync()).Prepared(Proof).AsConfirmed();
        await client.PerformAsync(confirmed);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ALostReplyRetriesWithTheExactAuthorizationAndA401NeverRefreshes()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = (await client.CommandAsync()).Prepared(Proof);
        fx.Http.Reply("POST", "/functions/v1/delete-account", 503, """{"error":"Reply lost; retry"}""");
        var e = await Assert.ThrowsAsync<FeatureFailure>(() => client.PerformAsync(command));
        Assert.Equal("Reply lost; retry", e.Message);
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/delete-account", 401, "{}");
        await Assert.ThrowsAsync<AccountRemovalAuthorizationRequired>(() => client.PerformAsync(command));
        Assert.Equal(2, fx.Http.Requests.Count);
        Assert.All(fx.Http.Requests, r => Assert.Equal("Bearer access-1", r.Header("Authorization")));
        Assert.DoesNotContain(fx.Http.Requests, r => r.Url.Contains("/auth/v1/token"));
    }

    [Fact]
    public async Task OversizedAnswersAreNotConfirmation()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = (await client.CommandAsync()).Prepared(Proof);
        fx.Http.Reply("POST", "/functions/v1/delete-account", 200, new string(' ', 5000) + """{"deleted":true}""");
        var e = await Assert.ThrowsAsync<FeatureFailure>(() => client.PerformAsync(command));
        Assert.Contains("did not confirm", e.Message);
    }

    [Fact]
    public void CommandValidation()
    {
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand("not-a-uuid", Origin, "x"));
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand(Owner, "http://example.test", "x"));
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand(Owner, "https://example.test/path", "x"));
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand(Owner, Origin, "has space"));
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand(Owner, Origin, new string('a', 8193)));
        var ok = new AccountRemovalCommand(Owner, Origin, "token");
        Assert.Throws<OperationCanceledException>(() => ok.Prepared("bad"));
        Assert.True(AccountRemovalCommand.ValidProof(Proof));
        Assert.False(AccountRemovalCommand.ValidProof("noDot" + new string('a', 43)));
    }
}
