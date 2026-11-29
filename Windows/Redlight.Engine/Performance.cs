namespace Redlight.Engine;

public sealed partial class ProductEngine
{
    /// <summary>Time until the next animation frame, lease expiry or scheduled update.</summary>
    public TimeSpan NextRefreshDelay(TimeSpan maximum)
    {
        lock (gate)
        {
            var now = Now;
            var timestamp = clock.GetTimestamp();
            var delay = maximum;
            if (fade is { } transition)
            {
                Earlier(TimeSpan.FromMilliseconds(output.SupportsFastTransitions ? 33 : 100));
                Earlier(transition.Duration - clock.GetElapsedTime(transition.Timestamp, timestamp));
            }

            if (peek is { } lease)
                Earlier(TimeSpan.FromSeconds(4) - clock.GetElapsedTime(lease.Timestamp, timestamp));
            if (limitPreview is { } preview)
                Earlier(LimitPreviewDuration - clock.GetElapsedTime(preview.Timestamp, timestamp));
            if (saturationPreview is { } saturation)
                Earlier(LimitPreviewDuration - clock.GetElapsedTime(saturation.Timestamp, timestamp));
            if (shortcutPeek is { } shortcutLease)
                Earlier(TimeSpan.FromSeconds(4) - clock.GetElapsedTime(shortcutLease.Timestamp, timestamp));

            // Retry a failed expiration save on the normal cadence.
            if (settings.PausedUntil is { } pause && pause > now)
                Earlier(pause - now);

            if (auto is not null)
            {
                Earlier(nextSunriseRefresh - now);
                if (settings.Adaptive)
                {
                    Earlier(nextAutoRefresh - now);
                    Earlier(nextTimelineRefresh - now);
                }
            }

            if (outputError is not null)
                Earlier(TimeSpan.FromMilliseconds(100));

            return delay;

            void Earlier(TimeSpan candidate)
            {
                // Use a positive delay when a deadline has already passed.
                if (candidate < delay)
                    delay = candidate > TimeSpan.Zero ? candidate : TimeSpan.FromMilliseconds(1);
            }
        }
    }

    public (bool ShowsTint, bool Inverted, int TargetColor, string StatusLine) TrayStatus()
    {
        lock (gate)
        {
            var rule = ActiveRule;
            var active = Enabled ? rule : null;
            // Show the last applied frame through fade-out. Only refresh advances the
            // fade, so reading the tray cannot consume an unapplied final frame.
            return (Array.Exists(lastApplied, static effect => effect.Enabled),
                Array.Exists(lastApplied, static effect => effect.Inverted), GetLevels(rule).Target.Color,
                StatusLine(active is null ? null : foreground?.Name, active));
        }
    }

    private string StatusLine(string? activeAppName, StoredRule? rule)
    {
        var message = settings.Adaptive ? autoError ?? sample?.StatusLine ?? "Location needed" : "";
        if (settings.Adaptive && settings.DeviceLocationEnabled && settings.Latitude == null
            && settings.LastLatitude != null && message.EndsWith(" · manual", StringComparison.Ordinal))
            message = message[..^" · manual".Length];
        if (activeAppName is not null && rule is not null)
            message += (message.Length > 0 ? " · " : "") + $"{activeAppName}: {rule.Kind}";
        return message;
    }
}
