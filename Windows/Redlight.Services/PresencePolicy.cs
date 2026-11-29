namespace Redlight.Services;

internal enum NotificationState
{
    Unknown = 0,
    NotPresent = 1,
    FullscreenOrPresentation = 2,
    ExclusiveFullscreen = 3,
    Presentation = 4,
    AcceptsNotifications = 5,
    QuietTime = 6,
    StoreApp = 7
}

internal static class PresencePolicy
{
    private static readonly TimeSpan AttendedUntilIdle = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan AwayAfterIdle = TimeSpan.FromMinutes(30);

    internal static (TimeSpan Idle, bool CountAsPresent, bool ClearlyAway) Classify(
        bool sessionAway, TimeSpan idle, NotificationState notification, bool displayRequired = false)
    {
        if (sessionAway || notification == NotificationState.NotPresent)
            return (idle, false, true);

        // Playback may keep a learning day open. New learning evidence still requires recent input.
        bool presentation = notification is NotificationState.FullscreenOrPresentation
            or NotificationState.ExclusiveFullscreen or NotificationState.Presentation;
        return (idle, idle < AttendedUntilIdle, idle >= AwayAfterIdle && !presentation && !displayRequired);
    }
}
