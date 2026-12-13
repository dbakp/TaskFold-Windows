using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Builds a small valid AAC-in-M4A container for previews and self tests (the bytes are structurally valid, not audible).</summary>
public static class SyntheticM4a
{
    static byte[] Be(long v, int w = 4) => Enumerable.Range(0, w).Select(i => (byte)(v >> (8 * (w - 1 - i)))).ToArray();
    static byte[] Atom(string type, params byte[][] parts) { var p = parts.SelectMany(x => x).ToArray(); return [.. Be(p.Length + 8), .. Encoding.ASCII.GetBytes(type), .. p]; }

    public static byte[] Valid(int milliseconds = 4200, int seed = 1)
    {
        var ticks = milliseconds * 44100L / 1000;
        var header = Atom("mdhd", Be(0), Be(0), Be(0), Be(44100), Be(ticks));
        var stsd = Atom("stsd", Be(0), Be(1), Atom("mp4a", new byte[28]));
        var trak = Atom("trak", Atom("mdia", header, Atom("hdlr", Be(0), Be(0), Encoding.ASCII.GetBytes("soun"), new byte[12]), Atom("minf", Atom("stbl", stsd))));
        var moov = Atom("moov", Atom("mvhd", Be(0), Be(0), Be(0), Be(44100), Be(ticks)), trak);
        var data = new byte[256]; new Random(seed).NextBytes(data);
        return [.. Atom("ftyp", Encoding.ASCII.GetBytes("M4A "), Be(0), Encoding.ASCII.GetBytes("isom")), .. moov, .. Atom("mdat", data)];
    }
}

/// <summary>A publishing service that never leaves the process: it can hold, lose or close a publication on demand.</summary>
public sealed class FakeAudioPublishing : IAudioPublishingTransport
{
    public readonly List<string> Calls = [];
    public bool LoseNext, ApplyBeforeLoss, Close;
    AudioCommentPublishedReceipt? _held;

    public static JsonObject ReceiptJson(AudioCommentPublication p, string published = "2026-12-05T09:30:00.250000Z")
    {
        var o = p.ToJson(); o.Remove("version");
        o["protocol"] = 1; o["author_id"] = p.Account; o["state"] = "published"; var at = DateTimeOffset.Parse(published, System.Globalization.CultureInfo.InvariantCulture);
        string Z(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        o["reserved_at"] = Z(at.AddMinutes(-1)); o["expires_at"] = Z(at.AddMinutes(10)); o["published_at"] = published;
        return o;
    }

    public Task<AudioCommentPublicationApproval> ReviewAsync(AudioCommentPublication p, CancellationToken ct)
    {
        Calls.Add("review");
        var o = new JsonObject
        {
            ["protocol"] = 1, ["account"] = p.Account, ["target"] = p.Target.ToJson(),
            ["audience"] = new JsonObject { ["kind"] = "personal", ["team_id"] = null, ["visibility"] = "personal" },
            ["expires_at"] = DateTimeOffset.UtcNow.AddMinutes(8).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture), ["token"] = new string('c', 64),
        };
        return Task.FromResult(AudioCommentPublicationApproval.Parse(o, p));
    }

    public Task<AudioCommentPublishedReceipt> PublishAsync(AudioCommentPublication p, byte[] audio, AudioCommentPublicationApproval? approval, CancellationToken ct)
    {
        Calls.Add("publish:" + p.OperationId);
        if (Close) return Task.FromException<AudioCommentPublishedReceipt>(new AudioCommentPublicationClosed(new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "closed" }, p));
        if (LoseNext) { LoseNext = false; if (ApplyBeforeLoss) _held = new AudioCommentPublishedReceipt(ReceiptJson(p), p); return Task.FromException<AudioCommentPublishedReceipt>(new BackendException(BackendErrorKind.Unconfirmed, AudioCommentClient.PublishUnconfirmed)); }
        return Task.FromResult(_held ??= new AudioCommentPublishedReceipt(ReceiptJson(p), p));
    }

    public Task<AudioCommentPublicationStatus> ResolveAsync(AudioCommentPublication p, bool close, CancellationToken ct)
    {
        Calls.Add(close ? "resolve:close" : "resolve:check");
        if (_held is { } h) return Task.FromResult<AudioCommentPublicationStatus>(new AudioCommentPublicationStatus.Published(h));
        if (close) return Task.FromResult<AudioCommentPublicationStatus>(new AudioCommentPublicationStatus.Closed(new AudioCommentPublicationClosed(new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "closed" }, p)));
        return Task.FromResult<AudioCommentPublicationStatus>(new AudioCommentPublicationStatus.Unconfirmed());
    }
}

/// <summary>A comment service over a fixed list.</summary>
public sealed class FakeAudioReader(string account, AudioCommentTarget target) : IAudioCommentReader
{
    public readonly List<AudioCommentRemote> Items = [];
    public readonly List<string> Removed = [];
    public bool FailDownload, FailList;
    public int Downloads;

    public AudioCommentRemote Add(string caption, int milliseconds, string published, string? author = null, int seed = 1)
    {
        var bytes = SyntheticM4a.Valid(milliseconds, seed);
        var id = (0xb100 + Items.Count * 3).ToString("x4");
        var p = new AudioCommentPublication(account, target, caption, AudioCommentClip.FromData(bytes).Descriptor, "f3f30000-0000-4000-8000-000000" + id + "01", "f3f30000-0000-4000-8000-000000" + id + "02", "f3f30000-0000-4000-8000-000000" + id + "03");
        var row = FakeAudioPublishing.ReceiptJson(p, published); row["author_id"] = author ?? account;
        var remote = new AudioCommentRemote(row, account, target);
        Items.Add(remote); Bytes[remote.Id] = bytes;
        return remote;
    }

    public readonly Dictionary<string, byte[]> Bytes = [];

    public Task<AudioCommentPage> PageAsync(AudioCommentTarget t, AudioCommentPageCursor? after, CancellationToken ct = default)
    {
        if (FailList) return Task.FromException<AudioCommentPage>(new BackendException(BackendErrorKind.Transient, AudioCommentClient.ReadFailed));
        var items = new JsonArray(Items.Select(i => (JsonNode?)i.Record.DeepClone()).ToArray());
        return Task.FromResult(new AudioCommentPage(Encoding.UTF8.GetBytes(new JsonObject { ["protocol"] = 1, ["account"] = account, ["items"] = items, ["next"] = null }.ToJsonString()), account, t, after));
    }

    public Task<AudioCommentClip> DownloadAsync(AudioCommentRemote comment, CancellationToken ct = default)
    {
        Downloads++;
        if (FailDownload) return Task.FromException<AudioCommentClip>(new BackendException(BackendErrorKind.Rejected, AudioCommentReadAdmission.Unavailable));
        return Task.FromResult(AudioCommentClip.Restoring(Bytes[comment.Id], comment.Publication.Descriptor));
    }

    public Task<AudioCommentRemoteRemoval> RemoveAsync(AudioCommentRemote comment, CancellationToken ct = default)
    {
        Removed.Add(comment.Id);
        var body = new JsonObject { ["protocol"] = 1, ["account"] = account, ["operation_id"] = comment.Publication.OperationId, ["comment_id"] = comment.Id, ["state"] = "retired" };
        return Task.FromResult(new AudioCommentRemoteRemoval(Encoding.UTF8.GetBytes(body.ToJsonString()), comment));
    }
}

/// <summary>One audio panel over scripted devices and services, with everything it did recorded.</summary>
public sealed class AudioRig
{
    public const string Account = "f3f30000-0000-4000-8000-000000000001";
    public static readonly AudioCommentTarget Target = new("f3f30000-0000-4000-8000-000000000002", "f3f30000-0000-4000-8000-000000000003", null);

    public AudioCommentsPanel Panel = null!;
    public AudioCommentsService Service = null!;
    public FakeAudioReader Reader = null!;
    public FakeAudioPlayer Player = null!;
    public FakeAudioRecorder Recorder = null!;
    public FakeAudioPublishing Publishing = null!;
    public AudioCommentPublisher? Publisher;
    public MemoryAudioJournalStore Store = null!;
    public JsonObject Row = new();
    public bool PublishingOn = true;

    public static AudioRig Make(bool canRecord = true, bool showList = true, bool publishingOn = true, Action<AudioRig>? arrange = null, string? role = null, bool compact = false)
    {
        var rig = new AudioRig { PublishingOn = publishingOn };
        rig.Row = new JsonObject { ["id"] = Target.TaskId, ["task_generation"] = Target.Generation, ["user_id"] = Account, ["title"] = "Brief the new designer" };
        rig.Reader = new FakeAudioReader(Account, Target);
        rig.Player = new FakeAudioPlayer();
        rig.Recorder = new FakeAudioRecorder(SyntheticM4a.Valid(23_400, 9));
        rig.Publishing = new FakeAudioPublishing();
        rig.Store = new MemoryAudioJournalStore();
        rig.Publisher = canRecord ? new AudioCommentPublisher(rig.Store, rig.Publishing, Account, "https://preview.invalid", publishingOn) : null;
        rig.Service = new AudioCommentsService { Reader = () => rig.Reader, Player = () => rig.Player };
        arrange?.Invoke(rig);
        rig.Service.RefreshAsync(rig.Row, Target).GetAwaiter().GetResult();
        var seams = new AudioPanelSeams
        {
            Service = rig.Service, Recorder = () => rig.Recorder, Decoder = IAudioDecoder.ContainerOnly, Publisher = _ => rig.Publisher, PublishingEnabled = () => rig.PublishingOn,
            Account = () => Account, ShowList = showList, Compact = compact, Tick = TimeSpan.FromMilliseconds(100),
            Who = (_, a) => a is null ? "Former member" : a == Account ? "You" : "Priya Raman",
        };
        rig.Panel = new AudioCommentsPanel(rig.Row, new AudioAccess(Target, canRecord, role), seams);
        return rig;
    }

    public static bool Until(Func<bool> condition, int ms = 4000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition()) { if (DateTime.UtcNow > end) return false; Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Dispatcher.UIThread.RunJobs();
        return true;
    }

    public static AudioRig Sample(Action<AudioRig>? more = null, bool canRecord = true, bool compact = false)
        => Make(canRecord, compact: compact, arrange: r =>
        {
            r.Reader.Add("Walkthrough of the new onboarding flow. Start at step three.", 74_000, "2026-12-03T14:05:00.000000Z", seed: 1);
            r.Reader.Add("", 19_000, "2026-12-04T09:41:00.000000Z", author: "f3f30000-0000-4000-8000-0000000000aa", seed: 2);
            r.Reader.Add("Two things to change before Friday.", 41_000, "2026-12-05T08:12:00.000000Z", seed: 3);
            more?.Invoke(r);
        });
}

/// <summary>Preview screens of the audio comments panel (wired into PreviewScreens by the coordinator).</summary>
public static class AudioCommentPreviews
{
    static void Pump(Window window)
    {
        window.Show();
        for (var i = 0; i < 12; i++) { Thread.Sleep(15); Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    static Window Frame(AudioRig rig, double height = 560)
    {
        var body = new StackPanel { Margin = new Avalonia.Thickness(24), Spacing = 10 };
        body.Children.Add(new TextBlock { Text = "Audio comments", FontWeight = Avalonia.Media.FontWeight.SemiBold });
        body.Children.Add(rig.Panel);
        var border = new Border { Child = body };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Surface"));
        var w = new Window { Width = 460, Height = height, Content = border, CanResize = false };
        Pump(w);
        return w;
    }

    static void Do(Func<Task> action) { _ = action(); AudioRig.Until(() => true); Thread.Sleep(30); Dispatcher.UIThread.RunJobs(); }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("audio-comments-list", () => Frame(AudioRig.Sample(), 520));
        yield return ("audio-comments-playing", () =>
        {
            var rig = AudioRig.Sample(r => { r.Player.CompleteImmediately = false; });
            var remote = rig.Reader.Items[0];
            _ = rig.Service.PlayAsync(remote); AudioRig.Until(() => rig.Player.PlayingId == remote.Id);
            return Frame(rig, 520);
        });
        yield return ("audio-comments-recording", () =>
        {
            var rig = AudioRig.Sample(); Do(rig.Panel.RecordAsync); rig.Recorder.Elapsed = TimeSpan.FromSeconds(23);
            AudioRig.Until(() => rig.Panel.Session!.IsRecording); Thread.Sleep(150); Dispatcher.UIThread.RunJobs();
            return Frame(rig, 560);
        });
        yield return ("audio-comments-review", () =>
        {
            var rig = AudioRig.Sample(); Do(rig.Panel.RecordAsync); Do(rig.Panel.StopAsync); AudioRig.Until(() => rig.Panel.Session!.Draft.Clip is not null);
            return Frame(rig, 640);
        });
        yield return ("audio-comments-audience", () =>
        {
            var rig = AudioRig.Sample(); Do(rig.Panel.RecordAsync); Do(rig.Panel.StopAsync); AudioRig.Until(() => rig.Panel.Session!.Draft.Clip is not null);
            Do(rig.Panel.ReviewAudienceAsync); AudioRig.Until(() => rig.Panel.Journal is not null && rig.Publisher!.ReviewedApproval is not null);
            return Frame(rig, 640);
        });
        yield return ("audio-comments-unconfirmed", () =>
        {
            var rig = AudioRig.Sample(); Do(rig.Panel.RecordAsync); Do(rig.Panel.StopAsync); AudioRig.Until(() => rig.Panel.Session!.Draft.Clip is not null);
            Do(rig.Panel.ReviewAudienceAsync); AudioRig.Until(() => rig.Publisher!.ReviewedApproval is not null);
            rig.Publishing.LoseNext = true; Do(rig.Panel.PublishAsync); AudioRig.Until(() => rig.Publishing.Calls.Any(c => c.StartsWith("publish")));
            return Frame(rig, 640);
        });
        yield return ("audio-comments-denied", () =>
        {
            var rig = AudioRig.Sample(); rig.Recorder.Granted = false; Do(rig.Panel.RecordAsync);
            return Frame(rig, 560);
        });
        yield return ("audio-comments-team-readonly", () => Frame(AudioRig.Sample(canRecord: false), 440)); // team task: recording hidden by the Mac's team switch, published comments still play
        yield return ("audio-comments-empty", () => Frame(AudioRig.Make(), 300));
    }
}
