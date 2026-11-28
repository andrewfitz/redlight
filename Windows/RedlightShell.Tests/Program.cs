using RedlightShell;

static void Equal(double actual, double expected)
{
    if (actual != expected) throw new InvalidOperationException($"Expected {expected}, received {actual}.");
}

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
Console.WriteLine("Ember slider pointer, pin and keyboard checks passed.");
