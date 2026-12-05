using System.Runtime.InteropServices;
using Redlight.Automation;
using Redlight.Engine;

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

// One Windows zone covers several countries; the region selects the right city.
Check(SwiftAutoCalculator.IanaZone("W. Europe Standard Time", "IT") == "Europe/Rome"
    && SwiftAutoCalculator.IanaZone("W. Europe Standard Time", "SE") == "Europe/Stockholm"
    && SwiftAutoCalculator.IanaZone("Romance Standard Time", "ES") == "Europe/Madrid"
    && SwiftAutoCalculator.IanaZone("Eastern Standard Time", "CA") == "America/Toronto",
    "A Windows zone must resolve to the city in the user's region.");
Check(SwiftAutoCalculator.IanaZone("W. Europe Standard Time", null) == "Europe/Berlin"
    && SwiftAutoCalculator.IanaZone("W. Europe Standard Time", "001") == "Europe/Berlin"
    && SwiftAutoCalculator.IanaZone("W. Europe Standard Time", "JP") == "Europe/Berlin"
    && SwiftAutoCalculator.IanaZone("Europe/Rome", "IT") == "Europe/Rome",
    "An unknown region or identifier must keep the zone's default city.");

using var calculator = new SwiftAutoCalculator(() => TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time"), () => "US");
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
var resolved = calculator.ResolveSunrise(input);
var chicagoEstimate = calculator.ResolveApproximateLocation(input with { Latitude = 55.95, Longitude = -3.19 },
    ("Central Standard Time", -21600, false));
var londonEstimate = calculator.ResolveApproximateLocation(input with { Latitude = 55.95, Longitude = -3.19 },
    ("GMT Standard Time", 0, false));
Check(chicagoEstimate == resolved.Location && londonEstimate is { Latitude: > 51 and < 52, Longitude: > -1 and < 1 }
    && calculator.ResolveSunrise(input).Location == resolved.Location,
    "A device fix must be compared with both named zone estimates without changing the live zone.");
Check(resolved.Sunrise > evening && resolved.Location is { Latitude: > 41 and < 43, Longitude: > -89 and < -86 },
    "The sunrise lookup did not report its Chicago time-zone coordinate.");
using (var italy = new SwiftAutoCalculator(() => TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time"), () => "IT"))
    Check(italy.ResolveSunrise(input).Location is { Latitude: > 41 and < 43, Longitude: > 11 and < 14 },
        "A user in Italy must follow Rome's sun rather than Berlin's.");
var polar = calculator.ResolveEnvironment(input with { Latitude = 90, Longitude = 0 });
Check(polar.Location == new GeoCoordinate(90, 0) && polar.Elevation is > 0,
    "The effective coordinate and solar elevation must be available even in polar daylight.");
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
Check(learned.Learning.ColorShape is { Learned.Count: 13, Plain.Count: 13, Known.Count: 13 } shape
    && shape.Known.Contains(true) && shape.Learned[0] == shape.Learned[^1],
    "The Swift bridge did not carry the learned-day chart and anchor markers into managed status.");
var chartInput = input with { Now = new(2025, 6, 21, 17, 0, 0, TimeSpan.Zero), Bedtime = "22:15" };
var chart = calculator.PredictTimeline(chartInput, learned.State, new());
Check(chart?.Points.Count == 73 && chart.Points[36].At == chartInput.Now && chart.NextSunset > chartInput.Now,
    "The Swift bridge did not return the local day's chart samples or upcoming sunset.");
var live = calculator.EvaluateLearning(chartInput, learned.State, new()).Sample;
Check(chart!.Points[36].Color == (int)Math.Round(live.Color, MidpointRounding.AwayFromZero)
    && chart.Points[36].Whitepoint == (int)Math.Round(live.Whitepoint, MidpointRounding.AwayFromZero),
    "The chart did not predict the same learned Auto channels as the live sample.");
Check(live.EffectiveBedtime == true && calculator.Calculate(chartInput with { Bedtime = "12:00" }).EffectiveBedtime == false,
    "The Swift bridge did not distinguish valid and rejected bedtime schedules.");
using var restarted = new SwiftAutoCalculator(() => TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time"), () => "US");
var recalled = restarted.EvaluateLearning(input, learned.State, new());
Check(recalled.State == learned.State && Math.Abs(recalled.Sample.Color - learned.Sample.Color) < 1e-8,
    "The Swift bridge did not restore the same learning after a restart.");
var reset = restarted.EvaluateLearning(input, recalled.State, new(LearningActionKind.Reset));
Check(reset.Learning.Anchors == 0 && reset.Learning.Backups == 1, "Reset did not preserve a learning backup.");
var restored = restarted.EvaluateLearning(input, reset.State, new(LearningActionKind.Restore));
Check(Math.Abs(restored.Sample.Color - learned.Sample.Color) < 1e-8, "Restore did not recover the learned output.");
using var fixedClock = new SwiftAutoCalculator(() => TimeZoneInfo.CreateCustomTimeZone(
    "Central Standard Time", TimeSpan.FromHours(-6), "Fixed", "Fixed"), () => "US");
var fixedBedtimeInput = input with { Now = new(2025, 6, 21, 3, 30, 0, TimeSpan.Zero), Bedtime = "22:30" };
Check(fixedClock.Calculate(fixedBedtimeInput).Color > bedtime.Color
    && fixedClock.Calculate(fixedBedtimeInput).Elevation == bedtime.Elevation,
    "Disabling DST must move bedtime without changing the location of the sun.");
var unreadable = calculator.EvaluateLearning(input, "damaged saved state", new(LearningActionKind.Reset));
Check(unreadable.StateUnavailable && unreadable.State == "damaged saved state" && !unreadable.Learning.Enabled,
    "Unavailable learning must be detected across the bridge without replacing data.");
Console.WriteLine($"Swift automation interop passed ({RuntimeInformation.ProcessArchitecture}).");
