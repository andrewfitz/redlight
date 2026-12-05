using Redlight.Cli;
using Redlight.Output;

internal static class EmergencyGammaResetTests
{
    private const string Source = @"\\.\DISPLAY1";
    private const string Other = @"\\.\DISPLAY2";

    internal static void Run()
    {
        Require(CommandLine.IsEmergencyReset(["reset", "--force"]) &&
            !CommandLine.IsEmergencyReset(["reset"]) && !CommandLine.IsEmergencyReset(["reset", "color"]) &&
            !CommandLine.IsEmergencyReset(["reset", "--force", "all"]), "Only an explicit emergency reset authorizes writes.");

        var calibrated = GammaRamp.Compose(null, 1, .9f, false);
        var foreign = GammaRamp.Compose(null, .8f, 1, false);
        var lease = new GammaLease("matching", calibrated, new ushort[GammaRamp.Words], null)
            { CalibrationContext = "same display and profile" };
        var journal = new Dictionary<string, GammaLease> { [Source] = lease, [Other] = lease };
        var endpoint = new TestEndpoint(foreign);
        var excluded = new TestEndpoint(foreign) { Eligible = false };
        string[] sources = [Source, Other];
        bool marked = false;
        endpoint.BeforeWrite = () => Require(marked, "The marker must be saved before the first write.");
        IGammaEndpoint Open(string source) => source == Source ? endpoint : excluded;
        var denied = EmergencyGammaReset.Reset(() => sources, Open, () => false, journal, null, _ => true);
        Require(!denied.Ok && endpoint.Writes == 0, "Marker failure must prevent writes.");

        IReadOnlyDictionary<string, GammaLease>? remaining = null;
        var calibratedResult = EmergencyGammaReset.Reset(() => sources, Open, () => marked = true, journal, null,
            entries => (remaining = entries) is not null);
        Require(calibratedResult.Ok && endpoint.Writes == 1 && endpoint.Ramp.SequenceEqual(calibrated),
            "Explicit reset should restore captured calibration even after an external edit.");
        Require(remaining is { Count: 1 } && remaining.ContainsKey(Other) && excluded.Writes == 0,
            "An ineligible endpoint must retain its journal entry and ramp.");

        endpoint.Ramp = foreign;
        var handedOff = EmergencyGammaReset.Reset(() => [Source], Open, () => true, new Dictionary<string, GammaLease>(),
            journal, _ => throw new InvalidOperationException("No existing ownership record to retire."));
        Require(handedOff.Ok && handedOff.Displays[0].Baseline == "capturedCalibration" &&
            endpoint.Ramp.SequenceEqual(calibrated), "Calibration captured before owner shutdown remains available.");

        endpoint.Ramp = foreign;
        endpoint.Context = "changed";
        var linear = EmergencyGammaReset.Reset(() => [Source], Open, () => true, journal, null,
            _ => throw new InvalidOperationException("Do not retire a different display context."));
        Require(linear.Ok && linear.Displays[0].Baseline == "linear" &&
            endpoint.Ramp.SequenceEqual(GammaRamp.Compose(null, 1, 1, false)), "Verify explicit linear fallback.");

        endpoint.CalibrationContext = lease.CalibrationContext;
        endpoint.Ramp = lease.Owned;
        var changedMode = EmergencyGammaReset.Reset(() => [Source], Open, () => true, journal, null, _ => true);
        Require(changedMode.Ok && changedMode.Displays[0].Baseline == "capturedCalibration" &&
            endpoint.Ramp.SequenceEqual(calibrated), "Preserve calibration if a changed mode still has the exact owned ramp.");

        int quarantines = 0;
        var unreadable = EmergencyGammaReset.Reset(() => [Source], Open, () => true, null, null,
            _ => throw new InvalidOperationException("Quarantine before creating a replacement journal."),
            () => ++quarantines == 1);
        Require(unreadable.Ok && quarantines == 1 && unreadable.Warning?.Contains("quarantined") == true,
            "Quarantine unreadable records only after a verified reset.");

        endpoint.Ramp = foreign;
        endpoint.IgnoreWrite = true;
        var ignored = EmergencyGammaReset.Reset(() => [Source], Open, () => true, journal, null,
            _ => throw new InvalidOperationException("An unverified write cannot retire ownership."));
        Require(!ignored.Ok && ignored.Displays[0].Status == "unverified", "Check the driver's readback.");

        int opens = 0;
        int earlierWrites = endpoint.Writes;
        var moved = EmergencyGammaReset.Reset(() => [Source], _ => ++opens == 1 ? endpoint : excluded,
            () => true, journal, null, _ => throw new InvalidOperationException("A changed context cannot retire ownership."));
        Require(!moved.Ok && endpoint.Writes == earlierWrites && excluded.Writes == 0,
            "Revalidate eligibility and context before writing.");

        var onlyHdr = new EmergencyGammaResult("No SDR ramp", null, [new(Source, "ineligible", null, "")]);
        Require(CliEmergencyReset.Combine(onlyHdr, new(1, 0, null), true).Ok, "HDR-only restoration succeeds.");
        Require(!CliEmergencyReset.Combine(onlyHdr, new(0, 0, null), false).Ok, "Preserve the SDR-only reset result.");
        Require(!CliEmergencyReset.Combine(ignored, new(1, 0, null), true).Ok, "Report actual SDR failures.");
        Require(!CliEmergencyReset.Combine(null, new(0, 1, "Reconnect the panel."), true).Ok,
            "Keep disconnected HDR recovery pending.");
        Require(!CliEmergencyReset.Combine(null, new(0, 0, "Unreadable journal."), true).Ok,
            "An unreadable HDR journal must block removal.");

        if (OperatingSystem.IsWindows())
            CheckDesktopWriter();
    }

    private static void CheckDesktopWriter()
    {
        string scope = @"Local\RedlightEmergencyTest." + Guid.NewGuid().ToString("N");
        using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, scope + ".Stop");
        using var ready = new ManualResetEventSlim();
        int ownerReleased = 0;
        var owner = Task.Factory.StartNew(() =>
        {
            using var guard = new Mutex(true, scope + ".Desktop", out bool created);
            Require(created, "Create an isolated mock desktop writer.");
            ready.Set();
            try
            {
                Require(signal.WaitOne(TimeSpan.FromSeconds(5)), "Active writer receives emergency stop request.");
            }
            finally
            {
                Interlocked.Exchange(ref ownerReleased, 1);
                guard.ReleaseMutex();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Require(ready.Wait(TimeSpan.FromSeconds(5)), "Start the mock desktop owner.");
        var maintenance = CliEmergencyReset.WithDesktopWriter(scope + ".Request", scope + ".Desktop", scope + ".Stop",
            TimeSpan.Zero, () => throw new InvalidOperationException("Do not disturb an active host."), stopRunningOwner: false);
        Require(!maintenance.Ok && !signal.WaitOne(0), "Installer recovery leaves other active hosts alone.");
        var result = CliEmergencyReset.WithDesktopWriter(scope + ".Request", scope + ".Desktop", scope + ".Stop",
            TimeSpan.FromSeconds(5), () =>
            {
                Require(Volatile.Read(ref ownerReleased) == 0, "Read calibration before the writer stops.");
                return () =>
                {
                    Require(Volatile.Read(ref ownerReleased) == 1 && signal.WaitOne(0),
                        "Run emergency reset only after owner released the common mutex.");
                    return new EmergencyGammaResult(null, null, [new(Source, "verified", "linear", "")]);
                };
            });
        owner.GetAwaiter().GetResult();
        Require(result.Ok && !signal.WaitOne(0), "Clear the stop signal before releasing the desktop.");
        var offline = CliEmergencyReset.WithDesktopWriter(scope + ".Request", scope + ".Desktop", scope + ".Stop",
            TimeSpan.FromSeconds(5), () => () =>
            {
                Require(!signal.WaitOne(0), "An offline reset needs no stop signal.");
                return result;
            });
        Require(offline.Ok, "An offline reset runs under the same desktop owner mutex.");

        CheckForcedDesktopWriter(scope, signal);
    }

    private static void CheckForcedDesktopWriter(string scope, EventWaitHandle signal)
    {
        using var release = new ManualResetEventSlim();
        using var ready = new ManualResetEventSlim();
        var hungOwner = Task.Factory.StartNew(() =>
        {
            using var guard = new Mutex(true, scope + ".Desktop", out bool created);
            Require(created, "Create an isolated hung desktop writer.");
            ready.Set();
            try { Require(release.Wait(TimeSpan.FromSeconds(5)), "Release the mock hung writer."); }
            finally { guard.ReleaseMutex(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Require(ready.Wait(TimeSpan.FromSeconds(5)), "Start the mock hung desktop owner.");
            int attempts = 0;
            var result = CliEmergencyReset.WithDesktopWriter(scope + ".Request", scope + ".Desktop", scope + ".Stop",
                TimeSpan.FromMilliseconds(200), () => () =>
                {
                    Require(Volatile.Read(ref attempts) == 1 && signal.WaitOne(0),
                        "Restore ramps only while holding the desktop lock after forced shutdown.");
                    return new EmergencyGammaResult("No display ramp reset was verified.", null,
                        [new(Source, "ineligible", null, "")]);
                }, terminateOwner: () =>
                {
                    Require(signal.WaitOne(0), "Try cooperative shutdown before forcing the owner to exit.");
                    Interlocked.Increment(ref attempts);
                    release.Set();
                    hungOwner.GetAwaiter().GetResult();
                    return true;
                });
            Require(result.Ok && result.Warning is not null && !signal.WaitOne(0),
                "A stopped host with no eligible SDR ramp returns a warning and clears the stop signal.");
        }
        finally
        {
            release.Set();
            hungOwner.GetAwaiter().GetResult();
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }

    private sealed class TestEndpoint(ushort[] ramp) : IGammaEndpoint
    {
        public string Context { get; set; } = "matching";
        public bool Eligible { get; init; } = true;
        public string? CalibrationContext { get; set; }
        internal ushort[] Ramp { get; set; } = ramp;
        internal int Writes { get; private set; }
        internal bool IgnoreWrite { get; set; }
        internal Action? BeforeWrite { get; set; }

        public ushort[] Read() => Ramp.ToArray();
        public bool Write(ushort[] next)
        {
            BeforeWrite?.Invoke();
            Writes++;
            if (!IgnoreWrite)
                Ramp = next.ToArray();
            return true;
        }

        public void Dispose() { }
    }
}
