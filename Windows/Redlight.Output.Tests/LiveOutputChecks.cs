using System.Diagnostics;
using System.Runtime.Versioning;
using Redlight.Engine;
using Redlight.Output;

[SupportedOSPlatform("windows10.0.15063")]
internal static class LiveOutputChecks
{
    internal static void Run()
    {
        using var swatch = new DesktopSwatch();
        Require(swatch.WaitFor(pixel => pixel == 0xffffff) == 0xffffff, "The baseline white patch was obscured.");
        using var output = new WindowsDisplayOutput(preferSdrGamma: false, allowDesktopColorTransform: false);
        var screen = output.GetDisplays().FirstOrDefault(screen => screen.Primary) ??
            throw new InvalidOperationException("A primary display is required.");
        DisplayEffect[] active = [new(screen.Key, true, 70, 85, 100, false)];
        output.Apply(active);
        // Let initial Windows display and profile notifications settle before measuring.
        Thread.Sleep(250);
        var activeReports = output.GetReports();
        var report = activeReports.Single(entry => entry.Key == screen.Key);
        Require(report.State == "active", report.Detail);
        uint treatment = swatch.WaitFor(pixel =>
        {
            uint red = pixel & 255, green = pixel >> 8 & 255, blue = pixel >> 16 & 255;
            return red is > 200 and < 245 && green + 25 < red && blue + 25 < green;
        });
        Console.WriteLine($"Digital white patch changed from RGB(255,255,255) to RGB({treatment & 255},{treatment >> 8 & 255},{treatment >> 16 & 255}).");

        var clock = Stopwatch.StartNew();
        for (int iteration = 0; iteration < 25_000; iteration++)
            output.Apply(active);
        clock.Stop();
        Require(ReferenceEquals(activeReports, output.GetReports()),
            "Identical requests unexpectedly changed the native output.");
        Console.WriteLine($"{report.Backend}: 25,000 identical requests in {clock.Elapsed.TotalMilliseconds:F2} ms.");

        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        clock.Restart();
        Thread.Sleep(TimeSpan.FromSeconds(3));
        process.Refresh();
        Console.WriteLine($"Active idle process CPU: {(process.TotalProcessorTime - cpuBefore).TotalMilliseconds:F2} ms in {clock.Elapsed.TotalMilliseconds:F2} ms.");

        output.Apply([active[0] with { Enabled = false }]);
        Require(output.GetReports().Single(entry => entry.Key == screen.Key).State == "inactive",
            "Pausing did not remove the effect.");
        swatch.WaitFor(pixel => pixel == 0xffffff);
        output.Apply(active);
        Require(output.GetReports().Single(entry => entry.Key == screen.Key).State == "active",
            "Resuming did not restore the effect.");
        output.SetDesktopAvailable(false);
        Require(output.GetReports().Single(entry => entry.Key == screen.Key).State == "inactive",
            "A desktop interruption did not remove the effect.");
        output.SetDesktopAvailable(true);
        Require(output.GetReports().Single(entry => entry.Key == screen.Key).State == "active",
            "Returning to the desktop did not restore the effect.");
        output.Dispose();
        output.Dispose();
        Require(output.ShutdownError is null && output.GetReports().Count == 0,
            "Disposal left output state or a cleanup error.");
        swatch.WaitFor(pixel => pixel == 0xffffff);
        try
        {
            output.Apply(active);
        }
        catch (ObjectDisposedException)
        {
            Console.WriteLine("Pause, resume, repeated disposal, and rejection after disposal passed.");
            return;
        }
        throw new InvalidOperationException("The adapter accepted an effect after disposal.");
    }

    private static void Require(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException(message);
    }
}
