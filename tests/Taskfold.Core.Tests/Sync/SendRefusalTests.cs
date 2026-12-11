using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of the Mac's refusal handling (5084feea): a refused write never stalls the read or the writes behind it.</summary>
public sealed class SendRefusalTests
{
    static Mutation Post(string table, string id) => new() { Table = table, RecordId = id, Method = Mutation.Post, Fields = new JsonObject { ["id"] = id, ["user_id"] = Fx.Account, ["name"] = id } };

    [Fact]
    public void ARefusedHeadMovesBehindIndependentWrites()
    {
        var bad = Post("projects", "a"); var good = Post("projects", "b");
        var rotated = SendRefusal.Rotated([bad, good], new HashSet<string> { bad.Id });
        Assert.Equal([good.Id, bad.Id], rotated!.Select(m => m.Id));
    }

    [Fact]
    public void ARefusedHeadKeepsItsPlaceBeforeALaterWriteToTheSameRecord()
    {
        var bad = Post("projects", "a"); var later = Post("projects", "A");
        Assert.Null(SendRefusal.Rotated([bad, later, Post("projects", "b")], new HashSet<string> { bad.Id }));
    }

    [Fact]
    public void NothingMovesWhenEveryWriteWasRefused()
    {
        var a = Post("projects", "a"); var b = Post("projects", "b");
        Assert.Null(SendRefusal.Rotated([a, b], new HashSet<string> { a.Id, b.Id }));
    }

    [Theory]
    [InlineData(BackendErrorKind.Rejected, true)]
    [InlineData(BackendErrorKind.InvalidRequest, true)]
    [InlineData(BackendErrorKind.Conflict, false)]
    [InlineData(BackendErrorKind.AuthRequired, false)]
    [InlineData(BackendErrorKind.Offline, false)]
    [InlineData(BackendErrorKind.Transient, false)]
    [InlineData(BackendErrorKind.WorkspaceChanged, false)]
    public void OnlyPlainRefusalsCount(BackendErrorKind kind, bool refusal)
        => Assert.Equal(refusal, SendRefusal.IsRefusal(new BackendException(kind, "x")));

    [Fact]
    public async Task ARefusedWriteIsParkedTheOthersAreSentAndTheReadStillRuns()
    {
        await using var fx = new Fx();
        fx.ServeReads();
        fx.Http.On(r => r.Is("POST", "/rest/v1/projects") && r.Body.Contains("\"bad\""),
            (_, _) => Task.FromResult(FakeHandler.Response(400, """{"code":"23514","message":"new row violates check constraint"}""")));
        fx.Http.ReplyWith("POST", "/rest/v1/projects", r => (201, r.Body.StartsWith('[') ? r.Body : "[" + r.Body + "]"));
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.InitializeAsync();
        await engine.CommitAsync([Post("projects", "bad"), Post("projects", "good")]);

        var state = await engine.SyncNowAsync();

        Assert.Contains(fx.Http.Matching("POST", "/rest/v1/projects"), r => r.Body.Contains("\"good\""));
        Assert.NotEmpty(fx.Http.Matching("GET", "/rest/v1/"));
        Assert.Equal("bad", Assert.Single(engine.Snapshot.Pending).RecordId);
        Assert.Equal(SyncStatus.Idle, state.Status);
        Assert.True(state.Blocked);
        Assert.StartsWith("1 saved change couldn't be applied", state.Message);

        // An automatic sync does not resend it.
        var sentBad = fx.Http.Matching("POST", "/rest/v1/projects").Count(r => r.Body.Contains("\"bad\""));
        await engine.SyncNowAsync();
        Assert.Equal(sentBad, fx.Http.Matching("POST", "/rest/v1/projects").Count(r => r.Body.Contains("\"bad\"")));

        // An explicit sync tries it once more.
        engine.RetryRefused();
        await engine.SyncNowAsync();
        Assert.Equal(sentBad + 1, fx.Http.Matching("POST", "/rest/v1/projects").Count(r => r.Body.Contains("\"bad\"")));
    }
}
