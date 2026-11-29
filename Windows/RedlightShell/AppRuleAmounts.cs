namespace RedlightShell;

internal static class AppRuleAmounts
{
    // The Auto band includes the current global value while it is moving back inside the flags.
    internal static int Convert(string from, string to, int configured, int baseline, bool automatic,
        int minimum, int maximum)
    {
        bool fixedChannel = automatic && minimum == maximum;
        int lower = automatic ? Math.Min(minimum, baseline) : 0;
        int upper = automatic ? Math.Max(maximum, baseline) : 100;
        int shown = from switch
        {
            "hold" => configured,
            "shift" when !fixedChannel => Math.Clamp(baseline + configured, lower, upper),
            _ => baseline,
        };
        if (to == "hold")
            return shown;
        return fixedChannel ? 0 : Math.Clamp(shown, lower, upper) - baseline;
    }
}
