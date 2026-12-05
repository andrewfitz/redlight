using System.Text.Json;
using Redlight.Cli;
using Redlight.Client;
using Redlight.Engine;

internal static class HdrPhysicalSequenceTests
{
    internal static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "Redlight.HdrPhysicalSequence-" + Guid.NewGuid().ToString("N"));
        try
        {
            Exercise(Path.Combine(root, "profile"), false);
            Exercise(Path.Combine(root, "fallback"), true);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Exercise(string path, bool fallback)
    {
        const string hdr = @"windows:monitor:\\?\DISPLAY#HDR#SECONDARY";
        const string sdr = @"windows:monitor:\\?\DISPLAY#SDR#PRIMARY";
        string selector = "key:" + hdr;
        var clock = new FixtureClock();
        var output = new RecordedOutput(fallback);
        using (var engine = new ProductEngine(path, output, clock: clock))
        {
            engine.SetDisplays([new(sdr, "SDR primary", true), new(hdr, "HDR secondary")]);

            ProductStatus Send(params string[] args)
            {
                var (_, command) = CommandLine.Parse(args);
                var payload = JsonSerializer.SerializeToElement(new { v = PipeProtocol.Version, command }, PipeProtocol.JsonOptions);
                var reply = engine.Execute(payload);
                Check(reply.Ok, reply.Error?.Message ?? "CLI command was rejected: " + string.Join(' ', args));
                clock.Advance(TimeSpan.FromSeconds(3));
                engine.Refresh();
                return engine.Snapshot();
            }

            void Inactive(string phase)
            {
                Check(output.Effects.Count == 2 && output.Effects.All(effect =>
                    !effect.Enabled && !effect.Inverted && effect.Color == 100 && effect.Whitepoint == 100),
                    $"{phase} did not restore both display effects.");
            }

            void OnlyHdr(string phase, double color = 100, double whitepoint = 100, double saturation = 100, bool inverted = false)
            {
                Check(output.Effects.Single(effect => effect.Key == sdr) == new DisplayEffect(sdr, false, 100, 100, 100, false),
                    $"{phase} changed the SDR primary.");
                Check(output.Effects.Single(effect => effect.Key == hdr) == new DisplayEffect(hdr, true, color, whitepoint, saturation, inverted),
                    $"{phase} did not apply the expected effect to the HDR secondary.");
            }

            // This is the setup and first activation used by Test-RedlightHdr.ps1.
            Send("display", "all", "off");
            Send("preset", "day");
            var configured = Send("color", "55");
            Check(!configured.On && configured.Color.Target == 55 && configured.Displays.All(display => !display.Enabled),
                "The HDR neutral phase must stay off with warm settings prepared.");
            Inactive("setup");
            Send("display", selector, "on");
            OnlyHdr("warm", color: 55);

            Check(Send("pause", "10").PausedUntil.HasValue, "The timed pause is missing from status.");
            Inactive("pause");
            Send("resume");
            OnlyHdr("resume", color: 55);
            Check(Send("peek", "on").Peeking, "The temporary Peek is missing from status.");
            Inactive("peek");
            Send("peek", "off");
            OnlyHdr("peek release", color: 55);

            Check(!Send("off").On, "Master Off still reports active.");
            Inactive("off");
            Send("preset", "day");
            Send("whitepoint", "55");
            Send("on");
            OnlyHdr("master On restores the remembered target", whitepoint: 55);

            if (!fallback)
            {
                Send("preset", "day");
                OnlyHdr("neutral preset");
                Send("saturation", "0");
                Send("saturation", "on");
                OnlyHdr("desaturate", saturation: 0);
                Send("saturation", "off");
                Send("display", selector, "invert", "on");
                OnlyHdr("invert", inverted: true);
                Send("display", selector, "invert", "off");
                OnlyHdr("uninvert");
                Send("whitepoint", "55");
            }

            Check(!Send("display", selector, "off").Displays.Single(display => display.Key == hdr).Enabled,
                "The disabled HDR target still reports enabled.");
            Inactive("display off");
            Send("display", selector, "on");
            OnlyHdr("display on", whitepoint: 55);
            Send("quit");
            engine.BeginQuit(); // DesktopHost handles the accepted Quit command.
            clock.Advance(TimeSpan.FromSeconds(3));
            engine.Refresh();
            Inactive("quit");
        }
        Check(output.Disposed, "The output adapter stayed attached after cleanup.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class RecordedOutput(bool fallback) : IDisplayOutput
    {
        public OutputCapabilities Capabilities { get; } = new(Saturation: !fallback, PerDisplayInvert: !fallback);
        public IReadOnlyList<DisplayEffect> Effects { get; private set; } = [];
        public bool Disposed { get; private set; }
        public void Apply(IReadOnlyList<DisplayEffect> displays) => Effects = displays.ToArray();
        public void Dispose() => Disposed = true;
    }

    private sealed class FixtureClock : TimeProvider
    {
        private long timestamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(timestamp);
        public override long GetTimestamp() => timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan duration) => timestamp += duration.Ticks;
    }
}
