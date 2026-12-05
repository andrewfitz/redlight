using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Devices.Geolocation;
using Windows.Security.Authorization.AppCapabilityAccess;

namespace Redlight.Host;

internal sealed partial class DesktopHost
{
    private readonly DeviceLocationRefresh deviceLocation;

    private void RefreshDeviceLocation(bool desktopAvailable)
    {
        if (stop.IsCancellationRequested)
            return;

        deviceLocation.Advance(engine.DeviceLocationRefreshOffset(), desktopAvailable, Environment.TickCount64,
            (fix, offset) =>
            {
                if (!stop.IsCancellationRequested)
                    engine.SetAutomaticLocation(fix.Latitude, fix.Longitude, offset, fix.AcquiredAt);
            });
    }

    private static IDeviceLocationAccess? WatchDeviceLocationAccess(Action changed)
    {
        try { return LocationAccess.Create(changed); }
        catch (Exception error) when (LocationUnavailable(error))
        {
            Trace.TraceInformation("Windows location access notifications unavailable ({0}).", error.GetType().Name);
            return null;
        }
    }

    // Consent prompts belong to the foreground shell. CheckAccess and AccessChanged
    // observe permission without requesting a fix or starting position tracking.
    private sealed class LocationAccess(Action changed) : IDeviceLocationAccess
    {
        private readonly AppCapability capability = AppCapability.Create("location");

        public static LocationAccess Create(Action changed)
        {
            var watch = new LocationAccess(changed);
            watch.capability.AccessChanged += watch.OnAccessChanged;
            return watch;
        }

        private void OnAccessChanged(AppCapability sender, AppCapabilityAccessChangedEventArgs args) => changed();

        public DeviceLocationAccess Check()
        {
            try
            {
                return capability.CheckAccess() switch
                {
                    AppCapabilityAccessStatus.Allowed => DeviceLocationAccess.Allowed,
                    AppCapabilityAccessStatus.DeniedBySystem or AppCapabilityAccessStatus.DeniedByUser
                        or AppCapabilityAccessStatus.UserPromptRequired => DeviceLocationAccess.Denied,
                    _ => DeviceLocationAccess.Unknown
                };
            }
            catch (Exception error) when (LocationUnavailable(error))
            {
                return DeviceLocationAccess.Unknown;
            }
        }

        public void Dispose()
        {
            try { capability.AccessChanged -= OnAccessChanged; }
            catch (Exception error) when (LocationUnavailable(error))
            {
                Trace.TraceInformation("Windows location access unsubscribe failed ({0}).", error.GetType().Name);
            }
        }
    }

    private static Task<DeviceLocationFix?> ReadDeviceLocationAsync(CancellationToken cancellation)
        => Task.Run<DeviceLocationFix?>(async () =>
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var locator = new Geolocator { DesiredAccuracyInMeters = 3000 };
                // A position cached before travel can belong to the prior time zone.
                var position = await locator.GetGeopositionAsync(TimeSpan.Zero, TimeSpan.FromSeconds(12))
                    .AsTask(cancellation).ConfigureAwait(false);
                var coordinate = position.Coordinate.Point.Position;
                return new(Math.Round(coordinate.Latitude, 2), Math.Round(coordinate.Longitude, 2), position.Coordinate.Timestamp);
            }
            catch (Exception error) when (LocationUnavailable(error))
            {
                Trace.TraceInformation("Windows location unavailable ({0}).", error.GetType().Name);
                return null;
            }
        });

    private static bool LocationUnavailable(Exception error) =>
        error is UnauthorizedAccessException or COMException or TimeoutException or OperationCanceledException
            or InvalidOperationException or NotSupportedException;
}
