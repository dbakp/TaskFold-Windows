using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.Core;
#if WINDOWS
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
#endif

namespace Taskfold.App.Platform;

/// <summary>
/// The audio devices the comment screens use. Tests and previews replace <see cref="Player"/> and <see cref="Recorder"/> with fakes; nothing
/// else does. The defaults are the Windows (WinRT) implementations, a macOS-only development player that hands a verified temporary file to
/// <c>afplay</c>, and an "unavailable" recorder everywhere else.
/// </summary>
public static class AudioDevices
{
    static Func<IAudioPlayer>? _player;
    static Func<IAudioRecorder>? _recorder;
    static IAudioPlayer? _shared;

    /// <summary>The one player of the app (so starting a clip stops the previous one).</summary>
    public static IAudioPlayer Player => _shared ??= (_player?.Invoke() ?? CreatePlayer());

    /// <summary>A fresh recorder for one recording.</summary>
    public static IAudioRecorder NewRecorder() => _recorder?.Invoke() ?? CreateRecorder();

    /// <summary>Swaps the devices (previews and self tests); pass null to restore the defaults.</summary>
    public static void Use(Func<IAudioPlayer>? player, Func<IAudioRecorder>? recorder)
    {
        _shared?.Dispose(); _shared = null; _player = player; _recorder = recorder;
    }

    static IAudioPlayer CreatePlayer()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows()) return new WinRtAudioPlayer();
#endif
        return OperatingSystem.IsMacOS() ? new TempFileAudioPlayer("afplay") : new TempFileAudioPlayer(null);
    }

    static IAudioRecorder CreateRecorder()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows()) return new WinRtAudioRecorder();
#endif
        return new UnavailableAudioRecorder("Recording is only available in the Windows app.");
    }
}

/// <summary>A recorder that says why it cannot record.</summary>
public sealed class UnavailableAudioRecorder(string reason) : IAudioRecorder
{
    public bool IsAvailable => false;
    public string? UnavailableReason => reason;
    public TimeSpan Elapsed => TimeSpan.Zero;
    public Task<bool> RequestAccessAsync(CancellationToken ct = default) => Task.FromResult(false);
    public Task StartAsync(CancellationToken ct = default) => throw new InvalidOperationException(reason);
    public Task<byte[]> StopAsync(CancellationToken ct = default) => throw new InvalidOperationException(reason);
    public Task CancelAsync() => Task.CompletedTask;
    public void Dispose() { }
}

/// <summary>
/// Development fallback: writes the verified bytes to a private temporary file, hands it to a player process and deletes it afterwards. With no
/// player command it reports itself unavailable. Not used on Windows.
/// </summary>
public sealed class TempFileAudioPlayer(string? command) : IAudioPlayer
{
    readonly object _gate = new();
    Process? _process;
    string? _file;
    public bool IsAvailable => command is not null;
    public string? PlayingId { get; private set; }
    public event Action? Changed;

    public async Task PlayAsync(string id, AudioCommentClip clip, CancellationToken ct = default)
    {
        Stop();
        if (command is null) return;
        var directory = Path.Combine(Path.GetTempPath(), "taskfold-audio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "comment.m4a");
        try
        {
            if (AudioWireCheck.Hex(clip.Data) != clip.Descriptor.Sha256) return;
            await File.WriteAllBytesAsync(file, clip.Data, ct).ConfigureAwait(false);
            var start = new ProcessStartInfo(command) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(file);
            Process? process;
            lock (_gate) { process = _process = Process.Start(start); _file = file; PlayingId = id; }
            Changed?.Invoke();
            if (process is null) return;
            using var reg = ct.Register(() => { try { process.Kill(); } catch (InvalidOperationException) { } });
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { Debug.WriteLine("Audio play failed: " + e.Message); }
        finally
        {
            lock (_gate) { if (_file == file) { PlayingId = null; _process = null; _file = null; } }
            try { Directory.Delete(directory, true); } catch (IOException) { }
            Changed?.Invoke();
        }
    }

    public void Stop()
    {
        Process? p; lock (_gate) p = _process;
        try { p?.Kill(); } catch (InvalidOperationException) { }
    }

    public void Dispose() => Stop();

    static class AudioWireCheck
    {
        public static string Hex(byte[] b) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant();
    }
}

#if WINDOWS
/// <summary>Plays a verified clip with <c>Windows.Media.Playback.MediaPlayer</c> from an in-memory stream (no file, no shell). Not run on a Windows machine yet.</summary>
internal sealed class WinRtAudioPlayer : IAudioPlayer
{
    readonly object _gate = new();
    MediaPlayer? _player;
    TaskCompletionSource? _done;
    InMemoryRandomAccessStream? _stream;
    public bool IsAvailable => OperatingSystem.IsWindows();
    public string? PlayingId { get; private set; }
    public event Action? Changed;

    public async Task PlayAsync(string id, AudioCommentClip clip, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return;
        Stop();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream)) { writer.WriteBytes(clip.Data); await writer.StoreAsync(); writer.DetachStream(); }
        stream.Seek(0);
        var player = new MediaPlayer { AutoPlay = false, Source = MediaSource.CreateFromStream(stream, "audio/mp4") };
        player.MediaEnded += (_, _) => done.TrySetResult();
        player.MediaFailed += (_, _) => done.TrySetResult();
        lock (_gate) { _player = player; _stream = stream; _done = done; PlayingId = id; }
        Changed?.Invoke();
        using var reg = ct.Register(() => done.TrySetResult());
        player.Play();
        await done.Task.ConfigureAwait(false);
        lock (_gate) { if (ReferenceEquals(_done, done)) { _player = null; _done = null; _stream = null; PlayingId = null; } }
        player.Dispose(); stream.Dispose();
        Changed?.Invoke();
    }

    public void Stop()
    {
        MediaPlayer? p; TaskCompletionSource? d;
        lock (_gate) { p = _player; d = _done; }
        try { p?.Pause(); } catch (Exception) { }
        d?.TrySetResult();
    }

    public void Dispose() => Stop();
}

/// <summary>Records AAC in an M4A container with <c>MediaCapture.StartRecordToStreamAsync</c> and <c>MediaEncodingProfile.CreateM4a</c>. Not run on a Windows machine yet.</summary>
internal sealed class WinRtAudioRecorder : IAudioRecorder
{
    MediaCapture? _capture;
    InMemoryRandomAccessStream? _stream;
    readonly Stopwatch _clock = new();
    public bool IsAvailable => OperatingSystem.IsWindows();
    public string? UnavailableReason { get; private set; }
    public TimeSpan Elapsed => _clock.Elapsed;

    public async Task<bool> RequestAccessAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            _capture = new MediaCapture();
            await _capture.InitializeAsync(new MediaCaptureInitializationSettings { StreamingCaptureMode = StreamingCaptureMode.Audio });
            return true;
        }
        catch (UnauthorizedAccessException) { ReleaseCapture(); return false; }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            ReleaseCapture(); UnavailableReason = "No microphone was found."; throw;
        }
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        var capture = _capture ?? throw new InvalidOperationException("The microphone is not open.");
        _stream = new InMemoryRandomAccessStream();
        await capture.StartRecordToStreamAsync(MediaEncodingProfile.CreateM4a(AudioEncodingQuality.Medium), _stream);
        _clock.Restart();
    }

    public async Task<byte[]> StopAsync(CancellationToken ct = default)
    {
        var capture = _capture ?? throw new InvalidOperationException("Nothing is recording.");
        var stream = _stream ?? throw new InvalidOperationException("Nothing is recording.");
        try
        {
            await capture.StopRecordAsync();
            _clock.Stop();
            var size = checked((uint)stream.Size);
            if (size is 0 or > AudioCommentDescriptor.MaximumBytes) throw AudioCommentException.Invalid;
            stream.Seek(0);
            using var reader = new DataReader(stream);
            await reader.LoadAsync(size);
            var bytes = new byte[size]; reader.ReadBytes(bytes);
            reader.DetachStream();
            return bytes;
        }
        finally { ReleaseCapture(); }
    }

    public async Task CancelAsync()
    {
        try { if (_capture is { } c && _clock.IsRunning) await c.StopRecordAsync(); } catch (Exception) { }
        _clock.Reset(); ReleaseCapture();
    }

    void ReleaseCapture() { _capture?.Dispose(); _capture = null; _stream?.Dispose(); _stream = null; }
    public void Dispose() => ReleaseCapture();
}
#endif
