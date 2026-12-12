using System;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>Whether this app may read the device's location.</summary>
public enum LocationAccess { Allowed, Denied, Unavailable }

/// <summary>Where position readings come from. Windows uses its own location service (no hosted key); previews and the self test use a fixed fake.</summary>
public interface ILocationSource
{
    /// <summary>Asks Windows whether location is allowed for desktop apps (it may show a prompt the first time).</summary>
    Task<LocationAccess> RequestAccessAsync();
    /// <summary>One reading, or null when none could be had.</summary>
    Task<PlaceFix?> GetAsync(CancellationToken cancel = default);
}

/// <summary>The location source in use.</summary>
public static class LocationSources
{
    /// <summary>The current source. Replaced by tests and previews.</summary>
    public static ILocationSource Current { get; set; } = Create();

    static ILocationSource Create()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows()) return new WindowsLocationSource();
#endif
        return new NoLocationSource();
    }
}

/// <summary>For hosts that cannot locate the device.</summary>
public sealed class NoLocationSource : ILocationSource
{
    public Task<LocationAccess> RequestAccessAsync() => Task.FromResult(LocationAccess.Unavailable);
    public Task<PlaceFix?> GetAsync(CancellationToken cancel = default) => Task.FromResult<PlaceFix?>(null);
}

/// <summary>A source that answers from memory.</summary>
public sealed class FixedLocationSource : ILocationSource
{
    public PlaceFix? Fix { get; set; }
    public LocationAccess Access { get; set; } = LocationAccess.Allowed;
    public int Reads { get; private set; }
    public Task<LocationAccess> RequestAccessAsync() => Task.FromResult(Access);
    public Task<PlaceFix?> GetAsync(CancellationToken cancel = default) { Reads++; return Task.FromResult(Access == LocationAccess.Allowed ? Fix : null); }
}

#if WINDOWS
/// <summary>
/// Windows location (<c>Windows.Devices.Geolocation.Geolocator</c>). It works for an unpackaged desktop app when Settings ▸ Privacy ▸ Location
/// allows desktop apps. Windows offers no geofence to unpackaged apps, so Taskfold reads a position now and then (see <c>PlaceMonitor</c>).
/// </summary>
internal sealed class WindowsLocationSource : ILocationSource
{
    public async Task<LocationAccess> RequestAccessAsync()
    {
        try
        {
            return await Windows.Devices.Geolocation.Geolocator.RequestAccessAsync() switch
            {
                Windows.Devices.Geolocation.GeolocationAccessStatus.Allowed => LocationAccess.Allowed,
                Windows.Devices.Geolocation.GeolocationAccessStatus.Denied => LocationAccess.Denied,
                _ => LocationAccess.Unavailable,
            };
        }
        catch (Exception) { return LocationAccess.Unavailable; }
    }

    public async Task<PlaceFix?> GetAsync(CancellationToken cancel = default)
    {
        try
        {
            var locator = new Windows.Devices.Geolocation.Geolocator { DesiredAccuracyInMeters = 100 };
            var read = locator.GetGeopositionAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20)).AsTask(cancel);
            var position = await read;
            var c = position.Coordinate;
            return new PlaceFix(c.Point.Position.Latitude, c.Point.Position.Longitude, c.Accuracy);
        }
        catch (Exception) { return null; }
    }
}
#endif
