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
            if (SettingsRefreshDelay(timestamp) is { } settingsDelay)
                Earlier(settingsDelay);
            foreach (var fade in fades)
            {
                if (fade is not { } transition)
                    continue;
                if (outputFailures == 0)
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

            if (outputFailures > 0)
                Earlier(OutputRetryDelay - clock.GetElapsedTime(outputFailedAt, timestamp));

            return delay;

            void Earlier(TimeSpan candidate)
            {
                // Use a positive delay when a deadline has already passed.
                if (candidate < delay)
                    delay = candidate > TimeSpan.Zero ? candidate : TimeSpan.FromMilliseconds(1);
            }
        }
    }

    public bool IsFading { get { lock (gate) return Fading; } }

    public bool IsPeeking { get { lock (gate) return Peeking; } }

    public (bool ShowsTint, bool Inverted, int TargetColor, string StatusLine) TrayStatus()
    {
        lock (gate)
        {
            var rule = ActiveRule;
            var active = Enabled ? rule : null;
            // Show the last applied frame through fade-out. Only refresh advances the
            // fade, so reading the tray cannot consume an unapplied final frame.
            return (Array.Exists(lastApplied, static effect => effect.Enabled),
                Array.Exists(lastApplied, static effect => effect.Inverted), Whole(GetLevels(rule).Target.Color),
                StatusLine(active is null ? null : foreground?.Name, active));
        }
    }

    private string StatusLine(string? activeAppName, StoredRule? rule)
    {
        if (quitting)
            return "Quitting…";
        var message = settings.Adaptive ? automationUnavailable ?? autoError ?? sample?.StatusLine ?? "Location needed" : "";
        if (settings.Adaptive && settings.Latitude == null && HasDeviceFix(settings) && message.EndsWith(" · manual", StringComparison.Ordinal))
            message = message[..^" · manual".Length];
        if (activeAppName is not null && rule is not null)
            message += (message.Length > 0 ? " · " : "") + $"{activeAppName}: {rule.Kind}";
        return message;
    }
}
