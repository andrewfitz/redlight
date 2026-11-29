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
        int applies = output.Applies;
        int ticks = AdvanceFade(steady);
        if (ticks != expectedTicks || output.Applies - applies < minimumChanges || output.Effects[0].Color != 0)
            throw new Exception($"Unexpected preset fade for fast={fast}: {ticks} ticks, {output.Applies - applies} output changes.");

        Execute(engine, """{"command":"color","value":99}""");
        Execute(engine, """{"command":"reset","value":"color"}""");
        applies = output.Applies;
        AdvanceFade(steady);
        if (output.Applies - applies != 1 || output.Effects[0].Color != 100)
            throw new Exception("Rounded frames must not repeat output writes during a tiny fade.");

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
        public IReadOnlyList<DisplayEffect> Effects { get; private set; } = [];

        public void Apply(IReadOnlyList<DisplayEffect> effects)
        {
            Applies++;
            Effects = effects.ToArray();
        }

        public void Dispose() { }
    }
}
