using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class EmailCaptureTests
{
    const string Account = Fx.Account;
    const string Origin = Fx.Host;
    static string Id(int n) => $"00000000-0000-4000-8000-{n:D12}";
    static JsonObject J(string s) => Rec.ParseObject(s);
    static byte[] Bytes() => Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-01T12:00:00.250Z", System.Globalization.CultureInfo.InvariantCulture);

    static EmailAddressDraft Draft(int n = 1, string? project = null)
        => new(Account, Origin, "capture.example.com", "Inbox capture", project, Now, Id(n), Bytes);

    static JsonObject Route(string id, string state = "active", string? project = null, string? rotatedTo = null, int revision = 1, string name = "Inbox capture", string? domain = "capture.example.com")
    {
        var row = J($$"""{"id":"{{id}}","name":"{{name}}","sender_email":"me@example.test","state":"{{state}}","created_at":"2026-06-01T00:00:00Z","updated_at":"2026-06-01T00:00:00Z","accept_after":"2026-06-01T00:00:00Z","revision":{{revision}}}""");
        row["project_id"] = project; row["rotated_to"] = rotatedTo; row["alias_domain"] = domain;
        return row;
    }

    [Fact]
    public void AddressHashUsesTheCrossRuntimeStringAndBodyHidesTheAddress()
    {
        var d = Draft();
        var address = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f@capture.example.com";
        Assert.Equal(address, d.Address);
        Assert.Equal(CloudText.Sha256Hex("[\"taskfold-email-alias\",1,\"" + address + "\"]"), d.Hash);
        Assert.Equal("2026-06-01T12:00:00.250Z", d.RequestedAt);
        var body = d.Body();
        Assert.DoesNotContain(address, body.ToJsonString());
        Assert.DoesNotContain("000102030405060708090a0b0c0d0e0f", body.ToJsonString());
        Assert.Equal(d.Hash, body.Str("alias_hash"));
        Assert.True(body["project_id"] is null && body.ContainsKey("project_id"));
        Assert.Equal(new[] { "alias_hash", "domain", "id", "name", "project_id", "requested_at" }, body.Select(p => p.Key).OrderBy(x => x, StringComparer.Ordinal));
        Assert.DoesNotContain("0001020304", d.ToString());
    }

    [Fact]
    public void DomainValidation()
    {
        Assert.True(EmailCaptureRules.Domain("capture.example.com"));
        foreach (var bad in new[] { "example", "Capture.example.com", "-a.example.com", "a..com", "a.c0m", "a.b.c1", new string('a', 64) + ".com" })
            Assert.False(EmailCaptureRules.Domain(bad), bad);
    }

    [Fact]
    public void OperationShapesAreEnforced()
    {
        var d = Draft(1);
        Assert.ThrowsAny<Exception>(() => new EmailAddressOperation("create", Id(2), 0, "capture.example.com", d));
        Assert.ThrowsAny<Exception>(() => new EmailAddressOperation("resume", Id(1), 3));
        Assert.ThrowsAny<Exception>(() => new EmailAddressOperation("pause", Id(1), 0));
        Assert.ThrowsAny<Exception>(() => new EmailAddressOperation("rotate", Id(1), 2, "capture.example.com", Draft(1)));
        Assert.ThrowsAny<Exception>(() => new EmailAddressOperation("explode", Id(1), 1));
        var rotate = new EmailAddressOperation("rotate", Id(1), 2, "capture.example.com", Draft(2));
        Assert.Equal(Id(2), rotate.Body().Obj("replacement")!.Str("id"));
        Assert.Equal(2, (int)rotate.Body()["revision"]!);
        Assert.Equal("""{"id":"00000000-0000-4000-8000-000000000001","revision":3,"domain":"capture.example.com"}""", new EmailAddressOperation("resume", Id(1), 3, "capture.example.com").Body().ToJsonString());
        Assert.Equal("""{"id":"00000000-0000-4000-8000-000000000001","revision":0}""", new EmailAddressOperation("revoke", Id(1)).Body().ToJsonString());
    }

    [Fact]
    public void RouteRowsAreStrict()
    {
        Assert.Equal("capture.example.com", EmailRoute.Parse(Route(Id(1))).Domain);
        Assert.Null(EmailRoute.Parse(Route(Id(1), "revoked", domain: null)).Domain);
        Assert.ThrowsAny<Exception>(() => EmailRoute.Parse(Route(Id(1), "active", domain: null)));
        Assert.ThrowsAny<Exception>(() => EmailRoute.Parse(Route(Id(1), "enabled")));
        Assert.ThrowsAny<Exception>(() => EmailRoute.Parse(Route(Id(1), revision: 0)));
        var noSender = Route(Id(1)); noSender["sender_email"] = "not an address";
        Assert.ThrowsAny<Exception>(() => EmailRoute.Parse(noSender));
    }

    [Fact]
    public async Task ListSendsTheVersionHeaderAndValidatesAvailability()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/email-routes", 200, $$"""{"protocol":2,"account":"{{Account}}","available":true,"domain":"capture.example.com","routes":[{{Route(Id(1)).ToJsonString()}}] }""");
        var list = await new EmailCaptureClient(fx.Backend).ListAsync(Account, Origin);
        Assert.True(list.Available);
        Assert.Single(list.Routes);
        var req = fx.Http.Requests[0];
        Assert.Equal("https://example.test/functions/v1/email-routes", req.Url);
        Assert.Equal("2", req.Header("X-Taskfold-Email"));
        Assert.Null(req.Header("X-Taskfold-Email-Domain"));
        Assert.Equal("no-store", req.Header("Cache-Control"));
        Assert.Equal("""{"action":"list","body":{}}""", req.Body);
    }

    [Fact]
    public async Task ListRejectsWrongProtocolAndInconsistentAvailability()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/email-routes", 200, $$"""{"protocol":1,"account":"{{Account}}","available":false,"domain":null,"routes":[]}""");
        await Assert.ThrowsAnyAsync<Exception>(() => new EmailCaptureClient(fx.Backend).ListAsync(Account, Origin));
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/email-routes", 200, $$"""{"protocol":2,"account":"{{Account}}","available":true,"domain":null,"routes":[]}""");
        await Assert.ThrowsAnyAsync<Exception>(() => new EmailCaptureClient(fx.Backend).ListAsync(Account, Origin));
    }

    [Fact]
    public async Task CreateSendsTheDomainHeaderAndChecksTheRoute()
    {
        await using var fx = new Fx();
        var d = Draft(1);
        fx.Http.Reply("POST", "/functions/v1/email-routes", 200, $$"""{"protocol":2,"account":"{{Account}}","route":{{Route(Id(1)).ToJsonString()}} }""");
        var route = await new EmailCaptureClient(fx.Backend).ApplyAsync(new EmailAddressOperation("create", Id(1), 0, "capture.example.com", d), Account, Origin);
        Assert.Equal(Id(1), route!.Id);
        var req = fx.Http.Requests[0];
        Assert.Equal("capture.example.com", req.Header("X-Taskfold-Email-Domain"));
        Assert.Equal("create", req.Json.Str("action"));
        Assert.Equal(d.Body().ToJsonString(), req.Json.Obj("body")!.ToJsonString());
    }

    [Fact]
    public async Task CreateRejectsARouteWithAnotherNameAndPauseRequiresPausedState()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/email-routes", 200, $$"""{"protocol":2,"account":"{{Account}}","route":{{Route(Id(1), name: "Other").ToJsonString()}} }""");
        var client = new EmailCaptureClient(fx.Backend);
        await Assert.ThrowsAnyAsync<Exception>(() => client.ApplyAsync(new EmailAddressOperation("create", Id(1), 0, "capture.example.com", Draft(1)), Account, Origin));
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/email-routes", 200, $$"""{"protocol":2,"account":"{{Account}}","route":{{Route(Id(1), "active").ToJsonString()}} }""");
        await Assert.ThrowsAnyAsync<Exception>(() => client.ApplyAsync(new EmailAddressOperation("pause", Id(1), 1), Account, Origin));
        Assert.Null(fx.Http.Requests[^1].Header("X-Taskfold-Email-Domain"));
    }

    [Fact]
    public async Task RotateNeedsTheReplacedRouteRevokedAndLinked()
    {
        await using var fx = new Fx();
        var op = new EmailAddressOperation("rotate", Id(1), 2, "capture.example.com", Draft(2));
        fx.Http.Reply("POST", "/functions/v1/email-routes", 200, $$"""{"protocol":2,"account":"{{Account}}","route":{{Route(Id(2)).ToJsonString()}},"replaced":{{Route(Id(1), "revoked", rotatedTo: Id(2), revision: 3).ToJsonString()}} }""");
        var client = new EmailCaptureClient(fx.Backend);
        Assert.Equal(Id(2), (await client.ApplyAsync(op, Account, Origin))!.Id);
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/email-routes", 200, $$"""{"protocol":2,"account":"{{Account}}","route":{{Route(Id(2)).ToJsonString()}},"replaced":{{Route(Id(1), "revoked", rotatedTo: Id(5), revision: 3).ToJsonString()}} }""");
        await Assert.ThrowsAnyAsync<Exception>(() => client.ApplyAsync(op, Account, Origin));
    }

    [Fact]
    public async Task CancellingASetupIsARevokeAtRevisionZero()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/email-routes", 200, $$"""{"protocol":2,"account":"{{Account}}","id":"{{Id(1)}}","cancelled":true}""");
        var client = new EmailCaptureClient(fx.Backend);
        Assert.Null(await client.ApplyAsync(new EmailAddressOperation("revoke", Id(1)), Account, Origin));
        Assert.Equal("""{"action":"revoke","body":{"id":"00000000-0000-4000-8000-000000000001","revision":0}}""", fx.Http.Requests[0].Body);
        await Assert.ThrowsAnyAsync<Exception>(() => client.ApplyAsync(new EmailAddressOperation("revoke", Id(1), 4), Account, Origin));
    }
}
