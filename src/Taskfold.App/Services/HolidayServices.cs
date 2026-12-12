using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>The public holiday service over HTTPS: no key, only the country and year are sent, no redirects, JSON only, at most 1 MB. Never used by tests or previews.</summary>
public sealed class HttpHolidayService : IHolidayService
{
    static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(25) };

    /// <inheritdoc />
    public async Task<byte[]> GetAsync(string address, CancellationToken cancel = default)
    {
        const string unavailable = "The holiday service is unavailable. Try again later; your saved dates are unchanged.";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.UserAgent.ParseAdd("Taskfold/1.0 (holiday calendars)");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            if ((int)response.StatusCode != 200 || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentLength > HolidayCalendarFile.MaximumBytes) throw new HolidayFailure(unavailable);
            await using var stream = await response.Content.ReadAsStreamAsync(cancel);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int n;
            while ((n = await stream.ReadAsync(chunk, cancel)) > 0)
            {
                buffer.Write(chunk, 0, n);
                if (buffer.Length > HolidayCalendarFile.MaximumBytes) throw new HolidayFailure("The holiday service returned an unsupported calendar. Your saved reminder has not changed. Try again or use a calendar file.");
            }
            return buffer.ToArray();
        }
        catch (HttpRequestException) { throw new HolidayFailure(unavailable); }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested) { throw new HolidayFailure(unavailable); }
    }
}

/// <summary>The holiday service, the session's cache of its answers and the device's default country.</summary>
public static class HolidayServices
{
    /// <summary>Where responses come from. Previews and the self test replace it with a fixture; nothing there reaches the network.</summary>
    public static IHolidayService Service { get; set; } = new HttpHolidayService();
    /// <summary>The session's shared responses: a reminder editor and the background refresh ask for each year once.</summary>
    public static HolidaySnapshotCache Cache { get; private set; } = new();

    /// <summary>Starts a fresh cache (tests).</summary>
    public static void ResetCache() => Cache = new HolidaySnapshotCache();

    /// <summary><paramref name="retrying"/> asks again at once after a failure (a person turned the toggle on); background passes wait a while.</summary>
    public static HolidayYearLoading.Fetch Fetch(bool retrying = false)
        => (country, year) => Cache.SnapshotAsync(country, year, (c, y) => HolidayFetching.SnapshotAsync(Service, c, y), DateTimeOffset.Now, retrying);

    /// <summary>Every country Windows knows by name, sorted. Offline: the service is asked only for the chosen country.</summary>
    public static List<HolidayCountry> Countries()
    {
        var known = new Dictionary<string, string>();
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var region = new RegionInfo(culture.Name);
                if (region.TwoLetterISORegionName.Length == 2 && !known.ContainsKey(region.TwoLetterISORegionName.ToUpperInvariant())) known[region.TwoLetterISORegionName.ToUpperInvariant()] = region.DisplayName;
            }
            catch (ArgumentException) { }
        }
        return HolidayDefaults.Regions(known.Select(kv => (kv.Key, kv.Value)));
    }

    /// <summary>The default country and the choices a new "Skip holidays" reminder starts with.</summary>
    public static (string Country, string Name, ReminderHolidayMode Mode, bool Weekends) Defaults(AppSettings settings)
        => (settings.String(HolidayDefaults.CountryKey), settings.String(HolidayDefaults.NameKey), HolidayDefaults.Mode(settings.String(HolidayDefaults.ModeKey)), settings.Bool(HolidayDefaults.WeekendsKey));

    /// <summary>Stores the country the review chose (and its mode and weekend choice) as the defaults.</summary>
    public static void Adopt(AppSettings settings, ReminderHolidayPolicy policy)
    {
        if (policy.Origin is { } origin) { settings.Set(HolidayDefaults.CountryKey, origin.Country); settings.Set(HolidayDefaults.NameKey, policy.PlaceName); }
        settings.Set(HolidayDefaults.ModeKey, HolidayDefaults.Key(policy.Mode));
        settings.Set(HolidayDefaults.WeekendsKey, policy.AvoidWeekends);
    }
}

/// <summary>
/// Keeps country holiday policies covering the years their reminders reach (Mac: the background refresh). Once at start and then every few
/// hours while the app runs, each open task whose country policy lacks a needed year asks for it; a failed year waits (see
/// <see cref="HolidaySnapshotCache"/>) and is tried again later. Only the country and year leave the device.
/// </summary>
public static class HolidayRefresher
{
    static DispatcherTimer? _timer;
    static bool _running;

    /// <summary>Starts the refresh after the first data load.</summary>
    public static void Start(AppHost host)
    {
        if (_timer is not null) return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _timer.Tick += (_, _) => _ = RunAsync(host);
        _timer.Start();
        DispatcherTimer.RunOnce(() => _ = RunAsync(host), TimeSpan.FromSeconds(20));
    }

    /// <summary>One pass. Returns how many tasks were updated.</summary>
    public static async Task<int> RunAsync(AppHost host)
    {
        if (_running || host.Mode == AccountMode.SignedOut) return 0;
        _running = true;
        var changed = 0;
        try
        {
            var now = DateTimeOffset.Now;
            foreach (var task in host.Rows("tasks").Where(t => !t.Bool("completed") && HolidayYearCoverage.NeedsRefresh(t, now)).ToList())
            {
                var (updated, _) = await HolidayYearLoading.RefreshingAsync(task, now, HolidayServices.Fetch());
                if (updated is null) continue;
                // No label: a background top-up is not something Undo should take back.
                if (await TaskActions.Current.RunAsync([RowEdit.Patch(task, new JsonObject { ["reminder_specs"] = updated["reminder_specs"]?.DeepClone() })])) changed++;
            }
        }
        catch { /* the next pass tries again */ }
        finally { _running = false; }
        return changed;
    }
}
