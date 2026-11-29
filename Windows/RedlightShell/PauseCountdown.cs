namespace RedlightShell;

internal readonly record struct PauseCountdown(long Minutes, TimeSpan? NextTick)
{
    private long Hours => Minutes / 60;
    private long Remainder => Minutes % 60;

    public string Compact => Minutes < 100 ? $"{Minutes}m" : $"{Hours + (Remainder == 0 ? 0 : 1)}h";

    public string Long => Hours == 0 ? $"{Minutes} min" : Remainder == 0 ? $"{Hours} h" : $"{Hours} h {Remainder} m";

    public string Spoken => Hours == 0 ? Count(Minutes, "minute") : Remainder == 0 ? Count(Hours, "hour") :
        $"{Count(Hours, "hour")} {Count(Remainder, "minute")}";

    public static PauseCountdown From(TimeSpan remaining)
    {
        long minutes = Math.Max(1, (long)Math.Ceiling(remaining.TotalMinutes));
        // Sunrise pauses can begin and end between whole minutes on the wall clock.
        return new(minutes, minutes > 1 ? remaining - TimeSpan.FromMinutes(minutes - 1) : null);
    }

    private static string Count(long value, string unit) => $"{value} {unit}{(value == 1 ? "" : "s")}";
}
