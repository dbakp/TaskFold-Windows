using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of the Mac's TaskFileUploadTests (journal, encrypted vault, upload model, read admission, request shapes).</summary>
public class TaskFileUploadTests
{
    const string Account = "ec990000-0000-4000-8000-000000000001", Origin = "https://files.example";
    static readonly TaskFileTarget Target = new("ec990000-0000-4000-8000-000000000002", "ec990000-0000-4000-8000-000000000003", "ec990000-0000-4000-8000-000000000004", "ec990000-0000-4000-8000-000000000005");
    const string StoredObject = "ec990000-0000-4000-8000-000000000006";

    static TaskFileUploadJournal Journal(byte[]? bytes = null, string name = "Workshop.txt", string type = "text/plain")
        => TaskFileUploadJournal.Create(Account, Origin, Target, bytes ?? Encoding.UTF8.GetBytes("Private workshop notes"), name, type);

    static byte[] Publication(TaskFileUploadJournal j, string state = "published")
    {
        JsonNode? attachment = state == "published"
            ? new JsonObject { ["id"] = j.Id, ["storage_object_id"] = StoredObject, ["name"] = j.Name, ["size"] = j.Intent.ByteCount, ["type"] = j.Intent.Type, ["sha256"] = j.Intent.Sha256, ["uploadedAt"] = "2026-11-01T22:00:00Z" }
            : null;
        return Encoding.UTF8.GetBytes(new JsonObject { ["receipt"] = new JsonObject { ["protocol"] = 1, ["account"] = j.Account, ["operation_id"] = j.Id, ["target"] = j.Target.ToJson(), ["state"] = state, ["attachment"] = attachment } }.ToJsonString());
    }

    static byte[] SenderStop(TaskFileUploadJournal j) => Encoding.UTF8.GetBytes(new JsonObject { ["receipt"] = new JsonObject { ["protocol"] = 1, ["sender_stop_protocol"] = 1, ["account"] = j.Account, ["operation_id"] = j.Id, ["state"] = "cancelled" } }.ToJsonString());

    sealed class Peer : ITaskFileUploadTransport
    {
        public readonly List<(string Action, TaskFileUploadJournal Journal)> Calls = [];
        public readonly Dictionary<string, byte[]> Applied = [];
        public bool Lose, Malformed, Unreserved;
        public TaskCompletionSource? Hold;
        public Func<TaskFileUploadJournal, Task>? BeforeSend;

        public async Task<byte[]> ReplyAsync(TaskFileUploadJournal journal, string action, CancellationToken ct)
        {
            if (BeforeSend is not null) await BeforeSend(journal);
            Calls.Add((action, journal));
            if (Unreserved && action == "publish") throw new HttpRequestException("offline");
            if (Unreserved && action == "cancel") return SenderStop(journal);
            byte[] response;
            if (Applied.TryGetValue(journal.Id, out var saved)) response = saved;
            else if (action == "publish") { response = Publication(journal); Applied[journal.Id] = response; }
            else response = Publication(journal, action == "cancel" ? "cancelled" : "reserved");
            if (Hold is { } hold) { await hold.Task; }
            if (Lose) { Lose = false; throw new HttpRequestException("lost"); }
            return Malformed ? Encoding.UTF8.GetBytes("{}") : response;
        }
    }

    sealed class FaultIO(ITaskFileJournalIO inner) : ITaskFileJournalIO
    {
        public bool FailWrite, FailRead;
        public byte[]? Read(string key) => FailRead ? throw new IOException("unreadable") : inner.Read(key);
        public void Write(byte[] data, string key) { if (FailWrite) throw new IOException("write"); inner.Write(data, key); }
        public void Remove(string key) => inner.Remove(key);
    }

    static TaskFileUploadModel Model(TaskFileUploadVault vault, Peer peer, Func<bool>? current = null, Func<bool>? allowed = null, Func<Task>? confirmed = null)
        => new(Account, Origin, Target, vault, peer, current ?? (() => true), allowed, confirmed);

    static async Task<TaskFileUploadModel> Loaded(TaskFileUploadVault vault, Peer peer, Func<bool>? current = null)
    {
        var m = Model(vault, peer, current); await m.LoadAsync(); return m;
    }

    // ---- journal

    const string SqlUpload = """
        {"intent":{"operation_id":"21031385-53e2-4e5d-b657-3b414af3535b","target":{"team_id":"d5019f47-4134-4294-b682-48070ddf511f","project_id":"90e9b494-491b-4b3b-93d2-2fb3c01ce7db","task_id":"a70e09c5-e31f-42da-adaf-0aeaf9810a7d","task_generation":"0ded5bdc-990d-4b59-adeb-b3ed3c194a69"},"name":"Workshop notes.txt","type":"text/plain","byte_count":5,"sha256":"2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"},
         "published":{"status":"published","receipt":{"state":"published","target":{"task_id":"a70e09c5-e31f-42da-adaf-0aeaf9810a7d","team_id":"d5019f47-4134-4294-b682-48070ddf511f","project_id":"90e9b494-491b-4b3b-93d2-2fb3c01ce7db","task_generation":"0ded5bdc-990d-4b59-adeb-b3ed3c194a69"},"account":"190ace7e-9663-4093-bfec-6acef6263d4e","protocol":1,"attachment":{"id":"21031385-53e2-4e5d-b657-3b414af3535b","name":"Workshop notes.txt","size":5,"type":"text/plain","sha256":"2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824","uploadedAt":"2026-11-01T22:14:49.301467+00:00","storage_object_id":"5ba8614c-4c23-4041-83b0-968d4fb3c71b"},"operation_id":"21031385-53e2-4e5d-b657-3b414af3535b"}}}
        """;

    const string SqlSenderStop = """
        {"wire":{"intent":{"operation_id":"48b1281a-ac64-411b-a92c-048af61bf38a","target":{"team_id":"92e68189-9115-4d5c-b6f2-db81aca04df0","project_id":"0b2daf21-e6f6-47a2-bf7d-bcd47a01adcd","task_id":"81c453e1-2b29-4951-936e-8e0aab2bad56","task_generation":"02aad377-3220-4727-862c-2f673a0c1ee7"},"name":"Workshop notes.txt","type":"text/plain","byte_count":5,"sha256":"2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"},
         "reply":{"receipt":{"state":"cancelled","account":"a227a53a-5d1c-401c-8fba-acdea1099581","protocol":1,"operation_id":"48b1281a-ac64-411b-a92c-048af61bf38a","sender_stop_protocol":1}}}}
        """;

    const string NativeProvider = """
        {"intent":{"name":"Native provider proof.txt","type":"text/plain","sha256":"f25d6efc76a3dc560b99c29e8a1b8fef23b17f13510feb1a15420bab7a3f3ff9","target":{"task_id":"ec240000-0000-4000-8000-000000000002","team_id":"ec240000-0000-4000-8000-000000000004","project_id":"ec240000-0000-4000-8000-000000000003","task_generation":"ec240000-0000-4000-8000-000000000071"},"byte_count":24,"operation_id":"b2d22aba-daa5-43ba-a509-2e07e57cd556"},
         "reply":{"receipt":{"state":"published","target":{"task_id":"ec240000-0000-4000-8000-000000000002","team_id":"ec240000-0000-4000-8000-000000000004","project_id":"ec240000-0000-4000-8000-000000000003","task_generation":"ec240000-0000-4000-8000-000000000071"},"account":"ec240000-0000-4000-8000-000000000001","protocol":1,"attachment":{"id":"b2d22aba-daa5-43ba-a509-2e07e57cd556","name":"Native provider proof.txt","size":24,"type":"text/plain","sha256":"f25d6efc76a3dc560b99c29e8a1b8fef23b17f13510feb1a15420bab7a3f3ff9","uploadedAt":"2026-11-02T01:55:04.13475+00:00","storage_object_id":"1b2660d4-e71d-4a1d-9861-ffd7fc4ee365"},"operation_id":"b2d22aba-daa5-43ba-a509-2e07e57cd556"}},
         "account":"ec240000-0000-4000-8000-000000000001","origin":"https://synthetic.example"}
        """;

    static TaskFileTarget TargetOf(JsonObject intent) => TaskFileTarget.TryParse(intent["target"])!;

    [Fact]
    public void ActualOwnSqlReceiptRoundTripsAndKeepsOriginalFile()
    {
        var fixture = Rec.ParseObject(SqlUpload); var intent = fixture.Obj("intent")!; var published = fixture.Obj("published")!;
        var saved = TaskFileUploadJournal.Create(published.Obj("receipt")!.Str("account")!, Origin, TargetOf(intent), "hello"u8.ToArray(), intent.Str("name")!, intent.Str("type")!, intent.Str("operation_id"));
        var confirmed = saved.MarkingAttempted().Receiving(Encoding.UTF8.GetBytes(new JsonObject { ["receipt"] = published["receipt"]!.DeepClone() }.ToJsonString()));
        Assert.Equal(TaskFilePhase.Published, confirmed.Phase);
        Assert.Equal(saved.Bytes, confirmed.Bytes);
        Assert.Equal(confirmed, TaskFileUploadJournal.Deserialize(confirmed.Serialize()));
    }

    [Fact]
    public void ActualNativeProviderReplyConfirmsAColdOriginal()
    {
        var wire = Rec.ParseObject(NativeProvider); var intent = wire.Obj("intent")!;
        var source = TaskFileUploadJournal.Create(wire.Str("account")!, wire.Str("origin")!, TargetOf(intent), Encoding.UTF8.GetBytes("Native provider original"), intent.Str("name")!, intent.Str("type")!, intent.Str("operation_id")).MarkingAttempted();
        var cold = TaskFileUploadJournal.Deserialize(source.Serialize());
        var confirmed = cold.Receiving(Encoding.UTF8.GetBytes(wire.Obj("reply")!.ToJsonString()));
        Assert.Equal(TaskFilePhase.Published, confirmed.Phase);
        Assert.Equal(source.Bytes, confirmed.Bytes);
    }

    [Fact]
    public void QueuedAndAttemptedJournalsRoundTripWithoutExposingDescriptions()
    {
        var queued = Journal();
        foreach (var value in new[] { queued, queued.MarkingAttempted() })
        {
            Assert.Equal(value, TaskFileUploadJournal.Deserialize(value.Serialize()));
            Assert.DoesNotContain(value.Name, value.ToString()); Assert.DoesNotContain(Account, value.ToString());
        }
    }

    [Fact]
    public void ActualOwnSqlUnknownSenderStopClosesAndColdRestoresOriginal()
    {
        var wire = Rec.ParseObject(SqlSenderStop).Obj("wire")!; var intent = wire.Obj("intent")!; var reply = wire.Obj("reply")!;
        var value = TaskFileUploadJournal.Create(reply.Obj("receipt")!.Str("account")!, Origin, TargetOf(intent), "hello"u8.ToArray(), intent.Str("name")!, intent.Str("type")!, intent.Str("operation_id")).MarkingAttempted();
        var stopped = value.Receiving(Encoding.UTF8.GetBytes(reply.ToJsonString()));
        Assert.Equal(TaskFilePhase.Cancelled, stopped.Phase); Assert.Equal(value.Bytes, stopped.Bytes); Assert.True(stopped.Resolved);
        Assert.Equal(stopped, TaskFileUploadJournal.Deserialize(stopped.Serialize()));
        Assert.Throws<BackendException>(() => stopped.Receiving(Publication(value)));
    }

    [Fact]
    public void MinimalSenderStopRejectsForeignUnknownAndPublishingClaims()
    {
        var value = Journal().MarkingAttempted();
        var original = Rec.ParseObject(Encoding.UTF8.GetString(SenderStop(value))).Obj("receipt")!;
        foreach (var (key, replacement) in new (string, JsonNode?)[] { ("sender_stop_protocol", 2), ("account", Rec.NewId()), ("operation_id", Rec.NewId()), ("state", "published"), ("attachment", null) })
        {
            var fields = original.Clone(); fields[key] = replacement;
            Assert.Throws<BackendException>(() => value.Receiving(Encoding.UTF8.GetBytes(new JsonObject { ["receipt"] = fields }.ToJsonString())));
        }
    }

    [Fact]
    public void DescriptorBoundsAndUnsafeFileNamesReject()
    {
        foreach (var name in new[] { "", ".", "..", "../secret", "folder\\secret", "bad\nname", new string('a', 241) }) Assert.Throws<BackendException>(() => Journal(name: name));
        foreach (var bytes in new[] { Array.Empty<byte>(), new byte[TaskFileRules.MaximumBytes + 1] }) Assert.Throws<BackendException>(() => Journal(bytes));
        foreach (var type in new[] { "text/html", "image/svg+xml", "TEXT/PLAIN" }) Assert.Throws<BackendException>(() => Journal(type: type));
        Journal(new byte[TaskFileRules.MaximumBytes], type: "application/octet-stream");
    }

    [Fact]
    public void TamperedBytesOrUnknownJournalFieldsCannotRecover()
    {
        var value = Journal();
        var raw = Rec.ParseObject(Encoding.UTF8.GetString(value.Serialize()));
        raw["bytes"] = Convert.ToBase64String("different"u8.ToArray());
        Assert.Throws<BackendException>(() => TaskFileUploadJournal.Deserialize(Encoding.UTF8.GetBytes(raw.ToJsonString())));
        raw = Rec.ParseObject(Encoding.UTF8.GetString(value.Serialize())); raw["future"] = true;
        Assert.Throws<BackendException>(() => TaskFileUploadJournal.Deserialize(Encoding.UTF8.GetBytes(raw.ToJsonString())));
    }

    [Fact]
    public void ReceiptRequiresExactOperationAccountTargetAndFileDescriptor()
    {
        var value = Journal().MarkingAttempted();
        var original = Rec.ParseObject(Encoding.UTF8.GetString(Publication(value)));
        foreach (var key in new[] { "account", "operation_id", "target", "protocol", "state" })
        {
            var fields = original.Obj("receipt")!.Clone(); fields[key] = "changed";
            Assert.Throws<BackendException>(() => value.Receiving(Encoding.UTF8.GetBytes(new JsonObject { ["receipt"] = fields }.ToJsonString())));
        }
        foreach (var key in new[] { "id", "storage_object_id", "name", "size", "type", "sha256", "uploadedAt" })
        {
            var fields = original.Obj("receipt")!.Clone(); var attachment = fields.Obj("attachment")!; attachment[key] = "changed";
            Assert.Throws<BackendException>(() => value.Receiving(Encoding.UTF8.GetBytes(new JsonObject { ["receipt"] = fields }.ToJsonString())));
        }
        Assert.Throws<BackendException>(() => Journal().Receiving(Publication(value)));
        Assert.Throws<BackendException>(() => value.Receiving(Publication(value, "attempted")));
    }

    [Fact]
    public void OnlyAuthenticatedTerminalStatesResolveAndKeepBytes()
    {
        var value = Journal().MarkingAttempted();
        foreach (var state in new[] { "published", "cancelled", "expired" })
        {
            var result = value.Receiving(Publication(value, state));
            Assert.True(result.Resolved); Assert.Equal(value.Bytes, result.Bytes); Assert.NotNull(result.Receipt);
        }
        var reserved = value.Receiving(Publication(value, "reserved")); Assert.False(reserved.Resolved); Assert.Null(reserved.Receipt);
    }

    // ---- encrypted store

    [Fact]
    public async Task CiphertextColdReadHasNoPlaintextAndIsBoundToOrigin()
    {
        var root = Path.Combine(Path.GetTempPath(), "taskfold-file-client-" + Guid.NewGuid().ToString("N"));
        try
        {
            var keys = new FileSecretVault(Path.Combine(root, "keys"), new PlainSecretProtector());
            var io = new TaskFileJournalFileIO(root, keys, Account, Origin);
            var source = Journal();
            await new TaskFileUploadVault(io).BeginAsync(source);
            var cipher = File.ReadAllBytes(io.FilePath);
            Assert.True(cipher.AsSpan().IndexOf(source.Bytes) < 0); Assert.True(cipher.AsSpan().IndexOf(Encoding.UTF8.GetBytes(source.Name)) < 0);
            var restored = await new TaskFileUploadVault(new TaskFileJournalFileIO(root, keys, Account, Origin)).PendingAsync(Account, Origin);
            Assert.Equal(source, restored);
            var other = new TaskFileJournalFileIO(root, keys, Account, "https://other.example");
            Assert.Throws<BackendException>(() => other.Read(TaskFileUploadJournal.StorageKeyFor(Account, Origin)));
            // a ciphertext moved to another origin's folder cannot be opened: the key name is part of the authenticated data
            Directory.CreateDirectory(Path.GetDirectoryName(other.FilePath)!); File.Copy(io.FilePath, other.FilePath);
            Assert.Throws<BackendException>(() => other.Read(TaskFileUploadJournal.StorageKeyFor(Account, "https://other.example")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CasRefusesStaleWindowAndCannotResurrectClearedJournal()
    {
        var vault = new TaskFileUploadVault(new MemoryTaskFileJournalIO());
        var source = Journal(); var attempted = source.MarkingAttempted();
        await vault.BeginAsync(source); await vault.ReplaceAsync(source, attempted);
        await Assert.ThrowsAsync<BackendException>(() => vault.ReplaceAsync(source, source));
        await Assert.ThrowsAsync<BackendException>(() => vault.ClearAsync(source));
        await vault.ClearAsync(attempted);
        await Assert.ThrowsAsync<BackendException>(() => vault.ReplaceAsync(attempted, source));
    }

    [Fact]
    public async Task MaximumBinaryFileFitsEncryptedRecoveryAndRealHttpEnvelope()
    {
        var root = Path.Combine(Path.GetTempPath(), "taskfold-file-client-" + Guid.NewGuid().ToString("N"));
        try
        {
            var value = Journal(Enumerable.Repeat((byte)255, TaskFileRules.MaximumBytes).ToArray(), type: "application/octet-stream");
            var vault = new TaskFileUploadVault(new TaskFileJournalFileIO(root, new FileSecretVault(Path.Combine(root, "keys"), new PlainSecretProtector()), Account, Origin));
            await vault.BeginAsync(value);
            Assert.Equal(value, await vault.PendingAsync(Account, Origin));
            var body = TaskFileClient.PublishBody(value.Intent, value.Bytes);
            Assert.True(body.Length <= TaskFileRules.MaximumStoredBytes);
            Assert.Equal(value.Bytes, Convert.FromBase64String(Rec.ParseObject(Encoding.UTF8.GetString(body)).Str("bytes_base64")!));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // ---- model

    static TaskFileUploadVault NewVault(out MemoryTaskFileJournalIO io) { io = new MemoryTaskFileJournalIO(); return new TaskFileUploadVault(io); }

    [Fact]
    public async Task UnreservedAttemptCanStopAndReleaseOnlyAfterRealProof()
    {
        var peer = new Peer { Unreserved = true }; var model = await Loaded(NewVault(out _), peer);
        await model.ChooseAsync("hello"u8.ToArray(), "hello.txt", "text/plain"); await model.ActAsync("publish");
        Assert.Equal(TaskFilePhase.Attempted, model.Pending?.Phase);
        await model.FinishAsync(); Assert.NotNull(model.Pending);
        await model.ActAsync("cancel");
        Assert.Equal(TaskFilePhase.Cancelled, model.Pending?.Phase); Assert.Equal("hello"u8.ToArray(), model.Pending?.Bytes); Assert.Empty(peer.Applied);
        await model.FinishAsync(); Assert.Null(model.Pending);
        Assert.Equal(["publish", "cancel"], peer.Calls.Select(c => c.Action));
    }

    [Fact]
    public async Task DurableAttemptPrecedesSendAndLostReplyRecoversSameIdentity()
    {
        var vault = NewVault(out _); var peer = new Peer { Lose = true };
        peer.BeforeSend = async j => { var durable = await vault.PendingAsync(Account, Origin); Assert.Equal(j, durable); Assert.Equal(TaskFilePhase.Attempted, durable?.Phase); };
        var model = await Loaded(vault, peer);
        await model.ChooseAsync("Private workshop notes"u8.ToArray(), "Workshop.txt", "text/plain"); await model.ActAsync("publish");
        Assert.Equal(TaskFilePhase.Attempted, model.Pending?.Phase); Assert.Single(peer.Applied);
        var cold = await Loaded(vault, peer); await cold.ActAsync("resolve");
        Assert.Equal(TaskFilePhase.Published, cold.Pending?.Phase); Assert.Single(peer.Applied);
        Assert.Equal([model.Pending!.Id, model.Pending.Id], peer.Calls.Select(c => c.Journal.Id));
    }

    [Fact]
    public async Task QueuedCancellationDoesNotSendAndStatusDoesNotMarkUnsentAttempted()
    {
        var vault = NewVault(out _); var peer = new Peer(); var model = await Loaded(vault, peer);
        await model.ChooseAsync("hello"u8.ToArray(), "hello.txt", "text/plain"); await model.ActAsync("resolve");
        Assert.Equal(TaskFilePhase.Queued, model.Pending?.Phase);
        await model.ActAsync("cancel");
        Assert.Null(model.Pending); Assert.Empty(peer.Calls); Assert.Null(await vault.PendingAsync(Account, Origin));
    }

    [Fact]
    public async Task WriteFailureAndAnotherPendingFilePreventNetworkAndReplacement()
    {
        var fault = new FaultIO(new MemoryTaskFileJournalIO()); var peer = new Peer(); var model = await Loaded(new TaskFileUploadVault(fault), peer);
        await model.ChooseAsync("hello"u8.ToArray(), "hello.txt", "text/plain"); var original = model.Pending;
        await model.ChooseAsync("other"u8.ToArray(), "other.txt", "text/plain"); Assert.Equal(original, model.Pending);
        fault.FailWrite = true; await model.ActAsync("publish");
        Assert.Empty(peer.Calls); Assert.Equal(original, model.Pending);
    }

    [Fact]
    public async Task AccountSwitchWhileAwaitingReplyKeepsAttemptedOriginalWithoutLateUiReceipt()
    {
        var vault = NewVault(out _); var current = true;
        var peer = new Peer { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var model = await Loaded(vault, peer, () => current);
        await model.ChooseAsync("hello"u8.ToArray(), "hello.txt", "text/plain");
        var sending = model.ActAsync("publish");
        await Wait.Until(() => peer.Calls.Count == 1, "send");
        current = false; model.Close(); peer.Hold.SetResult(); await sending;
        Assert.Null(model.Pending);
        var durable = await vault.PendingAsync(Account, Origin);
        Assert.Equal(TaskFilePhase.Attempted, durable?.Phase); Assert.Single(peer.Applied);
    }

    [Fact]
    public async Task DisabledPublicationStillLoadsAndResolvesSavedOriginal()
    {
        var vault = NewVault(out _); var source = Journal().MarkingAttempted(); await vault.BeginAsync(source);
        var peer = new Peer(); var model = Model(vault, peer, allowed: () => false);
        await model.LoadAsync(); await model.ActAsync("publish"); Assert.Empty(peer.Calls);
        await model.ActAsync("resolve");
        Assert.Equal("resolve", peer.Calls.First().Action); Assert.Equal(TaskFilePhase.Attempted, model.Pending?.Phase);
    }

    [Fact]
    public async Task MalformedReceiptCannotClearOrConfirmAndTerminalCopyClearsOnlyExplicitly()
    {
        var peer = new Peer { Malformed = true }; var model = await Loaded(NewVault(out _), peer);
        await model.ChooseAsync("hello"u8.ToArray(), "hello.txt", "text/plain"); await model.ActAsync("publish"); await model.FinishAsync();
        Assert.Equal(TaskFilePhase.Attempted, model.Pending?.Phase);
        peer.Malformed = false; await model.ActAsync("resolve");
        Assert.Equal(TaskFilePhase.Published, model.Pending?.Phase); Assert.NotNull(model.Pending?.Bytes);
        await model.FinishAsync(); Assert.Null(model.Pending); Assert.Single(peer.Applied);
    }

    [Fact]
    public async Task StaleWindowRequiresExplicitRefreshBeforeActingOnReplacement()
    {
        var vault = NewVault(out _); var peer = new Peer();
        var old = await Loaded(vault, peer); var other = await Loaded(vault, peer);
        await old.ChooseAsync("first"u8.ToArray(), "First.txt", "text/plain"); var first = old.Pending;
        await other.LoadAsync(); await other.ActAsync("cancel"); await other.ChooseAsync("second"u8.ToArray(), "Second.txt", "text/plain");
        var replacement = other.Pending;
        await old.ActAsync("publish");
        Assert.True(old.NeedsRefresh); Assert.False(old.CanPublish); Assert.Equal(first, old.Pending); Assert.Empty(peer.Calls);
        await old.ActAsync("cancel"); await old.ActAsync("resolve"); await old.FinishAsync();
        Assert.Equal(replacement, await vault.PendingAsync(Account, Origin));
        await old.LoadAsync();
        Assert.False(old.NeedsRefresh); Assert.Null(old.Message); Assert.Equal(replacement, old.Pending); Assert.Empty(peer.Calls);
        await old.ActAsync("publish");
        Assert.Equal(TaskFilePhase.Published, old.Pending?.Phase); Assert.Equal([replacement!.Id], peer.Calls.Select(c => c.Journal.Id));
    }

    [Fact]
    public async Task LateReplyCannotOverwriteAnotherWindowsConfirmationAndRefreshRecoversIt()
    {
        var vault = NewVault(out _); var peer = new Peer { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var first = await Loaded(vault, peer);
        await first.ChooseAsync("hello"u8.ToArray(), "Hello.txt", "text/plain");
        var sending = first.ActAsync("publish");
        await Wait.Until(() => peer.Calls.Count == 1, "send");
        var release = peer.Hold; peer.Hold = null;
        var second = await Loaded(vault, peer); await second.ActAsync("resolve");
        Assert.Equal(TaskFilePhase.Published, second.Pending?.Phase);
        release.SetResult(); await sending;
        Assert.True(first.NeedsRefresh); Assert.Equal(TaskFilePhase.Attempted, first.Pending?.Phase);
        await first.ActAsync("cancel"); Assert.Equal(["publish", "resolve"], peer.Calls.Select(c => c.Action));
        await first.LoadAsync(); Assert.Equal(second.Pending, first.Pending); Assert.False(first.NeedsRefresh); Assert.Null(first.Message);
        await first.FinishAsync(); Assert.Null(await vault.PendingAsync(Account, Origin)); Assert.Single(peer.Applied);
    }

    [Fact]
    public async Task FailedRefreshKeepsDisplayedOriginalAndBlocksWritesUntilReadSucceeds()
    {
        var fault = new FaultIO(new MemoryTaskFileJournalIO()); var peer = new Peer(); var model = await Loaded(new TaskFileUploadVault(fault), peer);
        await model.ChooseAsync("hello"u8.ToArray(), "Hello.txt", "text/plain"); var original = model.Pending;
        fault.FailRead = true; await model.LoadAsync();
        Assert.True(model.NeedsRefresh); Assert.Equal(original, model.Pending); Assert.True(model.Loaded); Assert.False(model.CanPublish);
        await model.ActAsync("publish"); await model.ActAsync("cancel"); await model.FinishAsync();
        Assert.Empty(peer.Calls); Assert.Equal(original, model.Pending);
        fault.FailRead = false; await model.LoadAsync();
        Assert.False(model.NeedsRefresh); Assert.Null(model.Message); Assert.Equal(original, model.Pending); Assert.True(model.CanPublish);
    }

    [Fact]
    public async Task InitialUnreadableRecoveryCannotBeReplacedAndSuccessfulRefreshDoesNotSend()
    {
        var fault = new FaultIO(new MemoryTaskFileJournalIO()); var vault = new TaskFileUploadVault(fault); var peer = new Peer(); var source = Journal();
        await vault.BeginAsync(source); fault.FailRead = true;
        var model = Model(vault, peer); await model.LoadAsync();
        Assert.False(model.Loaded); Assert.True(model.NeedsRefresh);
        await model.ChooseAsync("replacement"u8.ToArray(), "Other.txt", "text/plain"); Assert.Null(model.Pending);
        fault.FailRead = false; await model.LoadAsync();
        Assert.Equal(source, model.Pending); Assert.Null(model.Message); Assert.False(model.NeedsRefresh); Assert.Empty(peer.Calls);
    }

    [Fact]
    public async Task RefreshObservesClearedRecoveryWithoutResurrectingOrSending()
    {
        var vault = NewVault(out _); var peer = new Peer();
        var first = await Loaded(vault, peer); var second = await Loaded(vault, peer);
        await first.ChooseAsync("hello"u8.ToArray(), "Hello.txt", "text/plain");
        await second.LoadAsync(); await second.ActAsync("cancel"); await first.LoadAsync();
        Assert.Null(first.Pending); Assert.Null(first.Message); Assert.False(first.NeedsRefresh); Assert.Empty(peer.Calls);
    }

    [Fact]
    public async Task RefreshAfterLostNetworkReplyDoesNotPublishOrResolveAutomatically()
    {
        var peer = new Peer { Lose = true }; var model = await Loaded(NewVault(out _), peer);
        await model.ChooseAsync("hello"u8.ToArray(), "Hello.txt", "text/plain"); await model.ActAsync("publish");
        var attempted = model.Pending;
        Assert.False(model.NeedsRefresh); Assert.NotNull(model.Message);
        await model.LoadAsync(); Assert.Equal(attempted, model.Pending); Assert.Null(model.Message); Assert.Equal(["publish"], peer.Calls.Select(c => c.Action));
        await model.ActAsync("resolve"); Assert.Equal(TaskFilePhase.Published, model.Pending?.Phase); Assert.Single(peer.Applied);
    }

    [Theory]
    [InlineData("publish")]
    [InlineData("resolve")]
    [InlineData("cancel")]
    public async Task PublicationRefreshRunsAfterDurableReceiptForEveryAction(string action)
    {
        var vault = NewVault(out _); var peer = new Peer(); var refreshes = 0;
        var model = Model(vault, peer, confirmed: async () =>
        {
            refreshes++;
            var saved = await vault.PendingAsync(Account, Origin);
            Assert.Equal(TaskFilePhase.Published, saved?.Phase); Assert.Equal("original"u8.ToArray(), saved?.Bytes);
        });
        await model.LoadAsync(); await model.ChooseAsync("original"u8.ToArray(), "Original.txt", "text/plain");
        if (action != "publish") { peer.Lose = true; await model.ActAsync("publish"); Assert.Equal(0, refreshes); }
        await model.ActAsync(action);
        Assert.Equal(TaskFilePhase.Published, model.Pending?.Phase); Assert.Equal(1, refreshes);
        await model.ActAsync("resolve"); Assert.Equal(1, refreshes);
        await model.LoadAsync(); Assert.Equal(1, refreshes);
        Assert.NotNull(model.Pending?.Receipt);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("malformed")]
    [InlineData("scope-changed")]
    [InlineData("write-failed")]
    public async Task UnconfirmedStoppedOrForeignReplyNeverRefreshesWorkspace(string variant)
    {
        var fault = new FaultIO(new MemoryTaskFileJournalIO()); var peer = new Peer(); var current = true; var refreshes = 0;
        var model = Model(new TaskFileUploadVault(fault), peer, () => current, confirmed: () => { refreshes++; return Task.CompletedTask; });
        await model.LoadAsync(); await model.ChooseAsync("original"u8.ToArray(), "Original.txt", "text/plain");
        if (variant == "cancelled") { peer.Unreserved = true; await model.ActAsync("publish"); await model.ActAsync("cancel"); Assert.Equal(TaskFilePhase.Cancelled, model.Pending?.Phase); }
        else
        {
            peer.Malformed = variant == "malformed";
            peer.BeforeSend = _ => { if (variant == "scope-changed") current = false; if (variant == "write-failed") fault.FailWrite = true; return Task.CompletedTask; };
            await model.ActAsync("publish");
        }
        Assert.Equal(0, refreshes);
        if (variant != "scope-changed") Assert.Equal("original"u8.ToArray(), model.Pending?.Bytes);
    }

    // ---- read admission

    static JsonObject ReadingTask() => new() { ["id"] = Target.TaskId, ["task_generation"] = Target.TaskGeneration, ["project_id"] = Target.ProjectId, ["user_id"] = Rec.NewId(), ["title"] = "Shared workshop notes" };
    static JsonObject Project() => new() { ["id"] = Target.ProjectId };
    static IReadOnlyDictionary<string, TaskFileGrant> Grants(string role = "viewer") => new Dictionary<string, TaskFileGrant> { [Target.ProjectId] = new(Target.ProjectId, Target.TeamId, role) };
    static TaskFileTarget Admit(JsonObject task, IReadOnlyDictionary<string, TaskFileGrant>? grants = null, bool known = true, bool belongs = true, IReadOnlyList<JsonObject>? projects = null, bool enabled = true)
        => TaskFileReadAdmission.Target(Account, task, projects ?? [Project()], belongs, grants ?? Grants(), known ? new HashSet<string> { task.Id() } : new HashSet<string>(), enabled);

    [Fact]
    public void ViewerCanReadWithoutCreatorOwnershipOrWritePermission()
    {
        var task = ReadingTask();
        Assert.NotEqual(Account, task.Str("user_id"));
        Assert.Equal(Target, Admit(task));
    }

    [Fact]
    public void PausedAndArchivedAccessStillPermitsExistingFileReads()
    {
        foreach (var role in new[] { "viewer", "editor", "manager" }) Assert.Equal(Target, Admit(ReadingTask(), Grants(role)));
    }

    [Fact]
    public void FileReadsRequireLiveBoundaryNotHistoricalCustodyOrCreator()
    {
        var task = ReadingTask();
        Assert.Throws<BackendException>(() => Admit(task, belongs: false));
        Assert.Throws<BackendException>(() => Admit(task, enabled: false));
        Assert.Throws<BackendException>(() => Admit(task, known: false));
        Assert.Throws<BackendException>(() => Admit(task, new Dictionary<string, TaskFileGrant>())); // access revoked: known task history is not authority
        Assert.Throws<BackendException>(() => Admit(task, Grants("guest")));
    }

    [Fact]
    public void FileReadsRejectMissingDuplicateAndMovedProjects()
    {
        var task = ReadingTask(); var project = Project();
        Assert.Throws<BackendException>(() => Admit(task, projects: []));
        Assert.Throws<BackendException>(() => Admit(task, projects: [project, project]));
        var moved = task.Clone(); moved["project_id"] = Rec.NewId();
        Assert.Throws<BackendException>(() => Admit(moved)); Assert.False(TaskFileReadAdmission.Matches(Target, moved));
    }

    [Fact]
    public void ReadTargetCannotFollowReusedIdentityOrEmbeddedTask()
    {
        var task = ReadingTask();
        Assert.True(TaskFileReadAdmission.Matches(Target, task));
        var replaced = task.Clone(); replaced["task_generation"] = Rec.NewId();
        Assert.False(TaskFileReadAdmission.Matches(Target, replaced)); Assert.NotEqual(Target, Admit(replaced));
        foreach (var key in new[] { "id", "task_generation" })
        {
            var invalid = task.Clone(); invalid[key] = key == "id" ? task.Id() + "/child" : "";
            Assert.Throws<BackendException>(() => Admit(invalid));
        }
    }

    [Fact]
    public void TaskRefreshKeepsRemotePublicationBesideQueuedAttachmentEdits()
    {
        var original = new JsonObject { ["id"] = "old", ["name"] = "Old.txt" };
        var local = new JsonObject { ["id"] = "local", ["name"] = "Local.txt" };
        var value = Journal().MarkingAttempted();
        var shared = Rec.ParseObject(Encoding.UTF8.GetString(Publication(value))).Obj("receipt")!.Obj("attachment")!;
        var task = Fx.TaskRow("t1"); task["attachments"] = new JsonArray(original.Clone());
        var change = MutationCapture.ForPatch("tasks", task, new JsonObject { ["title"] = "Unsent title", ["attachments"] = new JsonArray(local.Clone()) });
        var snapshot = new Snapshot(); snapshot.Tables["tasks"] = [task.Clone()]; snapshot.Pending.Add(change);
        snapshot.Apply(change);
        var remote = task.Clone(); remote["attachments"] = new JsonArray(original.Clone(), shared.Clone());
        snapshot.MergeRemote(new Dictionary<string, List<JsonObject>> { ["tasks"] = [remote] });
        var merged = snapshot.Find("tasks", "t1")!;
        Assert.Equal("Unsent title", merged.Str("title"));
        /* the Mac's expectation is [shared, local]: the replaced "Old.txt" is gone */
        Assert.Equal(new[] { "Local.txt", "Workshop.txt" }, merged.Arr("attachments")!.OfType<JsonObject>().Select(a => a.StrOr("name")).Order());
        Assert.Contains(merged.Arr("attachments")!.OfType<JsonObject>(), a => a.Str("storage_object_id") == StoredObject);
        Assert.Single(snapshot.Pending); Assert.Same(change, snapshot.Pending[0]); // a read never rebases the queue
    }

    // ---- request shapes over the scripted HTTP fake

    [Fact]
    public async Task ActualBackendSendsFrozenBytesAndOnlyOperationForRecovery()
    {
        await using var fx = new Fx(); using var transport = new CloudTransport(fx.Backend, fx.Http);
        var value = TaskFileUploadJournal.Create(Fx.Account, Fx.Host, Target, Encoding.UTF8.GetBytes("Private workshop notes"), "Workshop.txt", "text/plain").MarkingAttempted();
        var client = new TaskFileClient(fx.Backend, transport);
        foreach (var action in new[] { "publish", "resolve", "cancel" })
        {
            fx.Http.Clear();
            fx.Http.On(r => r.Is("POST", "/functions/v1/task-files?action=" + action), (_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(Publication(value)) }));
            var reply = await client.ReplyAsync(value, action);
            Assert.Equal(TaskFilePhase.Published, value.Receiving(reply).Phase);
            var r = fx.Http.Requests.Last();
            Assert.Equal("https://example.test/functions/v1/task-files?action=" + action, r.Url); Assert.Equal("POST", r.Method.Method);
            Assert.Equal("Bearer access-1", r.Header("Authorization")); Assert.Equal("no-store", r.Header("Cache-Control"));
            Assert.True(Rec.Same(action == "publish"
                ? new JsonObject { ["intent"] = value.Intent.ToJson(), ["bytes_base64"] = Convert.ToBase64String(value.Bytes) }
                : new JsonObject { ["operation_id"] = value.Id }, r.Json));
        }
    }

    [Fact]
    public async Task BackendRejectsWrongSessionBeforeAnyNetworkRequest()
    {
        await using var fx = new Fx(); using var transport = new CloudTransport(fx.Backend, fx.Http);
        var other = Journal().MarkingAttempted(); // belongs to another account than the signed-in one
        await Assert.ThrowsAsync<BackendException>(() => new TaskFileClient(fx.Backend, transport).ReplyAsync(other, "publish"));
        await Assert.ThrowsAsync<BackendException>(() => new TaskFileClient(fx.Backend, transport).ReplyAsync(Journal(), "publish")); // queued: not attempted
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task BackendDownloadVerifiesActualBytesBeforeReturningCopy()
    {
        await using var fx = new Fx(); using var transport = new CloudTransport(fx.Backend, fx.Http);
        var value = Journal().MarkingAttempted();
        var attachment = Rec.ParseObject(Encoding.UTF8.GetString(Publication(value))).Obj("receipt")!.Obj("attachment")!;
        foreach (var correct in new[] { true, false })
        {
            fx.Http.Clear();
            fx.Http.On(r => r.Is("POST", "/functions/v1/task-files?action=download"), (_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(correct ? value.Bytes : new byte[value.Bytes.Length]) }));
            var client = new TaskFileClient(fx.Backend, transport);
            if (correct) Assert.Equal(value.Bytes, await client.DownloadAsync(attachment, Target));
            else await Assert.ThrowsAsync<BackendException>(() => client.DownloadAsync(attachment, Target));
            Assert.Equal("https://example.test/functions/v1/task-files?action=download", fx.Http.Requests.Last().Url);
        }
    }

    [Fact]
    public async Task DownloadWaitsOutARateLimitNoticeAtMostTwiceThenFails()
    {
        await using var fx = new Fx(); using var transport = new CloudTransport(fx.Backend, fx.Http);
        var value = Journal().MarkingAttempted();
        var attachment = Rec.ParseObject(Encoding.UTF8.GetString(Publication(value))).Obj("receipt")!.Obj("attachment")!;
        var slept = new List<TimeSpan>(); var calls = 0;
        fx.Http.On(r => r.Is("POST", "/functions/v1/task-files?action=download"), (_, _) =>
        {
            calls++;
            if (calls < 3)
            {
                var m = new HttpResponseMessage((System.Net.HttpStatusCode)429) { Content = new StringContent("""{"code":"rate_limited"}""") };
                m.Headers.TryAddWithoutValidation("Retry-After", "2");
                return Task.FromResult(m);
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(value.Bytes) });
        });
        var client = new TaskFileClient(fx.Backend, transport, (t, _) => { slept.Add(t); return Task.CompletedTask; });
        Assert.Equal(value.Bytes, await client.DownloadAsync(attachment, Target));
        Assert.Equal(3, calls); Assert.Equal(2 * 2 * 10, slept.Count);

        calls = -10; fx.Http.Clear(); slept.Clear();
        fx.Http.On(r => r.Is("POST", "/functions/v1/task-files?action=download"), (_, _) =>
        {
            var m = new HttpResponseMessage((System.Net.HttpStatusCode)429) { Content = new StringContent("""{"code":"rate_limited"}""") };
            m.Headers.TryAddWithoutValidation("Retry-After", "1");
            return Task.FromResult(m);
        });
        var e = await Assert.ThrowsAsync<BackendException>(() => client.DownloadAsync(attachment, Target));
        Assert.Equal(BackendErrorKind.RateLimited, e.Kind); Assert.Equal(6, fx.Http.Requests.Count);
    }

    [Fact]
    public void UnknownExtensionsUploadAsOpaqueBinaryInsteadOfBeingRefused()
    {
        Assert.Equal("application/pdf", TaskFileRules.TypeFor("Plan.PDF")); Assert.Equal("image/jpeg", TaskFileRules.TypeFor("a.jpeg")); Assert.Equal("text/plain", TaskFileRules.TypeFor("n.txt"));
        Assert.Equal("application/zip", TaskFileRules.TypeFor("a.zip")); Assert.Equal("application/octet-stream", TaskFileRules.TypeFor("sheet.xlsx")); Assert.Equal("application/octet-stream", TaskFileRules.TypeFor("noextension"));
        Assert.Equal("application/octet-stream", TaskFileRules.TypeFor("page.html")); Assert.Equal("application/octet-stream", TaskFileRules.TypeFor("logo.svg"));
    }

    [Fact]
    public void TheCanonicalOriginRefusesAnythingButABareHttpsOrigin()
    {
        Assert.Equal("https://files.example", TeamOrigin.Canonical("https://FILES.example/"));
        Assert.Equal("https://files.example", TeamOrigin.Canonical("https://files.example:443"));
        foreach (var bad in new[] { "http://files.example", "https://u@files.example", "https://files.example/x", "https://files.example?q=1", "https://files.example#f", "files.example" })
            Assert.Throws<BackendException>(() => TeamOrigin.Canonical(bad));
    }
}
