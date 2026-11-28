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

        void ExpectDelay(TimeSpan expected, TimeSpan maximum)
        {
            var delay = engine.NextRefreshDelay(maximum);
            if (delay != expected)
                throw new Exception($"At {clock.GetUtcNow():O}, expected next refresh in {expected}, got {delay}.");
        }

        void Send(string json)
        {
            using var request = JsonDocument.Parse(json);
            var result = engine.Execute(request.RootElement);
            if (!result.Ok)
                throw new Exception(result.Error?.Message ?? json);
        }
    }
}
