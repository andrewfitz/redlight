namespace Redlight.Engine;

public sealed partial class ProductEngine
{
    private bool attended;
    private bool wasLearningActive;
    private bool learnedStateDirty;
    private long learningSaveStarted;
    private TimeSpan learningSaveDelay;
    private bool closeLearningDay = true;
    private bool animateLearningDay;
    private bool learningStateUnavailable;
    private bool LearningAvailable => !learningStateUnavailable && auto is ILearnedAutoCalculator;
    private (string Id, int StandardOffsetSeconds, bool FixedOffset)? lastAutoZone;
    private bool away;
    private LearningStatus? learningStatus;
    private TimelinePoint[] solarTimeline = [];
    private IReadOnlyList<SolarSampleStatus>? predictedTimeline;
    private (double ColorOffset, double WhitepointOffset, LimitStatus Limits)? timelineStatusInputs;
    private IReadOnlyList<SolarSampleStatus> timelineStatus = [];
    private DateTimeOffset? sunset;
    private DateTimeOffset nextTimelineRefresh;
    private DateTimeOffset timelineDay;
    private double? manualElevation;
    private static readonly TimeSpan DeviceLocationFreshness = TimeSpan.FromHours(1);
    private static readonly TimeSpan DeviceLocationZoneCarryAge = TimeSpan.FromMinutes(15);
    private (DateTimeOffset AcquiredAt, long ReceivedAt, TimeSpan AgeAtReceipt)? deviceFixTime;
    private DateTimeOffset? locationZoneChangedAt;
    private Guid locationRevision = Guid.NewGuid();

    private void ObserveAutoZone((string Id, int StandardOffsetSeconds, bool FixedOffset) zone, DateTimeOffset now)
    {
        if (lastAutoZone == zone)
            return;
        if (lastAutoZone is { } previous)
        {
            locationZoneChangedAt = now;
            locationRevision = Guid.NewGuid();
            if (previous.StandardOffsetSeconds != zone.StandardOffsetSeconds && !TryCarryDeviceFix(previous, zone, now))
                deviceFixTime = null;
        }
        lastAutoZone = zone;
        InvalidateAuto(resetSunrise: true);
    }

    private bool TryCarryDeviceFix((string Id, int StandardOffsetSeconds, bool FixedOffset) previous,
        (string Id, int StandardOffsetSeconds, bool FixedOffset) zone, DateTimeOffset now)
    {
        if (auto is not IAutoTimeZoneSource source || !settings.DeviceLocationEnabled || settings.Latitude.HasValue
            || settings.LastLocationOffsetSeconds != previous.StandardOffsetSeconds
            || settings.LastLatitude is not double latitude || settings.LastLongitude is not double longitude
            || deviceFixTime is not { } fix || fix.AcquiredAt > now || now - fix.AcquiredAt >= DeviceLocationZoneCarryAge
            || fix.AgeAtReceipt + clock.GetElapsedTime(fix.ReceivedAt) >= DeviceLocationZoneCarryAge)
            return false;

        // A fix from the destination can arrive before the Windows zone changes.
        // Keep it only if it is closer to the new zone's estimate than the old one's.
        try
        {
            var input = AutoInputs(settings, now);
            var oldLocation = source.ResolveApproximateLocation(input, previous);
            var newLocation = source.ResolveApproximateLocation(input, zone);
            var coordinate = new GeoCoordinate(latitude, longitude);
            return oldLocation is not null && newLocation is not null
                && GreatCircleDistance(coordinate, newLocation) < GreatCircleDistance(coordinate, oldLocation)
                && TryCommitSettings(settings with { LastLocationOffsetSeconds = zone.StandardOffsetSeconds });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // An unavailable estimate leaves the regular zone-change fallback in place.
            return false;
        }
    }

    private static double GreatCircleDistance(GeoCoordinate first, GeoCoordinate second)
    {
        const double radians = Math.PI / 180;
        double lat = Math.Sin((second.Latitude - first.Latitude) * radians / 2);
        double lon = Math.Sin((second.Longitude - first.Longitude) * radians / 2);
        double h = lat * lat + Math.Cos(first.Latitude * radians) * Math.Cos(second.Latitude * radians) * lon * lon;
        return 2 * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    private bool IsCurrentDeviceFix(DateTimeOffset acquiredAt, DateTimeOffset now) =>
        acquiredAt <= now && now - acquiredAt < DeviceLocationFreshness
        && (locationZoneChangedAt is not { } changedAt || acquiredAt >= changedAt)
        && (deviceFixTime is not { } previous || acquiredAt >= previous.AcquiredAt);

    private void RecordDeviceFix(DateTimeOffset acquiredAt, DateTimeOffset now) =>
        deviceFixTime = (acquiredAt, clock.GetTimestamp(), now - acquiredAt);
    private AutoSample? plannedSample;
    private LearningStatus? plannedLearning;

    public void SetPresence(bool attended, bool away)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (this.attended == attended && this.away == away)
                return;
            this.attended = attended;
            if (away && !this.away && learnedStateDirty)
                learningSaveDelay = TimeSpan.Zero;
            this.away = away;
            InvalidateAuto();
            RefreshCore();
            if (away)
                FlushSettings();
        }
    }

    public int? DeviceLocationRefreshOffset()
    {
        lock (gate)
        {
            if (disposed || auto == null || !settings.Adaptive || !settings.DeviceLocationEnabled || settings.Latitude.HasValue)
                return null;
            var zone = AutoZone();
            ObserveAutoZone(zone, Now);
            return zone.StandardOffsetSeconds;
        }
    }

    public void NotifyWake()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            closeLearningDay = true;
            if (learnedStateDirty)
                learningSaveDelay = TimeSpan.Zero;
            InvalidateAuto(resetSunrise: true);
        }
    }

    private (string Id, int StandardOffsetSeconds, bool FixedOffset) AutoZone()
    {
        if (auto is IAutoTimeZoneSource source)
            return source.LocalTimeZone();
        var zone = TimeZoneInfo.Local;
        return (zone.Id, (int)zone.BaseUtcOffset.TotalSeconds, !zone.SupportsDaylightSavingTime);
    }

    private bool HasDeviceFix(Settings candidate) =>
        candidate.DeviceLocationEnabled && candidate.LastLatitude.HasValue
        && candidate.LastLocationOffsetSeconds == (lastAutoZone ?? AutoZone()).StandardOffsetSeconds;

    private AutoInput AutoInputs(Settings candidate, DateTimeOffset now)
    {
        var latitude = candidate.Latitude ?? (HasDeviceFix(candidate) ? candidate.LastLatitude : null);
        var longitude = candidate.Longitude ?? (HasDeviceFix(candidate) ? candidate.LastLongitude : null);
        return new(now.ToLocalTime(), latitude, longitude, candidate.Bedtime, candidate.Wake,
            candidate.Presets, candidate.Limits);
    }

    private void InvalidateAuto(bool resetSunrise = false)
    {
        nextAutoRefresh = default;
        if (resetSunrise)
        {
            manualElevation = null;
            nextSunriseRefresh = nextTimelineRefresh = default;
            effectiveLocation = null;
        }
    }

    private void RefreshAuto(DateTimeOffset now)
    {
        animateLearningDay = false;
        try
        {
            ObserveAutoZone(AutoZone(), now);
            if (auto == null)
                return;
            AutoInput? input = null;
            var learningActive = settings.Adaptive && settings.LearningEnabled && LearningAvailable;
            if (!learningActive && LearningAvailable && auto is ILearnedAutoCalculator idleLearning)
            {
                if (closeLearningDay && settings.LearningEnabled && settings.LearnedState != null)
                {
                    var closed = idleLearning.EvaluateLearning(input ??= AutoInputs(settings, now), settings.LearnedState,
                        LearningContext(settings, LearningActionKind.Tick));
                    ApplyLearningTick(closed);
                    closeLearningDay = false;
                    learningStatus = closed.Learning;
                }
                else if (wasLearningActive)
                {
                    var stopped = idleLearning.EvaluateLearning(input ??= AutoInputs(settings, now), settings.LearnedState,
                        LearningContext(settings, LearningActionKind.Tick));
                    ApplyLearningTick(stopped);
                    if (learnedStateDirty)
                        FlushPendingSettings(includeLearning: true);
                    learningStatus = stopped.Learning;
                }
                else if (learningStatus == null && settings.LearnedState != null)
                {
                    var restored = idleLearning.EvaluateLearning(input ??= AutoInputs(settings, now), settings.LearnedState,
                        LearningContext(settings, LearningActionKind.Sample));
                    learningStateUnavailable = restored.StateUnavailable;
                    learningStatus = restored.Learning;
                }
            }
            wasLearningActive = learningActive;
            if (now >= nextSunriseRefresh || now < nextSunriseRefresh.AddMinutes(-10))
            {
                (sunrise, effectiveLocation, manualElevation) = auto.ResolveEnvironment(input ??= AutoInputs(settings, now));
                nextSunriseRefresh = now.AddMinutes(10);
                if (sunrise > now && sunrise < nextSunriseRefresh)
                    nextSunriseRefresh = sunrise.Value.AddSeconds(1);
            }
            if (settings.Adaptive && (now >= nextAutoRefresh || now < nextAutoRefresh.AddSeconds(-5)))
            {
                nextAutoRefresh = now.AddSeconds(5);
                if (LearningAvailable && auto is ILearnedAutoCalculator native && settings.LearningEnabled)
                {
                    var evaluated = native.EvaluateLearning(input ??= AutoInputs(settings, now), settings.LearnedState, LearningContext(settings, LearningActionKind.Tick));
                    animateLearningDay = evaluated.DayClosed && !closeLearningDay;
                    ApplyLearningTick(evaluated);
                    closeLearningDay = false;
                    if (evaluated.StateUnavailable)
                    {
                        sample = auto.Calculate(input!);
                        ApplyPending();
                    }
                    else
                    {
                        sample = evaluated.Sample;
                    }
                    learningStatus = evaluated.Learning;
                }
                else
                {
                    sample = auto.Calculate(input ??= AutoInputs(settings, now));
                    ApplyPending();
                }
                autoError = null;
            }
            if (settings.Adaptive && (now >= nextTimelineRefresh || now < nextTimelineRefresh.AddMinutes(-10)))
            {
                // The live evaluation can rebase the bands and model before the chart is predicted.
                input = AutoInputs(settings, now);
                RefreshTimeline(input);
                var midnight = LocalMidnight(input.Now.Date.AddDays(1));
                var interval = predictedTimeline is null ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(30);
                nextTimelineRefresh = midnight < now + interval ? midnight : now + interval;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            autoError = "Auto could not calculate the solar position. " + error.Message;
            nextAutoRefresh = now.AddSeconds(5);
            nextSunriseRefresh = now.AddMinutes(1);
            nextTimelineRefresh = now.AddMinutes(1);
        }
    }

    private void ApplyLearningTick(LearnedAutoResult result)
    {
        if (result.StateUnavailable)
        {
            learningStateUnavailable = true;
            return;
        }
        var timestamp = clock.GetTimestamp();
        var updated = ApplyLearnedSettings(settings, result);
        if (updated with { LearnedState = settings.LearnedState } != settings)
        {
            // A changed learned band affects the configured output and uses the settings save schedule.
            TryCommitSettings(updated);
            return;
        }

        if (updated != settings)
        {
            settings = updated;
            if (!learnedStateDirty)
            {
                learningSaveStarted = timestamp;
                learningSaveDelay = away || closeLearningDay || result.DayClosed ? TimeSpan.Zero : TimeSpan.FromMinutes(10);
            }
            learnedStateDirty = true;
        }

        if (!learnedStateDirty || clock.GetElapsedTime(learningSaveStarted, timestamp) < learningSaveDelay)
            return;
        if (!FlushPendingSettings(includeLearning: true))
        {
            learningSaveStarted = timestamp;
            learningSaveDelay = TimeSpan.FromMinutes(1);
        }
    }

    private void ApplyPending()
    {
        if (sample is not { Elevation: not null } calculated ||
            (settings.PendingColor == null && settings.PendingWhitepoint == null))
            return;
        TryCommitSettings(settings with
        {
            ColorOffset = settings.PendingColor is { } color
                ? Offset(AutoBaseline(calculated, settings, LearningChannel.Color), color, settings.Limits.Color) : settings.ColorOffset,
            WhitepointOffset = settings.PendingWhitepoint is { } whitepoint
                ? Offset(AutoBaseline(calculated, settings, LearningChannel.Whitepoint), whitepoint, settings.Limits.Whitepoint) : settings.WhitepointOffset,
            PendingColor = null,
            PendingWhitepoint = null
        });
    }

    private static DateTimeOffset LocalMidnight(DateTime date)
    {
        var midnight = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
        var zone = TimeZoneInfo.Local;
        while (zone.IsInvalidTime(midnight))
            midnight = midnight.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(midnight) ? zone.GetAmbiguousTimeOffsets(midnight).Max() : zone.GetUtcOffset(midnight);
        return new(midnight, offset);
    }

    private IReadOnlyList<SolarSampleStatus> SolarTimelineStatus(DateTimeOffset now)
    {
        if (!settings.Adaptive || LocalMidnight(now.ToLocalTime().Date) != timelineDay)
            return [];
        if (predictedTimeline is { } prediction)
            return prediction;
        var inputs = (settings.ColorOffset, settings.WhitepointOffset, settings.Limits);
        if (timelineStatusInputs != inputs)
        {
            timelineStatus = Array.AsReadOnly(solarTimeline.Select(point => new SolarSampleStatus(point.At, point.Elevation,
                ApplyAuto(point.Color, settings.ColorOffset, settings.Limits.Color))
            {
                Whitepoint = ApplyAuto(point.Whitepoint, settings.WhitepointOffset, settings.Limits.Whitepoint),
            }).ToArray());
            timelineStatusInputs = inputs;
        }
        return timelineStatus;
    }

    private void RefreshTimeline(AutoInput input)
    {
        const int minutesPerSample = 15;
        var now = input.Now;
        // Use local midnight for the visual arc, and include one night beyond it for the
        // next event in far-northern or southern time zones.
        var localZone = TimeZoneInfo.Local;
        var midnight = LocalMidnight(now.Date);
        var tomorrow = LocalMidnight(now.Date.AddDays(1));
        var prediction = (auto as ISolarTimelinePredictor)?.PredictTimeline(input, learningStateUnavailable ? null : settings.LearnedState,
            LearningContext(settings, LearningActionKind.Sample));
        predictedTimeline = prediction is null ? null : Array.AsReadOnly(prediction.Points.ToArray());
        if (prediction is not null)
        {
            sunset = prediction.NextSunset;
            timelineDay = midnight;
            return;
        }
        var plotMinutes = (tomorrow - midnight).TotalMinutes;
        var samples = new List<TimelinePoint>();
        const double horizon = -.833;
        sunset = null;
        TimelinePoint? previous = null;
        for (var elapsed = 0; elapsed <= 50 * 60; elapsed += minutesPerSample)
        {
            var time = TimeZoneInfo.ConvertTime(midnight.AddMinutes(elapsed), localZone);
            var position = auto!.Calculate(input with { Now = time });
            if (position.Elevation is not double elevation)
                break;
            var point = new TimelinePoint(time, elevation, AutoBaseline(position, settings, LearningChannel.Color),
                AutoBaseline(position, settings, LearningChannel.Whitepoint));
            if (elapsed <= plotMinutes)
                samples.Add(point);
            if (previous is { Elevation: > horizon } before && elevation <= horizon && time >= now)
            {
                var fraction = (before.Elevation - horizon) / (before.Elevation - elevation);
                var estimated = before.At.AddTicks((long)((time - before.At).Ticks * fraction));
                if (estimated > now && sunset == null)
                    sunset = estimated;
            }
            if (elapsed >= plotMinutes && sunset != null)
                break;
            previous = point;
        }
        solarTimeline = [.. samples];
        timelineStatusInputs = null;
        timelineDay = midnight;
    }

    private sealed record TimelinePoint(DateTimeOffset At, double Elevation, double Color, double Whitepoint);

    private LearningAction LearningContext(Settings candidate, LearningActionKind kind, LearningChannel channel = LearningChannel.Both,
        double? value = null, double? otherValue = null, bool slider = false, bool? upperLimit = null)
    {
        var evidence = limitPreview is null && attended && Enabled && !Paused && !Peeking && ActiveRule?.Kind is not ("pause" or "hold");
        var active = candidate.Adaptive && (candidate.LearningEnabled || kind == LearningActionKind.Disable);
        return new(kind, channel, value, otherValue, slider, evidence, away, active,
            candidate.ColorOffset, candidate.WhitepointOffset, kind == LearningActionKind.Tick && closeLearningDay, upperLimit);
    }

    private Settings Nudge(Settings current, LearningChannel channel, double value, bool slider)
    {
        var whole = Whole(value);
        var next = channel == LearningChannel.Color
            ? current with { Color = whole, ActivePreset = null }
            : current with { Whitepoint = whole, ActivePreset = null };
        if (!current.Adaptive)
            return next;
        if (current.LearningEnabled && LearningAvailable)
            return PlanLearned(next, LearningActionKind.Nudge, channel, whole, slider: slider);
        var color = channel == LearningChannel.Color;
        var band = color ? current.Limits.Color : current.Limits.Whitepoint;
        if (band.Min == band.Max)
            return ChangeBand(next, channel, new(whole, whole));
        if (slider && (whole < band.Min || whole > band.Max))
        {
            band = new(Math.Min(band.Min, whole), Math.Max(band.Max, whole));
            next = ChangeBand(next, channel, band);
        }
        var currentSample = current.Limits != next.Limits ? auto?.Calculate(AutoInputs(next, Now)) : sample;
        var baseline = currentSample is { Elevation: not null } calculated
            ? AutoBaseline(calculated, next, channel) : (double?)null;
        var known = baseline.HasValue;
        return color
            ? next with { ColorOffset = known ? Offset(baseline!.Value, whole, band) : 0, PendingColor = known ? null : whole }
            : next with { WhitepointOffset = known ? Offset(baseline!.Value, whole, band) : 0, PendingWhitepoint = known ? null : whole };
    }

    private Settings ChangeBand(Settings current, LearningChannel channel, BandStatus band)
    {
        if (channel == LearningChannel.Color)
        {
            return current with
            {
                Limits = current.Limits with { Color = band }
            };
        }
        return current with
        {
            Limits = current.Limits with { Whitepoint = band }
        };
    }

    private Settings ResetChannel(Settings current, LearningChannel channel)
    {
        var next = channel == LearningChannel.Color
            ? current with { Color = 100, ColorOffset = 0, PendingColor = null, ActivePreset = null,
                Limits = current.Limits with { Color = Settings.FactoryLimits.Color } }
            : current with { Whitepoint = 100, WhitepointOffset = 0, PendingWhitepoint = null, ActivePreset = null,
                Limits = current.Limits with { Whitepoint = Settings.FactoryLimits.Whitepoint } };
        return next.LearnedState != null && LearningAvailable
            ? PlanLearned(next, LearningActionKind.ResetChannel, channel) : next;
    }

    private Settings RebasePreset(Settings current, Levels set)
    {
        if (current.LearningEnabled && LearningAvailable)
            return PlanLearned(current, LearningActionKind.Preset, value: set.Color, otherValue: set.Whitepoint);
        if (auto == null)
            return current;
        var position = auto.Calculate(AutoInputs(current, Now));
        if (position.Elevation == null)
            return current;
        return current with
        {
            ColorOffset = Offset(AutoBaseline(position, current, LearningChannel.Color), set.Color, current.Limits.Color),
            WhitepointOffset = Offset(AutoBaseline(position, current, LearningChannel.Whitepoint), set.Whitepoint, current.Limits.Whitepoint)
        };
    }

    private Settings PlanLearning(Settings current, string value)
    {
        if (learningStateUnavailable)
            throw SystemFailure("The saved learning model cannot be read by this version of Redlight.");
        if (!LearningAvailable)
            throw SystemFailure("Learning is unavailable in this copy of Redlight.");
        var (set, _) = GetLevels();
        switch (value)
        {
            case "on":
            case "off":
            case "toggle":
            {
                var enabled = value == "toggle" ? !current.LearningEnabled : value == "on";
                if (enabled == current.LearningEnabled)
                    return current;
                var action = enabled ? LearningActionKind.Enable : LearningActionKind.Disable;
                return PlanLearned(current with { LearningEnabled = enabled }, action,
                    value: set.Color, otherValue: set.Whitepoint);
            }
            case "reset":
                return PlanLearned(current, LearningActionKind.Reset);
            case "restore":
                if (LearningStatus().Backups == 0)
                    throw Invalid("There is no earlier learning to restore.");
                return PlanLearned(current, LearningActionKind.Restore);
            default:
                throw Invalid("Use learn on, off, toggle, reset, or restore.");
        }
    }

    private Settings PlanLearned(Settings current, LearningActionKind kind, LearningChannel channel = LearningChannel.Both,
        double? value = null, double? otherValue = null, bool slider = false, bool? upperLimit = null)
    {
        var result = ((ILearnedAutoCalculator)auto!).EvaluateLearning(AutoInputs(current, Now), current.LearnedState,
            LearningContext(current, kind, channel, value, otherValue, slider, upperLimit));
        if (result.StateUnavailable)
        {
            learningStateUnavailable = true;
            throw SystemFailure("The saved learning model cannot be read by this version of Redlight.");
        }
        plannedSample = result.Sample;
        plannedLearning = result.Learning;
        return ApplyLearnedSettings(current, result);
    }

    private static Settings ApplyLearnedSettings(Settings current, LearnedAutoResult result) =>
        current with { LearnedState = result.State, Limits = result.Limits, ColorOffset = result.ColorOffset,
            WhitepointOffset = result.WhitepointOffset, PendingColor = null, PendingWhitepoint = null };

    private static double AutoBaseline(AutoSample calculated, Settings candidate, LearningChannel channel)
    {
        var color = channel == LearningChannel.Color;
        var band = color ? candidate.Limits.Color : candidate.Limits.Whitepoint;
        var exact = color ? calculated.BandedColor : calculated.BandedWhitepoint;
        if (exact is double value)
            return Banded(value, band);

        var day = candidate.Presets[0];
        var late = candidate.Presets[^1];
        var curve = color ? calculated.Color : calculated.Whitepoint;
        var flat = color ? day.Color == late.Color : day.Whitepoint == late.Whitepoint;
        return flat ? Banded(curve, band) : band.Min + (band.Max - band.Min) * (curve / 100);
    }

    private static double Offset(double baseline, double desired, BandStatus band) => Banded(desired, band) - Banded(baseline, band);

    private LearningStatus LearningStatus() => learningStatus is { } latest
        ? latest with { Enabled = settings.LearningEnabled && !learningStateUnavailable, Summary = latest.Summary.ToArray() }
        : new(settings.LearningEnabled && !learningStateUnavailable, 0, [], 0, 0, 0);
}
