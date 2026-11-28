using Redlight.Services;

internal static class PresencePolicyTests
{
    internal static void Run()
    {
        var tenMinutes = TimeSpan.FromMinutes(10);
        var thirtyMinutes = TimeSpan.FromMinutes(30);

        Check("Recent input", false, tenMinutes - TimeSpan.FromMilliseconds(1), NotificationState.Unknown, true, false);
        Check("Idle attendance cutoff", false, tenMinutes, NotificationState.AcceptsNotifications, false, false);
        Check("Before closing cutoff", false, thirtyMinutes - TimeSpan.FromMilliseconds(1),
            NotificationState.AcceptsNotifications, false, false);
        Check("Idle closing cutoff", false, thirtyMinutes, NotificationState.AcceptsNotifications, false, true);
        Check("Explorer query failure", false, thirtyMinutes, NotificationState.Unknown, false, true);
        Check("Quiet time alone", false, thirtyMinutes, NotificationState.QuietTime, false, true);
        Check("Store app alone", false, thirtyMinutes, NotificationState.StoreApp, false, true);
        Check("Windowed fullscreen or presentation", false, thirtyMinutes, NotificationState.FullscreenOrPresentation, false, false);
        Check("Exclusive fullscreen", false, thirtyMinutes, NotificationState.ExclusiveFullscreen, false, false);
        Check("Windows presentation mode", false, thirtyMinutes, NotificationState.Presentation, false, false);
        Check("Inactive session overrides presentation", true, tenMinutes, NotificationState.Presentation, false, true);
        Check("Shell reports locked or inactive", false, TimeSpan.Zero, NotificationState.NotPresent, false, true);
        Console.WriteLine("Windows presence policy passed 12 cases.");
    }

    private static void Check(string scenario, bool away, TimeSpan idle, NotificationState state, bool present, bool clearlyAway)
    {
        var actual = PresencePolicy.Classify(away, idle, state);
        if (actual != (idle, present, clearlyAway))
            throw new InvalidOperationException($"{scenario}: expected ({idle}, {present}, {clearlyAway}), got {actual}.");
    }
}
