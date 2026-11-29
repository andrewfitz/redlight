using RedlightShell;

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
