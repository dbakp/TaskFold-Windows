using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class AutomationAccessTests
{
    const string Account = Fx.Account;
    const string Origin = Fx.Host;
    const string KeyId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    static byte[] Bytes() => Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    static JsonObject J(string s) => Rec.ParseObject(s);

    static AutomationKeyDraft Draft(string? name = null, int days = 30)
        => new(Account, Origin, name ?? "Build script", [AutomationScope.Read, AutomationScope.Create], days, KeyId, Bytes);

    static JsonObject KeyRow(string created = "2026-05-31T00:00:00Z", string expires = "2026-06-30T00:00:00Z")
        => J($$"""{"id":"{{KeyId}}","name":"Build script","prefix":"tfk_v1_aaaaaaaa","scopes":["tasks:create","tasks:read"],"created_at":"{{created}}","expires_at":"{{expires}}","revoked_at":null,"last_used_at":null}""");

    [Fact]
    public void DraftSecretAndBodyMatchTheMacVector()
    {
        var d = Draft();
        var expected = "tfk_v1_" + KeyId.Replace("-", "") + "_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";
        Assert.Equal(expected, d.SecretForOneTimeReview);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expected))).ToLowerInvariant();
        var body = d.Body();
        Assert.Equal(hash, body.Str("token_hash"));
        Assert.Equal(new[] { "id", "name", "scopes", "token_hash", "ttl_days" }, body.Select(p => p.Key).OrderBy(x => x));
        Assert.DoesNotContain(expected, body.ToJsonString());
        Assert.Equal("""["tasks:create","tasks:read"]""", body["scopes"]!.ToJsonString());
        Assert.DoesNotContain(expected, d.ToString());
    }

    [Fact]
    public void DraftRejectsBadSettingsBeforeDrawingEntropy()
    {
        var drew = false;
        Func<byte[]> spy = () => { drew = true; return Bytes(); };
        Assert.ThrowsAny<Exception>(() => new AutomationKeyDraft(Account, Origin, "  ", [AutomationScope.Read], 30, KeyId, spy));
        Assert.ThrowsAny<Exception>(() => new AutomationKeyDraft(Account, Origin, "x", [], 30, KeyId, spy));
        Assert.ThrowsAny<Exception>(() => new AutomationKeyDraft(Account, Origin, "x", [AutomationScope.Read], 31, KeyId, spy));
        Assert.ThrowsAny<Exception>(() => new AutomationKeyDraft(Account, Origin, "x\u0007y", [AutomationScope.Read], 30, KeyId, spy));
        Assert.ThrowsAny<Exception>(() => new AutomationKeyDraft(Account, "http://example.test", "x", [AutomationScope.Read], 30, KeyId, spy));
        Assert.ThrowsAny<Exception>(() => new AutomationKeyDraft(Account, Origin, "x", [AutomationScope.Read], 30, CloudText.NilId, spy));
        Assert.False(drew);
        Assert.ThrowsAny<Exception>(() => new AutomationKeyDraft(Account, Origin, "x", [AutomationScope.Read], 30, KeyId, () => new byte[31]));
    }

    [Fact]
    public void ScopesHaveTheFiveWireNames()
    {
        Assert.Equal(new[] { "tasks:read", "tasks:create", "tasks:update", "tasks:complete", "tasks:delete" }, AutomationScopes.All.Select(AutomationScopes.Wire));
        Assert.Equal(AutomationScope.Complete, AutomationScopes.Parse("tasks:complete"));
        Assert.Null(AutomationScopes.Parse("tasks:admin"));
    }

    [Fact]
    public void KeyRowsAreStrictlyValidated()
    {
        var key = AutomationKey.Parse(KeyRow());
        Assert.Equal(KeyId, key.Id);
        Assert.Null(key.Revoked);
        foreach (var (k, v) in new (string, JsonNode?)[] { ("prefix", "tfk_v1_bbbbbbbb"), ("scopes", new JsonArray("tasks:read", "tasks:read")), ("scopes", new JsonArray("tasks:read", "tasks:nope")),
                     ("scopes", new JsonArray()), ("name", " "), ("created_at", "yesterday"), ("revoked_at", "soon") })
        {
            var row = KeyRow(); row[k] = v;
            Assert.ThrowsAny<Exception>(() => AutomationKey.Parse(row));
        }
        Assert.True(key.Active(DateTimeOffset.Parse("2026-06-02T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.False(key.Active(DateTimeOffset.Parse("2026-07-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void PageCursorMustBeTheLastKeyId()
    {
        var page = AutomationKeyPage.Parse(J($$"""{"account":"{{Account}}","keys":[{{KeyRow().ToJsonString()}}],"next_cursor":"{{KeyId}}"}"""), Account);
        Assert.Equal(KeyId, page.NextCursor);
        Assert.ThrowsAny<Exception>(() => AutomationKeyPage.Parse(J($$"""{"account":"{{Account}}","keys":[{{KeyRow().ToJsonString()}}],"next_cursor":"cccccccc-bbbb-4ccc-8ddd-eeeeeeeeeeee"}"""), Account));
        Assert.ThrowsAny<Exception>(() => AutomationKeyPage.Parse(J($$"""{"account":"someone-else","keys":[],"next_cursor":null}"""), Account));
    }

    [Fact]
    public async Task ListUsesTheEnvelopeAndHeaders()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/automation-keys", 200, $$"""{"account":"{{Account}}","keys":[],"next_cursor":null}""");
        var page = await new AutomationClient(fx.Backend).ListAsync(Account, Origin, null, true);
        Assert.Empty(page.Keys);
        var req = fx.Http.Requests[0];
        Assert.Equal("https://example.test/functions/v1/automation-keys", req.Url);
        Assert.Equal("POST", req.Method.Method);
        Assert.Equal("1", req.Header("X-Taskfold-Automation"));
        Assert.Equal("no-store", req.Header("Cache-Control"));
        Assert.Equal("Bearer access-1", req.Header("Authorization"));
        Assert.True(Rec.Same(J("""{"action":"list","body":{"limit":50,"include_inactive":true}}"""), req.Json));
    }

    [Fact]
    public async Task RegisteringSendsOnlyTheHashAndChecksTheEcho()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/automation-keys", 200, $$"""{"account":"{{Account}}","key":{{KeyRow().ToJsonString()}} }""");
        var d = Draft();
        var key = await new AutomationClient(fx.Backend, fx.Time).RegisterAsync(d);
        Assert.Equal(KeyId, key.Id);
        var sent = fx.Http.Requests[0];
        Assert.Equal("create", sent.Json!.Str("action"));
        Assert.DoesNotContain(d.SecretForOneTimeReview, sent.Body);
        Assert.Equal(d.Body().ToJsonString(), sent.Json!.Obj("body")!.ToJsonString());
    }

    [Fact]
    public async Task RegisteringRejectsAnEchoWithDifferentScopesOrLifetime()
    {
        await using var fx = new Fx();
        var wrong = KeyRow(expires: "2026-09-01T00:00:00Z");
        fx.Http.Reply("POST", "/functions/v1/automation-keys", 200, $$"""{"account":"{{Account}}","key":{{wrong.ToJsonString()}} }""");
        await Assert.ThrowsAnyAsync<Exception>(() => new AutomationClient(fx.Backend).RegisterAsync(Draft()));
    }

    [Fact]
    public async Task RevokeAndCancelBindTheirAnswers()
    {
        await using var fx = new Fx();
        var revoked = KeyRow(); revoked["revoked_at"] = "2026-06-01T00:00:00Z";
        fx.Http.Reply("POST", "/functions/v1/automation-keys", 200, $$"""{"account":"{{Account}}","key":{{revoked.ToJsonString()}} }""");
        var client = new AutomationClient(fx.Backend);
        Assert.NotNull((await client.RevokeAsync(KeyId, Account, Origin)).Revoked);
        Assert.True(Rec.Same(J($$"""{"action":"revoke","body":{"id":"{{KeyId}}"} }"""), fx.Http.Requests[0].Json));
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/automation-keys", 200, $$"""{"account":"{{Account}}","id":"{{KeyId}}","cancelled":true}""");
        await client.CancelAsync(KeyId, Account, Origin);
        Assert.True(Rec.Same(J($$"""{"action":"cancel","body":{"id":"{{KeyId}}"} }"""), fx.Http.Requests[1].Json));
    }

    [Fact]
    public async Task ARequestForAnotherAccountOrOriginIsRefusedBeforeTheNetwork()
    {
        await using var fx = new Fx();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AutomationClient(fx.Backend).ListAsync("99999999-2222-4333-8444-555555555555", Origin));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AutomationClient(fx.Backend).ListAsync(Account, "https://other.test"));
        Assert.Empty(fx.Http.Requests);
    }
}

public class AutomationEnrollmentTests
{
    [Fact]
    public void Base64UrlHasNoPaddingOrUnsafeCharacters()
    {
        Assert.Equal("-_8", CloudText.Base64Url([0xfb, 0xff]));
        Assert.Equal(43, CloudText.Base64Url(new byte[32]).Length);
    }

    [Fact]
    public void ValidatorsCountScalarsAndBytes()
    {
        Assert.True(CloudText.Name(new string('a', 80)));
        Assert.False(CloudText.Name(new string('a', 81)));
        Assert.False(CloudText.Name(string.Concat(Enumerable.Repeat("\U0001F600", 81))));
        Assert.False(CloudText.Name("a​b"));
        Assert.True(CloudText.CanonicalId("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"));
        Assert.False(CloudText.CanonicalId("AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE"));
        Assert.Null(CloudText.Origin("https://example.test/path"));
        Assert.Null(CloudText.Origin("https://user@example.test"));
        Assert.Equal("https://example.test:8443", CloudText.Origin("https://example.test:8443"));
    }
}
