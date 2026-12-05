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
    internal static void VerifyDesktopWide()
    {
        using var output = new WindowsDisplayOutput(preferSdrGamma: false, allowDesktopColorTransform: true);
        var keys = output.GetDisplays().Select(display => display.Key).ToArray();
        Require(keys.Length > 0, "The live desktop check needs an active SDR display.");
        var identity = new ColorTransformDemand(100, false).Matrix();
        Require(ReadDesktopMatrix(keys).SequenceEqual(identity), "The baseline Windows matrix must be identity.");
        var effects = keys.Select(key => new DisplayEffect(key, true, 55, 80, 100, false)).ToArray();
        output.Apply(effects);
        var reports = output.GetReports();
        Require(reports.Count == keys.Length && reports.All(report => report is
            { State: "active", Backend: "Windows desktop-wide color transform" }),
            string.Join(" | ", reports.Select(report => report.Backend + ": " + report.Detail)));
        Require(ReadDesktopMatrix(keys).SequenceEqual(ColorTransformDemand.For(effects[0]).Matrix()),
            "Windows must confirm the same warmth and white point in an independent readback.");
        Console.WriteLine("Full desktop warmth and dimming active.");
        // Allow the operator to compare the open Start menu before and after the effect.
        Thread.Sleep(TimeSpan.FromSeconds(8));
        output.Apply([]);
        Require(ReadDesktopMatrix(keys).SequenceEqual(identity), "Removing the effect must restore the original matrix.");
        Console.WriteLine("The Windows desktop-wide color matrix returned to its baseline.");
    }

    private static float[] ReadDesktopMatrix(string[] keys)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the readback executable.");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(LiveOutputChecks).Assembly.Location);
        start.ArgumentList.Add("--read-desktop-matrix");
        foreach (var key in keys)
            start.ArgumentList.Add(key);
        using var reader = Process.Start(start) ?? throw new InvalidOperationException("Cannot start readback.");
        var timeout = TimeSpan.FromSeconds(15);
        string data = reader.StandardOutput.ReadToEndAsync().WaitAsync(timeout).GetAwaiter().GetResult();
        Require(reader.WaitForExit(timeout) && reader.ExitCode == 0, "Windows desktop matrix readback failed: " + data);
        return System.Text.Json.JsonSerializer.Deserialize<float[]>(data) ?? throw new InvalidOperationException("Invalid readback.");
    }

    internal static void PrintDesktopMatrix(string[] keys)
    {
        using var observer = new WindowsDesktopColorTransform();
        uint session = observer.LocalSession() ?? throw new InvalidOperationException("A local Windows session is required.");
        string? blocked = observer.BlockReason(session, keys);
        Require(blocked is null, blocked ?? "");
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(observer.Read()));
    }

    internal static void Run(bool useCompositor, bool testCaptureExclusion, bool testMultipleDisplays,
        bool gpuTintWarp, bool gpuTintUnavailable, bool gpuTintHardware)
    {
        bool injectGpuTint = gpuTintWarp || gpuTintUnavailable;
        bool expectGpuTint = gpuTintWarp || gpuTintHardware;
        Require(new[] { useCompositor, gpuTintWarp, gpuTintUnavailable, gpuTintHardware }.Count(value => value) <= 1,
            "Select one output backend for each run.");
        int presenterAttempts = 0;
        bool failPresenter = gpuTintUnavailable;
        Func<DirectCompositionTint>? createTestTint = injectGpuTint ? () =>
        {
            Interlocked.Increment(ref presenterAttempts);
            if (Volatile.Read(ref failPresenter))
                throw new COMException("Simulated hardware device unavailable.", unchecked((int)0x887A0004));
            return new DirectCompositionTint(useWarp: true);
        } : null;
        bool? compositorPreference = injectGpuTint || gpuTintHardware ? null : useCompositor;
        using var swatch = new DesktopSwatch();
        Require(swatch.WaitFor(pixel => pixel == 0xffffff) == 0xffffff, "The baseline white patch was obscured.");
        using var output = new WindowsDisplayOutput(preferSdrGamma: false, allowDesktopColorTransform: false,
            useMonitorCompositor: compositorPreference, excludeCompositorFromCapture: false, createTestTint: createTestTint);
        var screen = output.GetDisplays().FirstOrDefault(screen => screen.Primary) ??
            throw new InvalidOperationException("A primary display is required.");
        foreach (var (source, targets) in DisplayConfiguration.ActiveOutputs())
        {
            if (targets.Count > 1)
            {
                string sharedKey = "windows:source:" + source.ToUpperInvariant();
                Require(output.GetDisplays().Count(display => display.Key == sharedKey) == 1,
                    "A duplicated desktop source must have exactly one output control.");
            }
        }
        DisplayEffect[] active = [new(screen.Key, true, 70, 85, 100, false)];
        output.Apply(active);
        // Let initial Windows display and profile notifications settle before measuring.
        Thread.Sleep(250);
        var activeReports = output.GetReports();
        var report = activeReports.Single(entry => entry.Key == screen.Key);
        Require(report.State == "active", report.Detail);
        string expectedBackend = expectGpuTint ? WindowsDisplayOutput.GpuTintBackend
            : useCompositor ? "Windows per-display compositor" : "Win32 layered overlay";
        Require(report.Backend == expectedBackend, $"Expected {expectedBackend}. Actual backend: {report.Backend}. {report.Detail}");
        if (injectGpuTint)
            Require(presenterAttempts == 1, "Expected one GPU presenter creation attempt before first output.");
        if (gpuTintUnavailable)
            Require(report.Detail.Contains("DirectComposition tint fallback", StringComparison.Ordinal),
                "The output report did not identify the simulated device failure.");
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
            laterTopmost.MoveIntoFilteredArea(useCompositor ? "Redlight color effect" : "Redlight display tint",
                Environment.ProcessId);
            laterTopmost.WaitFor(pixel => Matches(pixel, bluePatch));
            Require(DesktopSwatch.GetForegroundWindow() == foreground,
                "Restoring the filter above a new topmost window changed the foreground window.");
        }
        swatch.WaitFor(pixel => Matches(pixel, 0xffffff));
        Console.WriteLine("A topmost window moved into the filtered area and stayed filtered without changing foreground focus.");
        if (expectGpuTint)
            VerifyCrossProcessClick(swatch, tint);

        if (injectGpuTint || gpuTintHardware)
        {
            var changedEffect = active[0] with { Color = 55 };
            var changedTint = OverlayTint.For(changedEffect);
            output.Apply([changedEffect]);
            uint updated = swatch.WaitFor(pixel => MatchesBlend(pixel, 0xffffff, changedTint));
            var dimmed = active[0] with { Color = 100, Whitepoint = 30 };
            var darker = dimmed with { Whitepoint = 20 };
            Require(OverlayTint.For(dimmed).Alpha != OverlayTint.For(darker).Alpha,
                "The opacity-only fixture must use different opacity values.");
            foreach (var value in new[] { dimmed, darker })
            {
                var opacityOnly = OverlayTint.For(value);
                Require(opacityOnly.ColorRef == 0, "The opacity-only fixture must use black tint.");
                output.Apply([value]);
                swatch.WaitFor(pixel => MatchesBlend(pixel, 0xffffff, opacityOnly));
            }
            Require(output.GetReports().Single(entry => entry.Key == screen.Key).Backend == expectedBackend,
                "Changing tint color and opacity unexpectedly changed the output backend.");
            if (injectGpuTint)
                Require(presenterAttempts == 1, "Changing tint color and opacity recreated or retried the GPU presenter.");
            output.Apply(active);
            swatch.WaitFor(pixel => Matches(pixel, 0xffffff));
            activeReports = output.GetReports();
            Console.WriteLine($"{expectedBackend} updated the tint to {Rgb(updated)} and preserved the output backend.");
        }

        var clock = Stopwatch.StartNew();
        for (int iteration = 0; iteration < 25_000; iteration++)
            output.Apply(active);
        clock.Stop();
        Require(ReferenceEquals(activeReports, output.GetReports()),
            "Identical requests unexpectedly changed the native output.");
        Console.WriteLine($"{report.Backend}: 25,000 identical requests in {clock.Elapsed.TotalMilliseconds:F2} ms.");

        MeasureChangingEffects(output, active);
        Require(ReferenceEquals(activeReports, output.GetReports()),
            "Changing only the tint strength unexpectedly republished the output reports.");
        swatch.WaitFor(pixel => Matches(pixel, 0xffffff));

        if (testMultipleDisplays)
        {
            Require(useCompositor, "The multiple display test requires --compositor.");
            VerifySharedRefresh(output, swatch, active[0]);
        }

        if (testCaptureExclusion)
        {
            output.Configure(false, false, compositorPreference, excludeCompositorFromCapture: true);
            swatch.WaitFor(pixel => pixel == 0xffffff);
            swatch.SetColor(bluePatch);
            swatch.WaitFor(pixel => pixel == bluePatch);
            output.SetDesktopAvailable(false);
            output.SetDesktopAvailable(true);
            var resumed = output.GetReports().Single(entry => entry.Key == screen.Key);
            Require(resumed.State == "active" && resumed.Backend == expectedBackend,
                "The expected filter did not resume with capture exclusion enabled.");
            swatch.WaitFor(pixel => pixel == bluePatch);
            output.Configure(false, false, compositorPreference, excludeCompositorFromCapture: false);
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
        if (gpuTintUnavailable)
        {
            Volatile.Write(ref failPresenter, false);
            Require(SpinWait.SpinUntil(() => output.GetReports().Any(entry => entry.Key == screen.Key &&
                entry.State == "active" && entry.Backend == WindowsDisplayOutput.GpuTintBackend), TimeSpan.FromSeconds(35)),
                "The static tint never recovered DirectComposition after the presenter became available.");
            swatch.WaitFor(pixel => Matches(pixel, 0xffffff));
            Console.WriteLine("A static layered tint returned to DirectComposition without a new effect request.");
        }
        nint gpuWindow = expectGpuTint || gpuTintUnavailable
            ? swatch.WaitForFilterAbove("Redlight display tint", Environment.ProcessId) : 0;
        output.Dispose();
        output.Dispose();
        Require(output.ShutdownError is null && output.GetReports().Count == 0,
            "Disposal left output state or a cleanup error.");
        if (gpuWindow != 0)
            Require(!DesktopSwatch.IsWindow(gpuWindow), "Disposal left the GPU tint window alive.");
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

    private static void MeasureChangingEffects(WindowsDisplayOutput output, DisplayEffect[] active)
    {
        const int count = 512;
        DisplayEffect[] alternate = [active[0] with { Whitepoint = 75 }];
        // Warm the changing path and alternate prebuilt requests to measure the output alone.
        for (int i = 0; i < 32; i++)
            output.Apply(i % 2 == 0 ? alternate : active);

        long totalBefore = GC.GetTotalAllocatedBytes(precise: true);
        long callerBefore = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
            output.Apply(i % 2 == 0 ? alternate : active);
        var elapsed = Stopwatch.GetElapsedTime(started);
        long callerBytes = GC.GetAllocatedBytesForCurrentThread() - callerBefore;
        long totalBytes = GC.GetTotalAllocatedBytes(precise: true) - totalBefore;
        Console.WriteLine($"{count} changing requests: {elapsed.TotalMilliseconds / count:F3} ms/request, " +
            $"{callerBytes / count} caller bytes/request, {totalBytes / count} process bytes/request.");
    }

    private static void VerifyCrossProcessClick(DesktopSwatch swatch, OverlayTint tint)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("The fixture process path is unavailable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(DesktopSwatch).Assembly.Location);
        start.ArgumentList.Add("--swatch-click-target");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The swatch process did not start.");
        var timeout = TimeSpan.FromSeconds(8);
        string? ReadChild() => child.StandardOutput.ReadLineAsync().WaitAsync(timeout).GetAwaiter().GetResult();
        try
        {
            Require(nint.TryParse(ReadChild(), out var target) && target != 0, "The swatch child did not provide a window.");
            swatch.WaitFor(pixel => MatchesBlend(pixel, DesktopSwatch.ClickTargetColor, tint));
            DesktopSwatch.ClickTarget(target, () => Require(ReadChild() == "1", "The swatch child did not receive one mouse click."));
            Require(child.WaitForExit(timeout) && child.ExitCode == 0, "The swatch child did not exit cleanly.");
            Require(!DesktopSwatch.IsWindow(target), "The swatch child left its window alive.");
            swatch.WaitFor(pixel => MatchesBlend(pixel, 0xffffff, tint));
            Console.WriteLine("The DirectComposition tint stayed above a separate topmost process and delivered a real mouse click to it.");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                child.WaitForExit(timeout);
            }
        }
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
