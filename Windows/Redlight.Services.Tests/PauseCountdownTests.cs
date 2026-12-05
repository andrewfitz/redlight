using RedlightShell;

internal static class PauseCountdownTests
{
    public static void Run()
    {
        foreach (var (minutes, compact, description) in new[]
        {
            (1, "1m", "1 minute"), (60, "60m", "1 hour"), (99, "99m", "1 hour 39 minutes"),
            (100, "2h", "1 hour 40 minutes"), (120, "2h", "2 hours"), (121, "3h", "2 hours 1 minute")
        })
        {
            var count = PauseCountdown.From(TimeSpan.FromMinutes(minutes));
            if (count.Compact != compact || count.Spoken != description)
                throw new Exception($"Unexpected countdown for {minutes} minutes.");
        }
        var sunrise = PauseCountdown.From(TimeSpan.FromSeconds(3601.25));
        if (sunrise.Long != "1 h 1 m" || sunrise.NextTick != TimeSpan.FromSeconds(1.25) ||
            PauseCountdown.From(TimeSpan.Zero) != new PauseCountdown(1, null))
            throw new Exception("A sunrise pause must round up and refresh at its own next minute boundary.");
    }
}
