using RedlightShell;
using System.Text.Json;

await TestOpeningStatus();

static async Task TestOpeningStatus()
{
    var success = JsonSerializer.SerializeToElement(new { ok = true, status = new { running = true } });
    var quitting = JsonSerializer.SerializeToElement(new { ok = false, error = new { message = "Redlight is quitting." } });
    foreach (var scenario in new[] { "ready", "slow", "stillSlow", "identity", "quitting", "hidden" })
    {
        using var cancellation = new CancellationTokenSource();
        var reads = new List<bool>();
        var notices = 0;
        var opening = new OpeningStatus();
        Task<JsonElement> Read(bool start, CancellationToken token)
        {
            reads.Add(start);
            if (scenario == "hidden") cancellation.Cancel();
            if (scenario == "identity") throw new UnauthorizedAccessException();
            if (scenario == "stillSlow" || start && scenario is ("slow" or "hidden")) throw new TimeoutException();
            return Task.FromResult(scenario == "quitting" ? quitting : success);
        }
        try
        {
            var reply = await opening.ReadAsync(Read, _ => notices++, cancellation.Token);
            if (scenario is not ("ready" or "slow" or "quitting") || !JsonElement.DeepEquals(reply, scenario == "quitting" ? quitting : success))
                throw new InvalidOperationException($"Unexpected opening status for {scenario}.");
        }
        catch (OperationCanceledException) when (scenario == "hidden") { }
        catch (UnauthorizedAccessException) when (scenario == "identity") { }
        catch (TimeoutException) when (scenario == "stillSlow") { }
        var shouldRetry = scenario is "slow" or "stillSlow";
        if (!reads.SequenceEqual(shouldRetry ? new[] { true, false } : new[] { true }) || notices != (shouldRetry ? 1 : 0))
            throw new InvalidOperationException($"Unexpected opening status attempts for {scenario}.");
        if (scenario == "hidden")
        {
            var reopened = await opening.ReadAsync((start, _) => start ? throw new InvalidOperationException("Reopening relaunched the host.")
                : Task.FromResult(success), _ => throw new InvalidOperationException("Unexpected second launch."), CancellationToken.None);
            if (!JsonElement.DeepEquals(reopened, success)) throw new InvalidOperationException("Reopening did not join startup.");
        }
    }
}

static void Equal(double actual, double expected)
{
    if (actual != expected) throw new InvalidOperationException($"Expected {expected}, received {actual}.");
}

// An Auto Shift can reach the global baseline even while the global output
// is still transitioning, and it can never push the global flags.
if (EmberSliderMath.InputRange(35, 65, 50) != (35, 65) ||
    EmberSliderMath.InputRange(35, 65, 22) != (22, 65) ||
    EmberSliderMath.InputRange(35, 65, 77) != (35, 77) ||
    EmberSliderMath.InputRange(55, 55, 54) != (54, 54) ||
    EmberSliderMath.InputRange(35, 65, null) != (0, 100))
    throw new InvalidOperationException("The slider does not match its editable output range.");
Equal(EmberSliderMath.PointerValue(10, 114, true, true), 0);
Equal(EmberSliderMath.PointerValue(10, 114, false, true), 3);
Equal(EmberSliderMath.PointerValue(104, 114, true, true), 100);
Equal(EmberSliderMath.PointerValue(104, 114, true, false), 97);
Equal(EmberSliderMath.PointerValue(57.5, 114, false, false), 51);
Equal(EmberSliderMath.Limit(false, 48, 30, 50), 50);
Equal(EmberSliderMath.Limit(false, 47, 30, 50), 45);
Equal(EmberSliderMath.Limit(true, 52, 50, 75), 50);
Equal(EmberSliderMath.Limit(true, 53, 50, 75), 55);
Equal(EmberSliderMath.Limit(false, 46, 45, 50, step: true), 50);
Equal(EmberSliderMath.Limit(false, 49, 50, 50, step: true), 45);
Equal(EmberSliderMath.Limit(true, 51, 50, 50, step: true), 55);
Equal(EmberSliderMath.Limit(true, 99, 98, 98, step: true), 98);
Equal(EmberSliderMath.Limit(false, 48, 49, 50), 49);
Equal(EmberSliderMath.Limit(false, 48, 49, 50, step: true), 45);
if (!EmberSliderMath.ResolvePinned(50, 2, false) || EmberSliderMath.ResolvePinned(50, -2, true)
    || !EmberSliderMath.ResolvePinned(2, -2, false) || EmberSliderMath.ResolvePinned(98, 2, true))
    throw new InvalidOperationException("Pinned flag did not hand over to the movable limit.");
// The OS may coalesce a fast sweep into one move. A stationary pointer at
// the far side must already have reopened the opposite bound.
if (EmberSliderMath.DragLimit(35, 75, false, 89) != (75, 89, true) ||
    EmberSliderMath.DragLimit(75, 89, true, 0) != (0, 75, false) ||
    EmberSliderMath.DragLimit(35, 75, false, 76) != (75, 75, true) ||
    EmberSliderMath.DragLimit(75, 75, true, 73) != (75, 75, false))
    throw new InvalidOperationException("A single pointer move did not consume the crossing.");
Console.WriteLine("Ember slider pointer, pin and keyboard checks passed.");

var pending = new OrderedDictionary<string, object>();
pending.SetPreview("preview", 40, clearing: false);
pending["limits"] = 41;
pending.SetPreview("preview", 41, clearing: false);
if (pending.GetAt(0) is not { Key: "preview", Value: 41 })
    throw new InvalidOperationException("Updating a pending preview changed its position.");
pending.SetPreview("preview", "clear", clearing: true);
if (pending.GetAt(0).Key != "limits" || pending.GetAt(1).Key != "preview")
    throw new InvalidOperationException("A preview clear must follow the final limits write.");
Console.WriteLine("Preview write ordering checks passed.");

Equal(AppRuleAmounts.Convert("hold", "shift", 95, 60, true, 40, 75), 15);
Equal(AppRuleAmounts.Convert("hold", "shift", 10, 60, true, 40, 75), -20);
Equal(AppRuleAmounts.Convert("hold", "shift", 85, 90, true, 40, 75), -5);
Equal(AppRuleAmounts.Convert("hold", "shift", 95, 90, true, 40, 75), 0);
Equal(AppRuleAmounts.Convert("hold", "shift", 95, 60, true, 50, 50), 0);
Equal(AppRuleAmounts.Convert("hold", "shift", 95, 60, false, 40, 75), 35);
Equal(AppRuleAmounts.Convert("shift", "hold", 35, 60, true, 40, 75), 75);
Equal(AppRuleAmounts.Convert("shift", "hold", 35, 60, true, 50, 50), 60);
Equal(AppRuleAmounts.Convert("pause", "hold", 0, 60, true, 40, 75), 60);
Console.WriteLine("Per-app Hold and Shift conversion checks passed.");

if (AppIconLayout.Fit(9, 194) != (9, 22) || AppIconLayout.Fit(9, 193) != (9, 11)
    || AppIconLayout.Fit(12, 200) != (12, 11) || AppIconLayout.Fit(13, 200) != (11, 11)
    || AppIconLayout.Fit(13, 282) != (13, 22))
    throw new InvalidOperationException("Folded app icons did not use the available width.");

static double Linear(double value) =>
    value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);

// Retain the exact luminance around the palette's contrast thresholds.
for (int channel = 0; channel < 256; channel++)
{
    byte red = (byte)channel;
    byte green = (byte)(255 - channel);
    byte blue = (byte)((channel + 128) % 256);
    Equal(PaletteLuminance.Srgb(red, green, blue),
        0.2126 * Linear(red / 255.0) + 0.7152 * Linear(green / 255.0) + 0.0722 * Linear(blue / 255.0));
    // Preset.defaults[4].whitepoint on the Mac: 7% shown is 0.3025 of full output.
    const double whitepoint = 0.25 + 0.75 * 0.07;
    var encoded = red / 255.0;
    var rest = 1 - encoded;
    Equal(PaletteLuminance.Late(red),
        Linear(encoded * (whitepoint + (1 - whitepoint) * rest * rest)) / Linear(whitepoint));
}
Console.WriteLine("Palette lookup matches the original luminance calculations.");
