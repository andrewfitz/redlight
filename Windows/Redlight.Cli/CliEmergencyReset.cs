using System.Text.Json;
using Redlight.Client;
using Redlight.Output;

namespace Redlight.Cli;

internal static class CliEmergencyReset
{
    private static readonly TimeSpan OwnerTimeout = TimeSpan.FromSeconds(10);

    internal static EmergencyGammaResult Run(bool hdrOnly = false)
    {
        if (hdrOnly && !HdrProfileRecovery.HasRecoveryData)
            return new(null, null, []);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) || !Environment.UserInteractive)
            return Failed("Emergency reset requires an interactive Windows 11 desktop.");
        if (!EmergencyGammaReset.IsLocalDesktopAvailable())
            return Failed("Active displays are unavailable. Run this command from the unlocked local Windows desktop.");

        return WithDesktopWriter(ProductProfile.EmergencyResetMutex, ProductProfile.DesktopOwnerMutex,
            ProductProfile.EmergencyStopEvent, OwnerTimeout, () =>
            {
                var gamma = hdrOnly ? null : EmergencyGammaReset.Prepare();
                bool hadHdr = HdrProfileRecovery.HasRecoveryData;
                return () => Combine(gamma?.Run(), HdrProfileRecovery.Restore(), hadHdr);
            }, stopRunningOwner: !hdrOnly);
    }

    internal static EmergencyGammaResult Combine(EmergencyGammaResult? gamma, HdrProfileRecoveryResult hdr, bool hadHdr)
    {
        var displays = gamma?.Displays.ToList() ?? [];
        string? error = gamma?.Error;
        if (hdr.Error is null && hdr.PendingMonitors == 0 && (hadHdr || hdr.RestoredMonitors > 0) &&
            displays.Count > 0 && displays.All(display => display.Status == "ineligible"))
            error = null;

        if (hdr.Error is not null || hdr.PendingMonitors > 0)
        {
            string detail = hdr.Error ?? $"HDR restoration is pending for {hdr.PendingMonitors} display(s).";
            displays.Add(new("HDR color profiles", "unverified", null, detail));
            error = error is null ? detail : $"{error} {detail}";
        }
        else if (hadHdr || hdr.RestoredMonitors > 0)
        {
            string detail = hdr.RestoredMonitors > 0
                ? $"Cleared Redlight profile ownership for {hdr.RestoredMonitors} display(s)."
                : "No Redlight HDR profile recovery is pending after host shutdown.";
            displays.Add(new("HDR color profiles", "restored", null, detail));
        }
        return new(error, gamma?.Warning, displays);
    }

    internal static EmergencyGammaResult WithDesktopWriter(string requestName, string desktopName, string stopName,
        TimeSpan timeout, Func<Func<EmergencyGammaResult>> prepare, bool stopRunningOwner = true)
    {
        using var request = new Mutex(false, requestName);
        if (!Take(request, TimeSpan.Zero))
            return Failed("Another emergency reset is already running.");
        try
        {
            using var desktop = new Mutex(false, desktopName);
            if (Take(desktop, TimeSpan.Zero))
            {
                try
                {
                    var resetOffline = prepare();
                    return resetOffline();
                }
                finally { desktop.ReleaseMutex(); }
            }

            if (!stopRunningOwner)
                return Failed("Close the Redlight host before restoring its HDR profiles.");

            // The stop event reaches the current desktop owner even when it uses another profile.
            var reset = prepare();
            using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, stopName);
            stop.Set();
            bool acquired = false;
            try
            {
                acquired = Take(desktop, timeout);
                return acquired ? reset() : Failed("The desktop owner did not finish shutting down before the timeout.");
            }
            finally
            {
                try { stop.Reset(); }
                finally
                {
                    if (acquired)
                        desktop.ReleaseMutex();
                }
            }
        }
        finally { request.ReleaseMutex(); }
    }

    internal static int Print(EmergencyGammaResult result, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
        }
        else
        {
            foreach (var display in result.Displays)
                Console.WriteLine($"{display.Source} [{display.Status}] {display.Detail}");
            if (result.Warning is { } warning)
                Console.Error.WriteLine(warning);
            if (result.Error is { } error)
                Console.Error.WriteLine(error);
        }
        return result.Ok ? 0 : 2;
    }

    private static EmergencyGammaResult Failed(string error) => new(error, null, []);

    private static bool Take(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }
}
