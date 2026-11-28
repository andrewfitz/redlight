using System.Runtime.InteropServices;
using Redlight.Automation;
using Redlight.Engine;

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

using var calculator = new SwiftAutoCalculator(() => TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time"));
DateTimeOffset evening = new(2025, 6, 21, 0, 45, 0, TimeSpan.Zero);
PresetStatus[] presets =
[
    new("day", "Day", 100, 100),
    new("warm", "Warm", 70, 80),
    new("sunset", "Sunset", 50, 53),
    new("night", "Night", 25, 27),
    new("late", "Late", 0, 7),
];
var input = new AutoInput(evening, null, null, null, null, presets, new(new(0, 100), new(50, 100)));
var automatic = calculator.Calculate(input);
Check(automatic.LocationSource == "timeZone" && automatic.Elevation is > 0 && automatic.Color is > 0 and < 100,
    $"The Swift bridge did not resolve the Windows time zone, sun elevation, and preset curve. {automatic}");
using var local = new SwiftAutoCalculator();
Check(local.Calculate(input).Elevation.HasValue, "The Swift bridge could not read the current system zone.");
var narrow = calculator.Calculate(input with { Limits = new(new(30, 80), new(50, 100)) });
Check(Math.Abs((narrow.BandedColor ?? -1) - (30 + automatic.Color * .5)) < 1e-8
    && Math.Abs((narrow.BandedWhitepoint ?? -1) - (50 + automatic.Whitepoint * .5)) < 1e-8,
    "The Swift bridge did not scale the plain curve into the user limits.");
Check(calculator.NextSunrise(input) > evening, "The next sunrise was missing.");
var manual = calculator.Calculate(input with { Latitude = 41.88, Longitude = -87.63 });
Check(manual.LocationSource == "manual" && manual.Elevation is > 0, "Manual location did not reach Swift.");
var bedtime = calculator.Calculate(input with { Now = new(2025, 6, 21, 3, 30, 0, TimeSpan.Zero), Bedtime = "22:30" });
Check(bedtime.Color == 0 && bedtime.StatusLine.Contains("bedtime", StringComparison.Ordinal),
    "The Swift bridge did not apply the bedtime floor.");
var wake = calculator.Calculate(input with { Now = new(2025, 6, 21, 9, 0, 0, TimeSpan.Zero), Bedtime = "22:30", Wake = "04:00" });
Check(wake.Color == 100 && wake.StatusLine.Contains("wake time", StringComparison.Ordinal),
    "The Swift bridge did not apply the wake lift.");

var learned = calculator.EvaluateLearning(input, null, new(LearningActionKind.Nudge, LearningChannel.Color, 35));
Check(Math.Abs(learned.Sample.Color - 35) < 1e-8 && learned.Learning.ColorAnchors > 0,
    "The Swift bridge did not retain a learned nudge.");
using var restarted = new SwiftAutoCalculator(() => TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time"));
var recalled = restarted.EvaluateLearning(input, learned.State, new());
Check(recalled.State == learned.State && Math.Abs(recalled.Sample.Color - learned.Sample.Color) < 1e-8,
    "The Swift bridge did not restore the same learning after a restart.");
var reset = restarted.EvaluateLearning(input, recalled.State, new(LearningActionKind.Reset));
Check(reset.Learning.Anchors == 0 && reset.Learning.Backups == 1, "Reset did not preserve a learning backup.");
var restored = restarted.EvaluateLearning(input, reset.State, new(LearningActionKind.Restore));
Check(Math.Abs(restored.Sample.Color - learned.Sample.Color) < 1e-8, "Restore did not recover the learned output.");
Console.WriteLine($"Swift automation interop passed ({RuntimeInformation.ProcessArchitecture}).");
