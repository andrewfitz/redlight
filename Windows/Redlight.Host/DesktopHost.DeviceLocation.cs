using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Devices.Geolocation;

namespace Redlight.Host;

internal sealed partial class DesktopHost
{
    private long deviceLocationDue;
    private int? deviceLocationOffset;
    private bool deviceLocationInProgress;

    // Win32 foreground consent remains in the shell. This uses Windows location only
    // when the system has already granted access to desktop applications.
    private void RefreshDeviceLocation(bool desktopAvailable)
    {
        var offset = engine.DeviceLocationRefreshOffset();
        if (deviceLocationOffset != offset)
        {
            deviceLocationOffset = offset;
            deviceLocationDue = 0;
        }

        var now = Environment.TickCount64;
        if (desktopAvailable && offset is int currentOffset && !deviceLocationInProgress && now >= deviceLocationDue)
        {
            deviceLocationDue = now + (long)TimeSpan.FromHours(1).TotalMilliseconds;
            deviceLocationInProgress = true;
            var cancellation = stop.Token;
            _ = Task.Run(() => ReadDeviceLocationAsync(currentOffset, cancellation));
        }
    }

    private async Task ReadDeviceLocationAsync(int offset, CancellationToken cancellation)
    {
        try
        {
            if (cancellation.IsCancellationRequested)
                return;
            var locator = new Geolocator { DesiredAccuracyInMeters = 3000 };
            var position = await locator.GetGeopositionAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(12));
            var coordinate = position.Coordinate.Point.Position;
            lock (writer)
            {
                if (!cancellation.IsCancellationRequested && engine.DeviceLocationRefreshOffset() == offset)
                    engine.SetAutomaticLocation(Math.Round(coordinate.Latitude, 2), Math.Round(coordinate.Longitude, 2), offset);
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or COMException or TimeoutException or OperationCanceledException
            or InvalidOperationException)
        {
            Trace.TraceInformation("Windows location unavailable ({0}).", error.GetType().Name);
        }
        finally
        {
            lock (writer)
                deviceLocationInProgress = false;
            RequestRefresh();
        }
    }
}
