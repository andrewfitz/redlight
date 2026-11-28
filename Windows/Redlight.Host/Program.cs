using System.Diagnostics;
using Redlight.Client;
using Redlight.Host;

if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) || !Environment.UserInteractive)
    return 2;

using var process = Process.GetCurrentProcess();
if (process.SessionId == 0)
    return 2;

try
{
    // Identify a simultaneous launch of the same profile separately from a
    // different profile trying to acquire the desktop-wide display writer.
    using var profile = new Mutex(false, ProductProfile.ProfileOwnerMutex);
    if (!TryAcquire(profile))
        return 0;
    try
    {
        using var desktop = new Mutex(false, ProductProfile.DesktopOwnerMutex);
        if (!TryAcquire(desktop))
            return ProductProfile.DesktopAlreadyOwnedExitCode;
        try
        {
            using var emergencyStop = new EventWaitHandle(false, EventResetMode.ManualReset, ProductProfile.EmergencyStopEvent);
            if (emergencyStop.WaitOne(0))
                return 0;

            using var host = new DesktopHost(ProductProfile.SettingsDirectory);
            host.RunAsync(emergencyStop).GetAwaiter().GetResult();
            return 0;
        }
        finally { desktop.ReleaseMutex(); }
    }
    finally { profile.ReleaseMutex(); }
}
catch (Exception error)
{
    try
    {
        Directory.CreateDirectory(ProductProfile.SettingsDirectory);
        File.WriteAllText(Path.Combine(ProductProfile.SettingsDirectory, "host-error.log"), error.ToString());
    }
    catch (Exception loggingError) when (loggingError is IOException or UnauthorizedAccessException or InvalidOperationException)
    {
        Trace.TraceError(error.ToString());
    }
    return 2;
}
static bool TryAcquire(Mutex mutex)
{
    try { return mutex.WaitOne(0); }
    catch (AbandonedMutexException) { return true; }
}
