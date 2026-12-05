using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Builds small valid (and deliberately broken) M4A containers; the Mac tests read a recorded tone, which needs no ported fixture here.</summary>
public static class M4aBuilder
{
    public static byte[] Atom(string type, params byte[][] parts)
    {
        var payload = parts.SelectMany(p => p).ToArray();
        var size = payload.Length + 8;
        return [.. Be(size), .. Encoding.ASCII.GetBytes(type), .. payload];
    }

    public static byte[] Be(long value, int width = 4) => Enumerable.Range(0, width).Select(i => (byte)(value >> (8 * (width - 1 - i)))).ToArray();
    static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    public static byte[] Header(int scale, long ticks, int version = 0)
        => version == 0
            ? [.. Be(0), .. Be(0), .. Be(0), .. Be(scale), .. Be(ticks)]
            : [.. Be(1 << 24), .. Be(0, 8), .. Be(0, 8), .. Be(scale), .. Be(ticks, 8)];

    public static byte[] Track(int scale, long ticks, string handler = "soun", string codec = "mp4a", int entries = 1, int entryBytes = 28)
    {
        var entry = Atom(codec, new byte[entryBytes]);
        var stsd = Atom("stsd", Be(0), Be(entries), [.. Enumerable.Range(0, Math.Max(entries, 1)).SelectMany(_ => entry).Take(entry.Length * entries)]);
        var stbl = Atom("stbl", stsd);
        var minf = Atom("minf", stbl);
        var hdlr = Atom("hdlr", Be(0), Be(0), Ascii(handler), new byte[12]);
        var mdia = Atom("mdia", Atom("mdhd", Header(scale, ticks)), hdlr, minf);
        return Atom("trak", mdia);
    }

    /// <summary>A valid single-track AAC file of <paramref name="milliseconds"/> (movie and track agree).</summary>
    public static byte[] Valid(int milliseconds = 1069, int mdat = 64, string brand = "M4A ", Func<byte[], byte[]>? movie = null, string[]? compatible = null)
    {
        var ticks = milliseconds * 44100L / 1000;
        var moov = Atom("moov", Atom("mvhd", Header(44100, ticks)), Track(44100, ticks));
        if (movie is not null) moov = movie(moov);
        var data = new byte[mdat]; new Random(7).NextBytes(data);
        return [.. Atom("ftyp", Ascii(brand), Be(0), (compatible ?? ["isom", "mp42"]).SelectMany(Ascii).ToArray()), .. moov, .. Atom("mdat", data)];
    }

    public static byte[] OfMoov(byte[] moovPayloadParts, int mdat = 64, string brand = "M4A ")
        => [.. Atom("ftyp", Ascii(brand), Be(0), Ascii("isom")), .. Atom("moov", moovPayloadParts), .. Atom("mdat", new byte[mdat].Select(_ => (byte)1).ToArray())];

    public static byte[] Mvhd(int ms) => Atom("mvhd", Header(44100, ms * 44100L / 1000));
}

/// <summary>Port of the Mac's AudioCommentTests (container, descriptor, target, draft, publication, portable recording) and wire/client/journal checks.</summary>
public class AudioCommentTests
{
    static readonly string Id1 = "ac000000-0000-4000-8000-000000000001", Id2 = "ac000000-0000-4000-8000-000000000002", Id3 = "ac000000-0000-4000-8000-000000000003";
    static readonly AudioWorkspaceBinding Workspace = new(Id1, 7);
    static AudioCommentTarget Target() => new(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
    static AudioCommentClip Clip(int ms = 1069) => AudioCommentClip.FromData(M4aBuilder.Valid(ms));

    static AudioCommentDraft Ready()
    {
        var draft = new AudioCommentDraft(Workspace, Target());
        var token = draft.Begin(Workspace, draft.Target);
        draft.Started(token, Workspace, draft.Target);
        Assert.True(draft.Receive(Clip(), token, Workspace, draft.Target));
        return draft;
    }

    // ---- container and clip

    [Fact]
    public void GeneratedAacHasBoundedDurationAndExactBinaryDigest()
    {
        var data = M4aBuilder.Valid(1069); var clip = AudioCommentClip.FromData(data);
        Assert.Equal(data, clip.Data);
        Assert.Equal(data.Length, clip.Descriptor.ByteCount);
        Assert.Equal(1069, clip.Descriptor.Milliseconds);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), clip.Descriptor.Sha256);
        Assert.True(clip.Verifies(clip.Descriptor));
        Assert.False(clip.Verifies(new AudioCommentDescriptor(data.Length, 1070, clip.Descriptor.Sha256)));
    }

    [Fact]
    public void EmptyOversizedAndTruncatedContainersRefuseWithoutPartialAudio()
    {
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData([]));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(new byte[AudioCommentDescriptor.MaximumBytes + 1]));
        var data = M4aBuilder.Valid();
        foreach (var count in new[] { 1, 3, 7, 15, 27, 28, 29, 100, data.Length - 1 })
            Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(data[..count]));
    }

    [Fact]
    public void OversizedExtendedAtomAndTrailingGarbageRefuse()
    {
        var data = M4aBuilder.Valid();
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData([.. data, 0, 0, 0]));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData([.. data, .. M4aBuilder.Be(1), .. "free"u8.ToArray(), .. M4aBuilder.Be(int.MaxValue, 8)]));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData([.. data, .. M4aBuilder.Be(2), .. "free"u8.ToArray()]));
        // an extended size that exactly covers its own payload is valid
        var extended = M4aBuilder.Be(1).Concat("free"u8.ToArray()).Concat(M4aBuilder.Be(20, 8)).Concat(new byte[4]).ToArray();
        Assert.Equal(1069, AudioCommentClip.FromData([.. data, .. extended]).Descriptor.Milliseconds);
        // a to-the-end atom (size 0) is valid as the last atom
        Assert.Equal(1069, AudioCommentClip.FromData([.. data, .. M4aBuilder.Be(0), .. "free"u8.ToArray(), 1, 2, 3]).Descriptor.Milliseconds);
    }

    [Fact]
    public void VideoUnknownCodecDuplicateTrackAndFragmentedAudioRefuse()
    {
        var ticks = 44100L;
        foreach (var bad in new[]
        {
            M4aBuilder.OfMoov([.. M4aBuilder.Atom("mvhd", M4aBuilder.Header(44100, ticks)), .. M4aBuilder.Track(44100, ticks, handler: "vide")]),
            M4aBuilder.OfMoov([.. M4aBuilder.Atom("mvhd", M4aBuilder.Header(44100, ticks)), .. M4aBuilder.Track(44100, ticks, codec: "alac")]),
            M4aBuilder.OfMoov([.. M4aBuilder.Atom("mvhd", M4aBuilder.Header(44100, ticks)), .. M4aBuilder.Track(44100, ticks), .. M4aBuilder.Track(44100, ticks)]),
            M4aBuilder.OfMoov([.. M4aBuilder.Atom("mvhd", M4aBuilder.Header(44100, ticks)), .. M4aBuilder.Track(44100, ticks, entries: 2)]),
        }) Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(bad));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData([.. M4aBuilder.Valid(), .. M4aBuilder.Atom("moof", new byte[8])]));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(M4aBuilder.Valid(mdat: 0)));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(M4aBuilder.Valid(brand: "qt  ", compatible: ["qt  "])));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(M4aBuilder.Valid(movie: m => [.. m, .. M4aBuilder.Atom("moov", [])])));
    }

    [Fact]
    public void InvalidDurationVersionZeroTimescaleAndExcessiveLengthRefuse()
    {
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(M4aBuilder.OfMoov([.. M4aBuilder.Atom("mvhd", M4aBuilder.Header(44100, 0)), .. M4aBuilder.Track(44100, 44100)])));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(M4aBuilder.OfMoov([.. M4aBuilder.Atom("mvhd", M4aBuilder.Header(0, 44100)), .. M4aBuilder.Track(44100, 44100)])));
        var version2 = M4aBuilder.Header(44100, 44100); version2[0] = 2;
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(M4aBuilder.OfMoov([.. M4aBuilder.Atom("mvhd", version2), .. M4aBuilder.Track(44100, 44100)])));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(M4aBuilder.Valid(121_001)));
        Assert.Equal(120_000, AudioCommentClip.FromData(M4aBuilder.Valid(120_000)).Descriptor.Milliseconds);
        // movie and track durations that disagree by more than a second
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(M4aBuilder.OfMoov([.. M4aBuilder.Mvhd(5000), .. M4aBuilder.Track(44100, 44100)])));
        // a version 1 (64-bit) header is read
        var v1 = M4aBuilder.OfMoov([.. M4aBuilder.Atom("mvhd", M4aBuilder.Header(44100, 44100, 1)), .. M4aBuilder.Track(44100, 44100)]);
        Assert.Equal(1000, AudioCommentClip.FromData(v1).Descriptor.Milliseconds);
    }

    [Fact]
    public void MalformedSampleDescriptionRefusesRatherThanReadingOutsidePayload()
    {
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(M4aBuilder.OfMoov([.. M4aBuilder.Mvhd(1000), .. M4aBuilder.Track(44100, 44100, entryBytes: 27)])));
        var short_ = M4aBuilder.OfMoov([.. M4aBuilder.Mvhd(1000), .. M4aBuilder.Atom("trak", M4aBuilder.Atom("mdia", M4aBuilder.Atom("mdhd", M4aBuilder.Header(44100, 44100)),
            M4aBuilder.Atom("hdlr", new byte[8]), M4aBuilder.Atom("minf", M4aBuilder.Atom("stbl", M4aBuilder.Atom("stsd", new byte[4])))))]);
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.FromData(short_));
    }

    [Fact]
    public void RestoringBindsExactBytesAndToleratesPrimingButNotChange()
    {
        var data = M4aBuilder.Valid(1069); var descriptor = AudioCommentClip.FromData(data).Descriptor;
        Assert.True(AudioCommentClip.Restoring(data, descriptor).Verifies(descriptor));
        data[^1] ^= 1;
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.Restoring(data, descriptor));
        Assert.Equal(1500, AudioCommentClip.Decoded(M4aBuilder.Valid(1069), 1500).Descriptor.Milliseconds);
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.Decoded(M4aBuilder.Valid(1069), 2100));
        Assert.Throws<AudioCommentException>(() => AudioCommentClip.Decoded(M4aBuilder.Valid(1069), 0));
    }

    [Fact]
    public async Task ContainerOnlyDecoderAdmitsAndHonoursCancellation()
    {
        Assert.Equal(1069, (await IAudioDecoder.ContainerOnly.ValidateAsync(M4aBuilder.Valid())).Descriptor.Milliseconds);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IAudioDecoder.ContainerOnly.ValidateAsync(M4aBuilder.Valid(), cts.Token));
    }

    // ---- descriptor and target wire

    [Fact]
    public void DescriptorWireRejectsExtraFieldsFractionalValuesAndInvalidDigest()
    {
        var good = Clip().Descriptor.ToJson();
        Assert.Equal("audio/mp4", Clip().Descriptor.ToJson()["mime_type"]!.ToString());
        Assert.Equal(Clip().Descriptor.ByteCount, AudioCommentDescriptor.Parse((JsonObject)good.DeepClone()).ByteCount);
        void Bad(Action<JsonObject> change) { var o = (JsonObject)good.DeepClone(); change(o); Assert.Throws<AudioCommentException>(() => AudioCommentDescriptor.Parse(o)); }
        Bad(o => o["extra"] = 1); Bad(o => o.Remove("sha256")); Bad(o => o["version"] = 2); Bad(o => o["mime_type"] = "audio/mpeg");
        Bad(o => o["byte_count"] = 1.5); Bad(o => o["duration_ms"] = 1.5); Bad(o => o["byte_count"] = 8_000_001); Bad(o => o["duration_ms"] = 120_001);
        Bad(o => o["byte_count"] = 0); Bad(o => o["sha256"] = new string('A', 64)); Bad(o => o["sha256"] = new string('a', 63)); Bad(o => o["version"] = "1");
        Assert.Throws<AudioCommentException>(() => new AudioCommentDescriptor(0, 1, new string('a', 64)));
        Assert.Throws<AudioCommentException>(() => new AudioCommentDescriptor(1, 0, new string('a', 64)));
        Assert.Throws<AudioCommentException>(() => new AudioCommentDescriptor(1, 1, new string('g', 64)));
    }

    [Fact]
    public void TargetRequiresTaskIncarnationAndNeverAcceptsArbitraryObjectPath()
    {
        var t = Target();
        Assert.Equal(t, AudioCommentTarget.Parse(t.ToJson()));
        var json = t.ToJson(); json["project_id"] = null;
        Assert.Null(AudioCommentTarget.Parse(json).Project);
        void Bad(Action<JsonObject> change) { var o = t.ToJson(); change(o); Assert.Throws<AudioCommentException>(() => AudioCommentTarget.Parse(o)); }
        Bad(o => o["extra"] = "x"); Bad(o => o.Remove("task_generation")); Bad(o => o["task_id"] = "../../secret"); Bad(o => o["task_id"] = AudioWire_Zero);
        Bad(o => o["project_id"] = 3); Bad(o => o["task_generation"] = null);
        Assert.Throws<AudioCommentException>(() => new AudioCommentTarget(t.TaskId, AudioWire_Zero, null));
        Assert.Equal($"audio-comments/v1/{t.TaskId}/{t.Generation}/{Id2}.m4a", t.ObjectName(Id2));
        Assert.Throws<AudioCommentException>(() => t.ObjectName("../x"));
        Assert.Throws<AudioCommentException>(() => t.ObjectName(AudioWire_Zero));
        Assert.Equal(t, new AudioCommentTarget(t.TaskId.ToUpperInvariant(), t.Generation, t.Project));
    }

    const string AudioWire_Zero = "00000000-0000-0000-0000-000000000000";

    // ---- draft state machine

    [Fact]
    public void LatePermissionAndRecordingCallbacksCannotCrossScope()
    {
        var draft = new AudioCommentDraft(Workspace, Target());
        var token = draft.Begin(Workspace, draft.Target);
        var other = new AudioWorkspaceBinding(Id1, 8); var elsewhere = Target();
        Assert.False(draft.Accepts(token, other, draft.Target));
        Assert.False(draft.Accepts(token, new AudioWorkspaceBinding(Id2, 7), draft.Target));
        Assert.False(draft.Accepts(token, Workspace, elsewhere));
        Assert.False(draft.Accepts(Guid.NewGuid(), Workspace, draft.Target));
        draft.Started(token, other, draft.Target);
        Assert.Equal(AudioDraftPhase.Authorizing, draft.Phase);
        draft.Started(token, Workspace, draft.Target); draft.Finishing();
        Assert.Equal(AudioDraftPhase.Finishing, draft.Phase);
        Assert.False(draft.Receive(Clip(), token, other, draft.Target));
        Assert.False(draft.Receive(Clip(), Guid.NewGuid(), Workspace, draft.Target));
        Assert.Null(draft.Clip);
        Assert.True(draft.Receive(Clip(), token, Workspace, draft.Target));
        Assert.False(draft.Receive(Clip(), token, Workspace, draft.Target));
        Assert.Throws<AudioCommentException>(() => draft.Begin(other, draft.Target));
        Assert.Throws<AudioCommentException>(() => new AudioCommentDraft(new AudioWorkspaceBinding("", 1), Target()).Begin(new AudioWorkspaceBinding("", 1), Target()));
    }

    [Fact]
    public void ReplacementFailureKeepsReviewedClipAndOldCallbackCannotOverwriteIt()
    {
        var draft = Ready(); var original = draft.Clip!;
        var token = draft.Begin(Workspace, draft.Target);
        draft.Failed(token);
        Assert.Equal(AudioDraftPhase.Review, draft.Phase); Assert.Same(original, draft.Clip);
        var second = draft.Begin(Workspace, draft.Target);
        draft.Failed(Guid.NewGuid());
        Assert.Equal(AudioDraftPhase.Authorizing, draft.Phase);
        draft.Started(second, Workspace, draft.Target);
        Assert.False(draft.Receive(Clip(), token, Workspace, draft.Target));
        Assert.Same(original, draft.Clip);
        var failedFresh = new AudioCommentDraft(Workspace, Target()); var t = failedFresh.Begin(Workspace, failedFresh.Target); failedFresh.Failed(t);
        Assert.Equal(AudioDraftPhase.Ready, failedFresh.Phase);
    }

    [Fact]
    public void PublishingRequiresReviewAndUnchangedScope()
    {
        var fresh = new AudioCommentDraft(Workspace, Target());
        Assert.Throws<AudioCommentException>(() => fresh.PreparePublication(Workspace, fresh.Target));
        var draft = Ready();
        Assert.Throws<AudioCommentException>(() => draft.PreparePublication(new AudioWorkspaceBinding(Id1, 99), draft.Target));
        Assert.Throws<AudioCommentException>(() => draft.PreparePublication(Workspace, Target()));
        var local = new AudioCommentDraft(new AudioWorkspaceBinding("local", 1), Target());
        var t = local.Begin(local.Workspace, local.Target); local.Started(t, local.Workspace, local.Target); local.Receive(Clip(), t, local.Workspace, local.Target);
        Assert.Throws<AudioCommentException>(() => local.PreparePublication(local.Workspace, local.Target));
        draft.EditCaption("Notes");
        var intent = draft.PreparePublication(Workspace, draft.Target);
        Assert.Equal(AudioDraftPhase.Sending, draft.Phase);
        Assert.Throws<AudioCommentException>(() => draft.EditCaption("Later"));
        Assert.Throws<AudioCommentException>(() => draft.Begin(Workspace, draft.Target));
        Assert.Throws<AudioCommentException>(() => draft.PreparePublication(Workspace, draft.Target));
        Assert.Equal("Notes", intent.Caption);
    }

    [Fact]
    public void UncertainRetryPreservesEveryIdentifierAndExactCaption()
    {
        var draft = Ready(); draft.EditCaption("Exact caption  ");
        var first = draft.PreparePublication(Workspace, draft.Target);
        draft.Unconfirmed();
        Assert.Equal(AudioDraftPhase.Unconfirmed, draft.Phase);
        Assert.Throws<AudioCommentException>(() => draft.Retry(new AudioWorkspaceBinding(Id1, 8), draft.Target));
        var again = draft.Retry(Workspace, draft.Target);
        Assert.Same(first, again);
        Assert.Equal((first.OperationId, first.CommentId, first.AssetId, first.Caption), (again.OperationId, again.CommentId, again.AssetId, again.Caption));
        Assert.False(draft.Confirmed(Rebuilt(first, "Another caption"), Workspace, draft.Target));
        Assert.False(draft.Confirmed(first, new AudioWorkspaceBinding(Id1, 8), draft.Target));
        Assert.True(draft.Confirmed(first, Workspace, draft.Target));
        Assert.Equal(AudioDraftPhase.Published, draft.Phase);
    }

    static AudioCommentPublication Rebuilt(AudioCommentPublication p, string caption)
        => new(p.Account, p.Target, caption, p.Descriptor, p.OperationId, p.CommentId, p.AssetId);

    [Fact]
    public void CanonicalEquivalentCaptionDoesNotConfirmAnotherRawIntent()
    {
        var composed = "café"; var decomposed = "café";
        var p = new AudioCommentPublication(Id1, Target(), composed, Clip().Descriptor);
        var q = Rebuilt(p, decomposed);
        Assert.False(p.SameIntent(q));
        Assert.True(p.SameIntent(Rebuilt(p, composed)));
    }

    [Fact]
    public void PublicationRoundTripAndCaptionBounds()
    {
        var p = new AudioCommentPublication(Id1, Target(), "Line one\nLine two", Clip().Descriptor);
        var round = AudioCommentPublication.Parse(Rec.ParseObject(Rec.Text(p.ToJson())));
        Assert.True(p.SameIntent(round)); Assert.Equal(p.Caption, round.Caption);
        Assert.Equal(8, p.ToJson().Count);
        Assert.Equal(new string('é', 2000), new AudioCommentPublication(Id1, Target(), new string('é', 2000), Clip().Descriptor).Caption);
        Assert.Throws<AudioCommentException>(() => new AudioCommentPublication(Id1, Target(), new string('é', 2001), Clip().Descriptor));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPublication(Id1, Target(), "a\0b", Clip().Descriptor));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPublication(AudioWire_Zero, Target(), "", Clip().Descriptor));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPublication(Id1, Target(), "", Clip().Descriptor, operation: AudioWire_Zero));
        Assert.Equal(AudioCommentException.CaptionTooLong.Message, Assert.Throws<AudioCommentException>(() => AudioCommentPublication.ValidateCaption(new string('x', 4001))).Message);
        void Bad(Action<JsonObject> change) { var o = p.ToJson(); change(o); Assert.Throws<AudioCommentException>(() => AudioCommentPublication.Parse(o)); }
        Bad(o => o["extra"] = 1); Bad(o => o.Remove("caption")); Bad(o => o["version"] = 2); Bad(o => o["caption"] = 5); Bad(o => o["account"] = "nope");
        Bad(o => o["audio"] = null); Bad(o => o["target"] = "x");
    }

    [Fact]
    public void LocalWorkspaceCanReviewButCannotInventCloudAccount()
    {
        var local = new AudioWorkspaceBinding("local", 1);
        var draft = new AudioCommentDraft(local, Target());
        var token = draft.Begin(local, draft.Target); draft.Started(token, local, draft.Target);
        Assert.True(draft.Receive(Clip(), token, local, draft.Target));
        Assert.Equal(AudioDraftPhase.Review, draft.Phase);
        Assert.Throws<AudioCommentException>(() => draft.PreparePublication(local, draft.Target));
    }

    [Fact]
    public void RestoreIsScopeBoundAndCloseRemovesPrivateMediaAndCaption()
    {
        var draft = new AudioCommentDraft(Workspace, Target());
        Assert.Throws<AudioCommentException>(() => draft.Restore(Clip(), "x", new AudioWorkspaceBinding(Id1, 2), draft.Target));
        Assert.Throws<AudioCommentException>(() => draft.Restore(Clip(), "x", Workspace, Target()));
        Assert.Throws<AudioCommentException>(() => draft.Restore(Clip(), new string('x', 4001), Workspace, draft.Target));
        draft.Restore(Clip(), "Saved", Workspace, draft.Target);
        Assert.Equal((AudioDraftPhase.Review, "Saved"), (draft.Phase, draft.Caption));
        draft.Close();
        Assert.Equal((AudioDraftPhase.Closed, ""), (draft.Phase, draft.Caption)); Assert.Null(draft.Clip); Assert.Null(draft.Publication); Assert.Null(draft.Token);
        Assert.Throws<AudioCommentException>(() => draft.Begin(Workspace, draft.Target));
    }

    // ---- portable recording

    [Fact]
    public void PortableRecordingKeepsExactCaptionAndAudioWithoutSourceIdentity()
    {
        var clip = Clip(); var portable = new AudioCommentPortableRecording("Caption é\n", clip);
        var encoded = portable.Encoded(); var text = Encoding.UTF8.GetString(encoded);
        Assert.DoesNotContain("account", text); Assert.DoesNotContain("task_id", text); Assert.DoesNotContain("operation", text);
        var back = AudioCommentPortableRecording.Decode(encoded);
        Assert.Equal("Caption é\n", back.Caption); Assert.Equal(clip.Data, back.Clip.Data); Assert.Equal(clip.Descriptor, back.Clip.Descriptor);
    }

    [Fact]
    public void PortableRecordingRejectsForeignFormatsExtraFieldsAndWrongTypes()
    {
        var good = Rec.ParseObject(Encoding.UTF8.GetString(new AudioCommentPortableRecording("c", Clip()).Encoded()));
        void Bad(Action<JsonObject> change) { var o = (JsonObject)good.DeepClone(); change(o); Assert.Throws<AudioCommentException>(() => AudioCommentPortableRecording.Decode(Encoding.UTF8.GetBytes(o.ToJsonString()))); }
        Bad(o => o["format"] = "taskfold-recording-backup-v2"); Bad(o => o["extra"] = 1); Bad(o => o.Remove("descriptor")); Bad(o => o["caption"] = 1);
        Bad(o => o["descriptor"] = "x"); Bad(o => o["audio_base64"] = 5);
        Assert.Throws<AudioCommentException>(() => AudioCommentPortableRecording.Decode([]));
        Assert.Throws<AudioCommentException>(() => AudioCommentPortableRecording.Decode("[]"u8.ToArray()));
        Assert.Throws<AudioCommentException>(() => AudioCommentPortableRecording.Decode("not json"u8.ToArray()));
    }

    [Fact]
    public void PortableRecordingRejectsMalformedBase64DigestMismatchAndTruncatedAudio()
    {
        var clip = Clip();
        var good = Rec.ParseObject(Encoding.UTF8.GetString(new AudioCommentPortableRecording("c", clip).Encoded()));
        void Bad(Action<JsonObject> change) { var o = (JsonObject)good.DeepClone(); change(o); Assert.Throws<AudioCommentException>(() => AudioCommentPortableRecording.Decode(Encoding.UTF8.GetBytes(o.ToJsonString()))); }
        Bad(o => o["audio_base64"] = "***not base64***");
        var flipped = clip.Data.ToArray(); flipped[^1] ^= 1;
        Bad(o => o["audio_base64"] = Convert.ToBase64String(flipped));
        Bad(o => o["audio_base64"] = Convert.ToBase64String(clip.Data[..^1]));
        Bad(o => o["audio_base64"] = "");
    }

    [Fact]
    public void PortableRecordingBoundsFileAndCaptionBeforeAdmission()
    {
        Assert.Throws<AudioCommentException>(() => AudioCommentPortableRecording.Decode(new byte[AudioCommentPortableRecording.MaximumFileBytes + 1]));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPortableRecording(new string('x', 4001), Clip()));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPortableRecording("a\0", Clip()));
    }

    [Fact]
    public void PortableRecordingAcceptsMaximumClipAndEscapedCaptionWithinFileBudget()
    {
        var big = M4aBuilder.Valid(1000, mdat: AudioCommentDescriptor.MaximumBytes - 1000);
        var clip = AudioCommentClip.FromData(big);
        var caption = string.Concat(Enumerable.Repeat("\"\\\n\u0001", 1000));
        var encoded = new AudioCommentPortableRecording(caption, clip).Encoded();
        Assert.True(encoded.Length <= AudioCommentPortableRecording.MaximumFileBytes);
        var back = AudioCommentPortableRecording.Decode(encoded);
        Assert.Equal(caption, back.Caption); Assert.Equal(clip.Data, back.Clip.Data);
    }

    [Fact]
    public void PortableRecordingDoesNotNormalizeCanonicallyEquivalentCaptions()
    {
        var composed = AudioCommentPortableRecording.Decode(new AudioCommentPortableRecording("café", Clip()).Encoded());
        var decomposed = AudioCommentPortableRecording.Decode(new AudioCommentPortableRecording("café", Clip()).Encoded());
        Assert.NotEqual(composed.Caption, decomposed.Caption);
        Assert.Equal("café", decomposed.Caption);
    }
}
