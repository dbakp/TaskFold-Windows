using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace Taskfold.App.Services;

/// <summary>Profile photos by URL: https only, one shared client, kept in memory per user so a rebuilt sidebar does not fetch again. Never throws.</summary>
public static class AvatarCache
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    static readonly Dictionary<string, Bitmap> Cache = new();
    static readonly Dictionary<string, Task<Bitmap?>> Pending = new();

    static string Key(string url) => AppHost.Current?.UserId + "|" + url;

    /// <summary>The photo when it is already loaded.</summary>
    public static Bitmap? Peek(string url) => Cache.TryGetValue(Key(url), out var bitmap) ? bitmap : null;

    /// <summary>Loads the photo; null for a non-https url or any failure (the caller keeps its initials). Call on the UI thread.</summary>
    public static Task<Bitmap?> LoadAsync(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return Task.FromResult<Bitmap?>(null);
        var key = Key(url);
        if (Cache.TryGetValue(key, out var hit)) return Task.FromResult<Bitmap?>(hit);
        if (Pending.TryGetValue(key, out var running)) return running;
        var task = Fetch(url, key);
        Pending[key] = task;
        return task;
    }

    static async Task<Bitmap?> Fetch(string url, string key)
    {
        try
        {
            var bytes = await Http.GetByteArrayAsync(url);
            using var stream = new MemoryStream(bytes);
            var bitmap = new Bitmap(stream);
            Cache[key] = bitmap;
            return bitmap;
        }
        catch { return null; }
        finally { Pending.Remove(key); }
    }

    /// <summary>Forgets a url (after the user changed their photo).</summary>
    public static void Forget(string url) => Cache.Remove(Key(url));
}
