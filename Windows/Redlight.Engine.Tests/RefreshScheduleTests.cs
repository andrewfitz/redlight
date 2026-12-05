using System.Text.Json;
using Redlight.Engine;

internal static class RefreshScheduleTests
{
    internal static void Run(string path)
    {
        var clock = new ManualClock();
        using var engine = new ProductEngine(path, new TestOutput(), new TestAuto(), clock);
        var cap = TimeSpan.FromSeconds(10);

        ExpectDelay(cap, cap);
        engine.SetDisplays([new("desk", "Desk", true)]);
        Send("""{"command":"master","value":"on"}""");
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        Send("""{"command":"color","value":60}""");
        Send("""{"command":"peek","value":"on"}""");
        ExpectDelay(TimeSpan.FromMilliseconds(100), cap);
        clock.Advance(TimeSpan.FromMilliseconds(125));
        ExpectDelay(TimeSpan.FromMilliseconds(25), cap);
        clock.Advance(TimeSpan.FromMilliseconds(25));
        engine.Refresh();
        ExpectDelay(TimeSpan.FromMilliseconds(200), cap);
        engine.FlushSettings();
        ExpectDelay(TimeSpan.FromMilliseconds(3850), cap);

        clock.Advance(TimeSpan.FromSeconds(1));
        Send("""{"command":"peek","value":"on","source":"shortcut"}""");
        ExpectDelay(TimeSpan.FromMilliseconds(2850), cap);
        clock.Advance(TimeSpan.FromMilliseconds(2850));
        engine.Refresh();
        ExpectDelay(TimeSpan.FromMilliseconds(1150), cap);
        clock.Advance(TimeSpan.FromMilliseconds(1150));
        engine.Refresh();
        ExpectDelay(TimeSpan.FromMilliseconds(100), cap);
        clock.Advance(TimeSpan.FromMilliseconds(150));
        engine.Refresh();
        ExpectDelay(cap, cap);

        Send("""{"command":"pauseFor","value":1}""");
        clock.Advance(TimeSpan.FromSeconds(59));
        engine.Refresh();
        ExpectDelay(TimeSpan.FromSeconds(1), cap);
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        ExpectDelay(TimeSpan.FromMilliseconds(100), cap);
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        Send("""{"command":"adaptive","value":"on"}""");
        clock.Advance(TimeSpan.FromSeconds(3));
        engine.Refresh();
        ExpectDelay(TimeSpan.FromSeconds(2), cap);
        ExpectDelay(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        // A preset fades for two seconds: 100 ms frames on the fallback, 33 ms on the compositor.
        CheckFrames(Path.Combine(path, "fallback"), fast: false, expectedTicks: 20, minimumChanges: 18);
        CheckFrames(Path.Combine(path, "compositor"), fast: true, expectedTicks: 61, minimumChanges: 50);
        CheckTrayAtFadeDeadline(Path.Combine(path, "tray-fade-deadline"));
        CheckIndependentTransitionsAndQuit(Path.Combine(path, "independent-transitions"));
        CheckOutputRetry(Path.Combine(path, "output-retry"));

        void ExpectDelay(TimeSpan expected, TimeSpan maximum)
        {
            var delay = engine.NextRefreshDelay(maximum);
            if (delay != expected)
                throw new Exception($"At {clock.GetUtcNow():O}, expected next refresh in {expected}, got {delay}.");
        }

        void Send(string json)
        {
            Execute(engine, json);
        }
    }

    private static void CheckTrayAtFadeDeadline(string path)
    {
        var output = new CountingOutput(fast: true);
        var clock = new ManualClock();
        using var engine = new ProductEngine(path, output, clock: clock);
        var cap = TimeSpan.FromSeconds(5);
        engine.SetDisplays([new("desk", "Desk", true)]);
        Execute(engine, """{"command":"master","value":"on"}""");
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        Execute(engine, """{"command":"color","value":60}""");
        Execute(engine, """{"command":"peek","value":"on"}""");

        clock.Advance(TimeSpan.FromMilliseconds(149));
        engine.Refresh();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        if (engine.NextRefreshDelay(cap) != TimeSpan.FromMilliseconds(1) || !output.Effects[0].Enabled)
            throw new Exception("The test did not reach an unapplied fade endpoint.");

        var tray = engine.TrayStatus();
        if (!tray.ShowsTint || engine.NextRefreshDelay(cap) != TimeSpan.FromMilliseconds(1))
            throw new Exception("Reading the tray at the deadline must preserve the final frame and report the current output.");

        engine.Refresh();
        if (output.Effects[0].Enabled || engine.TrayStatus().ShowsTint)
            throw new Exception("The final fade-out frame must restore the desktop and update the tray.");
    }

    private static void CheckFrames(string path, bool fast, int expectedTicks, int minimumChanges)
    {
        var output = new CountingOutput(fast);
        var clock = new ManualClock();
        using var engine = new ProductEngine(path, output, clock: clock);
        TimeSpan steady = TimeSpan.FromSeconds(5);
        engine.SetDisplays([new("desk", "Desk", true)]);
        Execute(engine, """{"command":"master","value":"on"}""");
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        Execute(engine, """{"command":"preset","value":"deep-red"}""");
        engine.FlushSettings();
        int applies = output.Applies;
        int ticks = AdvanceFade(steady);
        if (ticks != expectedTicks || output.Applies - applies < minimumChanges || output.Effects[0].Color != 0)
            throw new Exception($"Unexpected preset fade for fast={fast}: {ticks} ticks, {output.Applies - applies} output changes.");

        Execute(engine, """{"command":"color","value":99}""");
        Execute(engine, """{"command":"reset","value":"color"}""");
        engine.FlushSettings();
        applies = output.Applies;
        if (AdvanceFade(steady) != 0 || output.Applies != applies || output.Effects[0].Color != 100)
            throw new Exception("Reset must apply immediately without scheduling additional frames.");

        int AdvanceFade(TimeSpan maximum)
        {
            int count = 0;
            while (count < 100 && engine.NextRefreshDelay(maximum) < maximum)
            {
                clock.Advance(engine.NextRefreshDelay(maximum));
                engine.Refresh();
                count++;
            }
            return count;
        }
    }

    private static void CheckIndependentTransitionsAndQuit(string path)
    {
        var output = new CountingOutput(fast: true);
        var clock = new ManualClock();
        using var engine = new ProductEngine(path, output, clock: clock);
        engine.SetDisplays([new("desk", "Desk", true)]);
        Execute(engine, """{"command":"master","value":"on"}""");
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        Execute(engine, """{"command":"preset","value":"deep-red"}""");
        clock.Advance(TimeSpan.FromMilliseconds(600));
        engine.Refresh();
        var midpoint = output.Effects[0];
        if (midpoint.Color == Math.Round(midpoint.Color))
            throw new Exception("Intermediate fade frames must retain fractional levels.");
        Execute(engine, """{"command":"color","value":62}""");
        if (output.Effects[0].Color != 62 || output.Effects[0].Whitepoint != midpoint.Whitepoint)
            throw new Exception("A slider edit must apply immediately while leaving the other channel on its fade.");
        clock.Advance(TimeSpan.FromMilliseconds(100));
        engine.Refresh();
        if (output.Effects[0].Whitepoint >= midpoint.Whitepoint)
            throw new Exception("The unrelated channel stopped animating.");

        engine.BeginQuit();
        clock.Advance(TimeSpan.FromMilliseconds(350));
        engine.Refresh();
        if (!engine.Snapshot(refresh: false).Fading || engine.TrayStatus().StatusLine != "Quitting…" ||
            output.Effects[0].Color != 81)
            throw new Exception("Quit must fade from the last applied frame and report its state.");
        clock.Advance(TimeSpan.FromMilliseconds(350));
        engine.Refresh();
        if (engine.Snapshot(refresh: false).Fading || output.Effects[0].Enabled)
            throw new Exception("Quit must restore neutral output by the end of the fade.");
    }

    private static void CheckOutputRetry(string path)
    {
        var output = new CountingOutput(fast: true) { Failing = true };
        var clock = new ManualClock();
        using var engine = new ProductEngine(path, output, clock: clock);
        engine.SetDisplays([new("desk", "Desk", true)]);
        var cap = TimeSpan.FromSeconds(10);
        for (var delay = 100; delay <= 3200; delay *= 2)
        {
            if (engine.NextRefreshDelay(cap) != TimeSpan.FromMilliseconds(delay))
                throw new Exception("Output retries must back off when applying the frame fails.");
            int before = output.Applies;
            clock.Advance(TimeSpan.FromMilliseconds(delay - 1));
            engine.Refresh();
            if (output.Applies != before)
                throw new Exception("Output retry ran before its deadline.");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            engine.Refresh();
            if (output.Applies != before + 1)
                throw new Exception("Output retry was skipped at its deadline.");
        }
        output.Failing = false;
        int applies = output.Applies;
        engine.ReapplyOutput();
        if (output.Applies != applies + 1 || engine.Snapshot(refresh: false).OutputError is not null)
            throw new Exception("An explicit reapply must bypass the retry delay and clear the error.");
    }

    private static void Execute(ProductEngine engine, string json)
    {
        using var request = JsonDocument.Parse(json);
        var result = engine.Execute(request.RootElement);
        if (!result.Ok)
            throw new Exception(result.Error?.Message ?? json);
    }

    private sealed class CountingOutput(bool fast) : IDisplayOutput
    {
        public bool SupportsFastTransitions => fast;
        public int Applies { get; private set; }
        public bool Failing { get; set; }
        public IReadOnlyList<DisplayEffect> Effects { get; private set; } = [];

        public void Apply(IReadOnlyList<DisplayEffect> effects)
        {
            Applies++;
            if (Failing)
                throw new IOException("Display unavailable.");
            Effects = effects.ToArray();
        }

        public void Dispose() { }
    }
}
