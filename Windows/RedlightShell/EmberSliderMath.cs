namespace RedlightShell;

internal static class EmberSliderMath
{
    internal static double Percent(double value) => Math.Round(Math.Clamp(value, 0, 100), MidpointRounding.AwayFromZero);

    internal static double PointerValue(double x, double width, bool snapLow, bool snapHigh)
    {
        if (snapLow && x <= 11) return 0;
        if (snapHigh && x >= width - 11) return 100;
        return Percent(100 * (x - 7) / Math.Max(1, width - 14));
    }

    internal static (double Min, double Max) InputRange(double? low, double? high, double? shiftBaseline)
    {
        if (shiftBaseline is not { } baseline || low is not { } lower || high is not { } upper)
            return (0, 100);
        if (lower == upper) return (Percent(baseline), Percent(baseline));
        return (Percent(Math.Min(lower, baseline)), Percent(Math.Max(upper, baseline)));
    }

    // Reflect the upper-bound edit so the same gap and midpoint rules apply to both flags.
    internal static double Limit(bool upper, double proposed, double low, double high, bool step = false)
    {
        if (upper) return 100 - Limit(false, 100 - proposed, 100 - high, 100 - low, step);
        var value = Math.Clamp(proposed, 0, 100);
        var apart = Math.Max(0, high - 5);
        double edited;
        if (high >= 5 && value <= apart)
            edited = value;
        else if ((low > apart || high < 5) && low < high)
            edited = value < low ? (value < (apart + high) / 2 ? apart : low)
                                 : (value >= (low + high) / 2 ? high : low);
        else
            edited = high < 5 || value >= (apart + high) / 2 ? high : apart;
        if (step && edited == low && value != low)
        {
            if (low != high) return value > low ? high : apart;
            if (value < low && high >= 5) return apart;
        }
        return Percent(edited);
    }

    internal static (double Low, double High, bool Upper) DragLimit(
        double low, double high, bool upper, double proposed)
    {
        if (low == high) upper = ResolvePinned(low, proposed - low, upper);
        var value = Limit(upper, proposed, low, high);
        if (upper) high = value;
        else low = value;

        // A coalesced move can cross the entire pin in one sample. Consume the
        // rest of the movement immediately, even when the pointer stops there.
        if (low == high)
        {
            var nextUpper = ResolvePinned(low, proposed - low, upper);
            if (nextUpper != upper)
            {
                upper = nextUpper;
                var reopened = Limit(upper, proposed, low, high);
                if (upper) high = reopened;
                else low = reopened;
            }
        }
        return (low, high, upper);
    }

    internal static bool ResolvePinned(double pin, double delta, bool upper)
    {
        if (delta == 0) return upper;
        if (pin < 5) return true;
        if (pin > 95) return false;
        return delta > 0;
    }
}
