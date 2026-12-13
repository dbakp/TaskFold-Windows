using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using Taskfold.App.Platform;
using Taskfold.App.Views.Settings;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Update check (fake HTTP only), version rules, crash log, text scaling. Nothing here touches the network.</summary>
internal static class DistributionSelfTests
{
    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public HttpRequestMessage? Seen;
        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Seen = request; return System.Threading.Tasks.Task.FromResult(reply(request)); }
    }

    static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(body) };

    public static void Run()
    {
        Group("distribution", Versions);
        Group("distribution", UpdateCheck);
        Group("distribution", Crash);
        Group("distribution", Misc);
    }

    static void Versions()
    {
        Check(GitHubUpdateChecker.TryParseVersion("v1.2.3", out var v) && v == new Version(1, 2, 3), "a v-prefixed tag parses");
        Check(GitHubUpdateChecker.TryParseVersion("0.2.1.0", out v) && v == new Version(0, 2, 1), "a four-part assembly version compares as three parts");
        Check(GitHubUpdateChecker.TryParseVersion("0.3.0+abc123", out v) && v == new Version(0, 3, 0), "build metadata is ignored");
        Check(!GitHubUpdateChecker.TryParseVersion("v1.0.0-beta.1", out _), "pre-release tags are refused");
        Check(!GitHubUpdateChecker.TryParseVersion("latest", out _), "garbage is refused");
        Check(new Version(0, 10, 0).CompareTo(new Version(0, 9, 0)) > 0, "versions compare numerically, not as text");
    }

    static void UpdateCheck()
    {
        const string newer = "{\"tag_name\":\"v0.3.0\",\"html_url\":\"https://github.com/dbakp/TaskFold-Windows/releases/tag/v0.3.0\",\"body\":\"Faster.\",\"draft\":false,\"prerelease\":false}";
        var fake = new Fake(_ => Json(newer));
        var info = new GitHubUpdateChecker("0.2.1", fake).CheckAsync(default).GetAwaiter().GetResult();
        Check(info is { Version: "0.3.0", Notes: "Faster." } && info.Url.StartsWith("https://github.com/"), "a newer release is reported with its page and notes");
        Check(fake.Seen is { Method.Method: "GET" } req && req.RequestUri!.ToString() == GitHubUpdateChecker.LatestUrl && req.Headers.UserAgent.ToString() == "Taskfold-Windows" && req.Content is null, "one anonymous GET with the generic user agent and no body");
        Check(new GitHubUpdateChecker("0.3.0", new Fake(_ => Json(newer))).CheckAsync(default).GetAwaiter().GetResult() is null, "the same version is not an update");
        Check(new GitHubUpdateChecker("0.4.0", new Fake(_ => Json(newer))).CheckAsync(default).GetAwaiter().GetResult() is null, "an older release is not an update");
        Check(new GitHubUpdateChecker("0.2.1", new Fake(_ => Json(newer.Replace("\"prerelease\":false", "\"prerelease\":true")))).CheckAsync(default).GetAwaiter().GetResult() is null, "pre-releases are ignored");
        Check(new GitHubUpdateChecker("0.2.1", new Fake(_ => Json("{}", HttpStatusCode.Forbidden))).CheckAsync(default).GetAwaiter().GetResult() is null, "a rate-limit reply is quiet");
        Check(new GitHubUpdateChecker("0.2.1", new Fake(_ => Json("not json"))).CheckAsync(default).GetAwaiter().GetResult() is null, "a malformed reply is quiet");
        Check(new GitHubUpdateChecker("0.2.1", new Fake(_ => throw new HttpRequestException("offline"))).CheckAsync(default).GetAwaiter().GetResult() is null, "offline is quiet");
        var foreign = GitHubUpdateChecker.Parse(newer.Replace("https://github.com/dbakp/TaskFold-Windows/releases/tag/v0.3.0", "https://evil.example/x"), "0.2.1");
        Check(foreign?.Url == GitHubUpdateChecker.ReleasesPage, "only github.com pages are offered");
        Check(UpdateCheckers.Current.GetType() == typeof(UpdateCheckers.Offline), "tests and previews use the offline checker");
        Check(UpdateService.ShouldAnnounce("0.3.0", null) && UpdateService.ShouldAnnounce("0.4.0", "0.3.0") && !UpdateService.ShouldAnnounce("0.3.0", "0.3.0") && !UpdateService.ShouldAnnounce("0.2.5", "0.3.0"), "a dismissed update notice stays dismissed until a newer release");
        Check(UpdateService.IsDue(null, DateTime.UtcNow, true) && !UpdateService.IsDue(DateTime.UtcNow.AddHours(-2), DateTime.UtcNow, true)
            && UpdateService.IsDue(DateTime.UtcNow.AddHours(-25), DateTime.UtcNow, true) && !UpdateService.IsDue(null, DateTime.UtcNow, false), "the check runs once a day and can be switched off");
    }

    static void Crash()
    {
        var folder = Path.Combine(Path.GetTempPath(), "taskfold-crash-" + Guid.NewGuid().ToString("N"));
        var saved = CrashHandler.LogFolder;
        try
        {
            CrashHandler.LogFolder = folder;
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var path = CrashHandler.Record(new InvalidOperationException("failed at " + Path.Combine(profile, "secret", "x.txt")), "UI", false);
            Check(path is not null && File.Exists(path) && Path.GetFileName(path).StartsWith("crash-"), "a crash log is written under the log folder");
            var text = path is null ? "" : File.ReadAllText(path);
            Check(text.Contains("InvalidOperationException") && text.Contains("Version:") && (profile.Length == 0 || !text.Contains(profile, StringComparison.OrdinalIgnoreCase)), "the log has the error and not the user's profile path");
            for (var i = 0; i < 25; i++) CrashHandler.Record(new Exception("x"), "UI", false);
            Check(new DirectoryInfo(folder).GetFiles("crash-*.log").Length <= 20, "old logs are pruned");
            var redacted = CrashHandler.Redact("bad row for ana.example@example.com with Authorization: Bearer abc123.def-456 and token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig");
            Check(!redacted.Contains("example.com") && !redacted.Contains("abc123") && !redacted.Contains("eyJ") && redacted.Contains("bad row"), "the log holds no e-mail address or token");
        }
        finally
        {
            CrashHandler.LogFolder = saved;
            try { Directory.Delete(folder, true); } catch (Exception) { }
        }
    }

    static void Misc()
    {
        Check(TextScaling.Clamp(0.5) == 1 && TextScaling.Clamp(1.5) == 1.5 && TextScaling.Clamp(3) == 2.25 && TextScaling.Clamp(double.NaN) == 1, "the text scale stays within Windows' 100% to 225%");
        Check(!ContrastMode.IsActive, "headless runs are not in a contrast theme");
    }
}
