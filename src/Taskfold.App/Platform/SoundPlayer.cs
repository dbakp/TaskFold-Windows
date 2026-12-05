using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Avalonia.Platform;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>Bundled sound effects.</summary>
public enum SoundEffect
{
    /// <summary>Task completed (<c>complete.wav</c>).</summary>
    Complete,
    /// <summary>Task completed, ring variant (<c>complete-ring.wav</c>).</summary>
    CompleteRing,
}

/// <summary>
/// Plays the embedded WAV assets at half volume without blocking. Windows: winmm PlaySound from memory with the PCM
/// samples scaled in memory. macOS (development): temp file plus <c>afplay -v 0.5</c>. Other OSes: silent.
/// </summary>
public sealed class SoundPlayer
{
    private readonly Dictionary<SoundEffect, byte[]> pinned = new(); // pinned-heap buffers live forever: PlaySound reads them asynchronously
    private readonly Dictionary<SoundEffect, string> tempFiles = new();
    private readonly object gate = new();

    /// <summary>Playback volume 0..1 (default 0.5, matching the Mac app).</summary>
    public double Volume { get; set; } = 0.5;

    /// <summary>Raw WAV bytes of an effect, read from the app's embedded resources.</summary>
    public static byte[] LoadAsset(SoundEffect effect)
    {
        var file = effect == SoundEffect.Complete ? "complete.wav" : "complete-ring.wav";
        using var stream = AssetLoader.Open(new Uri("avares://Taskfold/Assets/Sounds/" + file));
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Starts playing and returns immediately. Never throws; a failure just means silence.</summary>
    public void Play(SoundEffect effect)
    {
        try
        {
            if (OperatingSystem.IsWindows()) PlayWindows(effect);
            else if (OperatingSystem.IsMacOS()) PlayMac(effect);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Debug.WriteLine("Sound failed: " + ex.Message);
        }
    }

    private void PlayWindows(SoundEffect effect)
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] buffer;
        lock (gate)
        {
            if (!pinned.TryGetValue(effect, out buffer!) || Math.Abs(Volume - lastVolume) > 1e-9)
            {
                var scaled = WavVolume.Scale(LoadAsset(effect), Volume);
                // Pinned object heap: never moves and is never freed while referenced, so it is safe to hand to an async PlaySound.
                buffer = GC.AllocateArray<byte>(scaled.Length, pinned: true);
                scaled.CopyTo(buffer, 0);
                pinned[effect] = buffer;
                lastVolume = Volume;
            }
        }
        // SND_NODEFAULT: stay silent instead of playing the system default beep if the data is rejected.
        Win32.PlaySound(ref buffer[0], IntPtr.Zero, Win32.SND_MEMORY | Win32.SND_ASYNC | Win32.SND_NODEFAULT);
    }

    private double lastVolume = 0.5;

    private void PlayMac(SoundEffect effect)
    {
        string path;
        lock (gate)
        {
            if (!tempFiles.TryGetValue(effect, out path!) || !File.Exists(path))
            {
                path = Path.Combine(Path.GetTempPath(), $"taskfold-{effect}-{Environment.ProcessId}.wav");
                File.WriteAllBytes(path, LoadAsset(effect));
                tempFiles[effect] = path;
            }
        }
        var psi = new ProcessStartInfo("afplay") { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add(Volume.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(path);
        var process = Process.Start(psi);
        if (process is not null) { process.EnableRaisingEvents = true; process.Exited += (_, _) => process.Dispose(); }
    }
}
