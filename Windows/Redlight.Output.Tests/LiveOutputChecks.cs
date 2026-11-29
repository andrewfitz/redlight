using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Redlight.Engine;
using Redlight.MonitorEffects;
using Redlight.Output;
using static Redlight.Output.NativeMethods;

[SupportedOSPlatform("windows10.0.15063")]
internal static class LiveOutputChecks
{
    internal static void Run(bool useCompositor, bool testCaptureExclusion, bool testMultipleDisplays)
    {
        using var swatch = new DesktopSwatch();
        Require(swatch.WaitFor(pixel => pixel == 0xffffff) == 0xffffff, "The baseline white patch was obscured.");
        using var output = new WindowsDisplayOutput(preferSdrGamma: false, allowDesktopColorTransform: false,
            useMonitorCompositor: useCompositor, excludeCompositorFromCapture: false);
        var screen = output.GetDisplays().FirstOrDefault(screen => screen.Primary) ??
            throw new InvalidOperationException("A primary display is required.");
        DisplayEffect[] active = [new(screen.Key, true, 70, 85, 100, false)];
        output.Apply(active);
        // Let initial Windows display and profile notifications settle before measuring.
        Thread.Sleep(250);
        var activeReports = output.GetReports();
        var report = activeReports.Single(entry => entry.Key == screen.Key);
        Require(report.State == "active", report.Detail);
        string expectedBackend = useCompositor ? "Windows per-display compositor" : "Win32 layered overlay";
        Require(report.Backend == expectedBackend, $"Expected {expectedBackend}. Actual backend: {report.Backend}. {report.Detail}");
        uint treatment = swatch.WaitFor(pixel =>
        {
            uint red = pixel & 255, green = pixel >> 8 & 255, blue = pixel >> 16 & 255;
            return red is > 200 and < 245 && green + 25 < red && blue + 25 < green;
        });
        Console.WriteLine($"Digital white patch changed from RGB(255,255,255) to {Rgb(treatment)}.");
        const uint bluePatch = 0x00dca050;
        var tint = OverlayTint.For(active[0]);
        var matrix = new float[MonitorColorMatrix.CoefficientCount];
        MonitorColorMatrix.Write(active[0], matrix);
        bool Matches(uint actual, uint source) => useCompositor
            ? MatchesMatrix(actual, source, matrix) : MatchesBlend(actual, source, tint);
        swatch.SetColor(bluePatch);
        uint changed = swatch.WaitFor(pixel => Matches(pixel, bluePatch));
        swatch.SetColor(0);
        uint black = swatch.WaitFor(pixel => Matches(pixel, 0));
        swatch.SetColor(0xffffff);
        swatch.WaitFor(pixel => Matches(pixel, 0xffffff));
        Console.WriteLine($"The active output followed live source changes to {Rgb(changed)}, {Rgb(black)} and back.");

        nint foreground = DesktopSwatch.GetForegroundWindow();
        using (var laterTopmost = new DesktopSwatch(startOffscreen: true))
        {
            laterTopmost.SetColor(bluePatch);
            laterTopmost.MoveBelowFilterToSamplePoint(useCompositor ? "Redlight color effect" : "Redlight display tint");
            laterTopmost.WaitFor(pixel => Matches(pixel, bluePatch));
            Require(DesktopSwatch.GetForegroundWindow() == foreground,
                "Restoring the filter above a new topmost window changed the foreground window.");
        }
        swatch.WaitFor(pixel => Matches(pixel, 0xffffff));
        Console.WriteLine("A newly shown topmost window stayed filtered without changing foreground focus.");

        var clock = Stopwatch.StartNew();
        for (int iteration = 0; iteration < 25_000; iteration++)
            output.Apply(active);
        clock.Stop();
        Require(ReferenceEquals(activeReports, output.GetReports()),
            "Identical requests unexpectedly changed the native output.");
        Console.WriteLine($"{report.Backend}: 25,000 identical requests in {clock.Elapsed.TotalMilliseconds:F2} ms.");

        if (testMultipleDisplays)
        {
            Require(useCompositor, "The multiple display test requires --compositor.");
            VerifySharedRefresh(output, swatch, active[0]);
        }

        if (testCaptureExclusion)
        {
            output.Configure(false, false, useCompositor, excludeCompositorFromCapture: true);
            swatch.WaitFor(pixel => pixel == 0xffffff);
            swatch.SetColor(bluePatch);
            swatch.WaitFor(pixel => pixel == bluePatch);
            output.SetDesktopAvailable(false);
            output.SetDesktopAvailable(true);
            Require(output.GetReports().Single(entry => entry.Key == screen.Key).State == "active",
                "The filter did not resume with capture exclusion enabled.");
            swatch.WaitFor(pixel => pixel == bluePatch);
            output.Configure(false, false, useCompositor, excludeCompositorFromCapture: false);
            swatch.WaitFor(pixel => Matches(pixel, bluePatch));
            swatch.SetColor(0xffffff);
            swatch.WaitFor(pixel => Matches(pixel, 0xffffff));
            Console.WriteLine("Capture exclusion followed the preference across desktop interruption and reversal.");
        }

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

    private static void VerifySharedRefresh(WindowsDisplayOutput output, DesktopSwatch primary, DisplayEffect first)
    {
        var displays = output.GetDisplays();
        Require(displays.Count == 2, "Use Extend mode with two SDR displays for --multi-monitor.");
        var secondary = displays.Single(display => !display.Primary);
        var bounds = new List<Rect>();
        MonitorProcedure callback = (handle, _, _, _) =>
        {
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(handle, ref info) && (info.Flags & 1) == 0)
                bounds.Add(info.Bounds);
            return 1;
        };
        Require(EnumDisplayMonitors(0, 0, callback, 0) && bounds.Count == 1,
            "The physical bounds of the secondary display could not be resolved.");
        using var secondSwatch = new DesktopSwatch(originX: bounds[0].Left + 48, originY: bounds[0].Top + 48);
        secondSwatch.WaitFor(pixel => pixel == 0xffffff);

        DisplayEffect second = new(secondary.Key, true, 45, 73, 65, false);
        var coefficients = new float[MonitorColorMatrix.CoefficientCount];
        MonitorColorMatrix.Write(second, coefficients);
        output.Apply([first, second]);
        Require(output.GetReports().Count(report => report.State == "active" &&
            report.Backend == "Windows per-display compositor") == 2, "Both displays require an active compositor.");
        const uint changed = 0x00dca050;
        secondSwatch.SetColor(changed);
        secondSwatch.WaitFor(pixel => MatchesMatrix(pixel, changed, coefficients));

        output.Apply([second]);
        primary.WaitFor(pixel => pixel == 0xffffff);
        secondSwatch.SetColor(0);
        secondSwatch.WaitFor(pixel => pixel == 0);
        secondSwatch.SetColor(0xffffff);
        secondSwatch.WaitFor(pixel => MatchesMatrix(pixel, 0xffffff, coefficients));

        output.Apply([first]);
        secondSwatch.WaitFor(pixel => pixel == 0xffffff);
        Console.WriteLine("The second compositor kept refreshing after the first closed and restored its source on removal.");
    }

    private static void Require(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException(message);
    }

    private static string Rgb(uint pixel) => $"RGB({pixel & 255},{pixel >> 8 & 255},{pixel >> 16 & 255})";

    private static bool MatchesBlend(uint actual, uint input, OverlayTint tint)
    {
        for (int shift = 0; shift < 24; shift += 8)
        {
            int sourceChannel = (int)(input >> shift & 255);
            int tintChannel = (int)(tint.ColorRef >> shift & 255);
            int expected = ((255 - tint.Alpha) * sourceChannel + tint.Alpha * tintChannel + 127) / 255;
            if (Math.Abs((int)(actual >> shift & 255) - expected) > 4)
                return false;
        }
        return true;
    }

    private static bool MatchesMatrix(uint actual, uint input, float[] matrix)
    {
        for (int output = 0; output < 3; output++)
        {
            float expected = matrix[20 + output] * 255;
            for (int channel = 0; channel < 3; channel++)
                expected += (input >> (channel * 8) & 255) * matrix[channel * 5 + output];
            if (Math.Abs((actual >> (output * 8) & 255) - Math.Clamp(expected, 0, 255)) > 4)
                return false;
        }
        return true;
    }
}
