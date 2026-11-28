using System.Runtime.InteropServices;
using Windows.Devices.Geolocation;

namespace RedlightShell;

internal sealed record DeviceLocationResult(double? Latitude, double? Longitude, string? Error);

internal static class DeviceLocation
{
    // Invoke from an explicit location request on the foreground UI thread so Windows can ask for consent.
    internal static async Task<DeviceLocationResult> ReadAsync()
    {
        try
        {
            if (await Geolocator.RequestAccessAsync() != GeolocationAccessStatus.Allowed)
                return new(null, null, "Windows location access is unavailable. Check Location privacy settings.");

            var locator = new Geolocator { DesiredAccuracyInMeters = 10000 };
            var position = await locator.GetGeopositionAsync(TimeSpan.FromHours(1), TimeSpan.FromSeconds(12));
            var coordinates = position.Coordinate.Point.Position;

            if (!double.IsFinite(coordinates.Latitude) || !double.IsFinite(coordinates.Longitude)
                || Math.Abs(coordinates.Latitude) > 90 || Math.Abs(coordinates.Longitude) > 180)
                return new(null, null, "Windows returned invalid location coordinates.");

            // City-scale precision is enough for sunrise and sunset timing.
            return new(Math.Round(coordinates.Latitude, 2), Math.Round(coordinates.Longitude, 2), null);
        }
        catch (UnauthorizedAccessException)
        {
            return new(null, null, "Windows location access is unavailable. Check Location privacy settings.");
        }
        catch (Exception error) when (error is COMException or TimeoutException or OperationCanceledException)
        {
            return new(null, null, "Windows could not determine your location. Try again or use the time-zone estimate.");
        }
    }
}
