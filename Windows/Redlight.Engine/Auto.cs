namespace Redlight.Engine;

public sealed partial class ProductEngine
{
    private bool attended;
    private bool wasLearningActive;
    private bool learnedStateDirty;
    private DateTimeOffset nextLearningSave;
    private bool away;
    private LearningStatus? learningStatus;
    private TimelinePoint[] solarTimeline = [];
    private IReadOnlyList<SolarSampleStatus>? predictedTimeline;
    private (double ColorOffset, double WhitepointOffset, LimitStatus Limits)? timelineStatusInputs;
    private IReadOnlyList<SolarSampleStatus> timelineStatus = [];
    private DateTimeOffset? sunset;
    private DateTimeOffset nextTimelineRefresh;
    private DateTimeOffset timelineDay;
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
                nextLearningSave = Now;
            this.away = away;
            InvalidateAuto();
            RefreshCore();
        }
    }

    private AutoInput AutoInputs(Settings candidate, DateTimeOffset now)
    {
        var latitude = candidate.Latitude ?? (candidate.DeviceLocationEnabled ? candidate.LastLatitude : null);
        var longitude = candidate.Longitude ?? (candidate.DeviceLocationEnabled ? candidate.LastLongitude : null);
        return new(now.ToLocalTime(), latitude, longitude, candidate.Bedtime, candidate.Wake,
            candidate.Presets, candidate.Limits);
    }

    private void InvalidateAuto(bool resetSunrise = false)
    {
        nextAutoRefresh = default;
        if (resetSunrise)
        {
            nextSunriseRefresh = nextTimelineRefresh = default;
            effectiveLocation = null;
        }
    }

    private void RefreshAuto(DateTimeOffset now)
    {
        if (auto == null)
            return;
        try
        {
            AutoInput? input = null;
            var learningActive = settings.Adaptive && settings.LearningEnabled && auto is ILearnedAutoCalculator;
            if (!learningActive && auto is ILearnedAutoCalculator idleLearning)
            {
                if (wasLearningActive)
                {
                    var stopped = idleLearning.EvaluateLearning(input ??= AutoInputs(settings, now), settings.LearnedState,
                        LearningContext(settings, LearningActionKind.Tick));
                    ApplyLearningTick(stopped, now);
                    if (learnedStateDirty)
                        TrySave(settings, flushLearning: true);
                    learningStatus = stopped.Learning;
                }
                else if (learningStatus == null && settings.LearnedState != null)
                {
                    var restored = idleLearning.EvaluateLearning(input ??= AutoInputs(settings, now), settings.LearnedState,
                        LearningContext(settings, LearningActionKind.Sample));
                    learningStatus = restored.Learning;
                }
            }
            wasLearningActive = learningActive;
            if (now >= nextSunriseRefresh || now < nextSunriseRefresh.AddMinutes(-10))
            {
                (sunrise, effectiveLocation) = auto.ResolveSunrise(input ??= AutoInputs(settings, now));
                nextSunriseRefresh = now.AddMinutes(10);
                if (sunrise > now && sunrise < nextSunriseRefresh)
                    nextSunriseRefresh = sunrise.Value.AddSeconds(1);
            }
            if (settings.Adaptive && (now >= nextAutoRefresh || now < nextAutoRefresh.AddSeconds(-5)))
            {
                nextAutoRefresh = now.AddSeconds(5);
                if (auto is ILearnedAutoCalculator native && settings.LearningEnabled)
                {
                    var evaluated = native.EvaluateLearning(input ??= AutoInputs(settings, now), settings.LearnedState, LearningContext(settings, LearningActionKind.Tick));
                    ApplyLearningTick(evaluated, now);
                    sample = evaluated.Sample;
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

    private void ApplyLearningTick(LearnedAutoResult result, DateTimeOffset now)
    {
        var updated = ApplyLearnedSettings(settings, result);
        if (updated with { LearnedState = settings.LearnedState } != settings)
        {
            // A changed learned band affects the configured output and is durable immediately.
            TrySave(updated);
            return;
        }

        if (updated != settings)
        {
            settings = updated;
            if (!learnedStateDirty)
                nextLearningSave = away ? now : now.AddMinutes(10);
            learnedStateDirty = true;
        }

        if (!learnedStateDirty || now < nextLearningSave)
            return;
        if (!TrySave(settings, flushLearning: true))
            nextLearningSave = now.AddMinutes(1);
    }

    private void ApplyPending()
    {
        if (sample is not { Elevation: not null } calculated ||
            (settings.PendingColor == null && settings.PendingWhitepoint == null))
            return;
        TrySave(settings with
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
        var prediction = (auto as ISolarTimelinePredictor)?.PredictTimeline(input, settings.LearnedState,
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
        double? value = null, double? otherValue = null, bool slider = false)
    {
        var evidence = attended && Enabled && !Paused && !Peeking && ActiveRule?.Kind is not ("pause" or "hold");
        var active = candidate.Adaptive && (candidate.LearningEnabled || kind == LearningActionKind.Disable);
        return new(kind, channel, value, otherValue, slider, evidence, away, active,
            candidate.ColorOffset, candidate.WhitepointOffset);
    }

    private Settings Nudge(Settings current, LearningChannel channel, double value, bool slider)
    {
        var whole = Whole(value);
        var next = channel == LearningChannel.Color
            ? current with { Color = whole, ActivePreset = null }
            : current with { Whitepoint = whole, ActivePreset = null };
        if (!current.Adaptive)
            return next;
        if (current.LearningEnabled && auto is ILearnedAutoCalculator)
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
                Limits = current.Limits with { Color = band },
                ColorOffset = band.Min == band.Max ? 0 : current.ColorOffset
            };
        }
        return current with
        {
            Limits = current.Limits with { Whitepoint = band },
            WhitepointOffset = band.Min == band.Max ? 0 : current.WhitepointOffset
        };
    }

    private Settings ResetChannel(Settings current, LearningChannel channel)
    {
        var next = channel == LearningChannel.Color
            ? current with { Color = 100, ColorOffset = 0, PendingColor = null, ActivePreset = null,
                Limits = current.Limits with { Color = Settings.FactoryLimits.Color } }
            : current with { Whitepoint = 100, WhitepointOffset = 0, PendingWhitepoint = null, ActivePreset = null,
                Limits = current.Limits with { Whitepoint = Settings.FactoryLimits.Whitepoint } };
        return next.LearnedState != null && auto is ILearnedAutoCalculator
            ? PlanLearned(next, LearningActionKind.ResetChannel, channel) : next;
    }

    private Settings RebasePreset(Settings current, Levels set)
    {
        if (current.LearningEnabled && auto is ILearnedAutoCalculator)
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
        if (auto is not ILearnedAutoCalculator)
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
        double? value = null, double? otherValue = null, bool slider = false)
    {
        var result = ((ILearnedAutoCalculator)auto!).EvaluateLearning(AutoInputs(current, Now), current.LearnedState,
            LearningContext(current, kind, channel, value, otherValue, slider));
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
        ? latest with { Enabled = settings.LearningEnabled, Summary = latest.Summary.ToArray() }
        : new(settings.LearningEnabled, 0, [], 0, 0, 0);
}
