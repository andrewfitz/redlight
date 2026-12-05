using System.Diagnostics;
using System.Security.Principal;
using Redlight.Client;
using Redlight.Host;

if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
    return StartupFailure(ProductProfile.UnsupportedWindowsExitCode, "Redlight requires Windows 11 version 24H2 or later.");

using var process = Process.GetCurrentProcess();
if (!Environment.UserInteractive || process.SessionId == 0)
    return StartupFailure(ProductProfile.NonInteractiveExitCode, "Redlight requires an interactive Windows desktop.");

using (var identity = WindowsIdentity.GetCurrent())
{
    if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        return StartupFailure(ProductProfile.ElevatedExitCode, "Start Redlight without administrator privileges.");
}

try
{
    // A retiring host can stop accepting commands before it finishes restoring displays.
    using var profile = new Mutex(false, ProductProfile.ProfileOwnerMutex);
    if (!TryAcquireProfile(profile))
        return 0;
    try
    {
        HostLog.Install(ProductProfile.SettingsDirectory);
        using var desktop = DesktopWriterLock.Open();
        if (!desktop.TryAcquire(TimeSpan.Zero))
            return ProductProfile.DesktopAlreadyOwnedExitCode;
        try
        {
            using var emergencyStop = new EventWaitHandle(false, EventResetMode.ManualReset, ProductProfile.EmergencyStopEvent);
            if (emergencyStop.WaitOne(0))
                return 0;

            using var owner = DesktopOwnerProcess.Register();
            using var host = new DesktopHost(ProductProfile.SettingsDirectory);
            host.RunAsync(emergencyStop).GetAwaiter().GetResult();
            return 0;
        }
        finally { desktop.Release(); }
    }
    finally { profile.ReleaseMutex(); }
}
catch (Exception error)
{
    Trace.TraceError(error.ToString());
    return 2;
}

static int StartupFailure(int exitCode, string message)
{
    Console.Error.WriteLine(message);
    return exitCode;
}

static bool TryAcquireProfile(Mutex mutex)
{
    var deadline = Environment.TickCount64 + 8000;
    do
    {
        if (TryAcquire(mutex, TimeSpan.FromMilliseconds(50)))
            return true;
        if (RedlightClient.CommandEndpointExists())
            return false;
    } while (Environment.TickCount64 < deadline);
    return false;
}

static bool TryAcquire(Mutex mutex, TimeSpan timeout)
{
    try { return mutex.WaitOne(timeout); }
    catch (AbandonedMutexException) { return true; }
}
