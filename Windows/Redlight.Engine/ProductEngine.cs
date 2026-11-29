using System.Text.Json;

namespace Redlight.Engine;

public sealed partial class ProductEngine : IDisposable
{
    private readonly object gate = new();
    private readonly SettingsStore store;
    private readonly IDisplayOutput output;
    private readonly IAutoCalculator? auto;
    private readonly ISystemSettings? system;
    private readonly TimeProvider clock;
    private readonly string version;
    private Settings settings;
    private DisplayDescriptor[] displays = [];
    private ForegroundApp? foreground;
    private PeekLease? peek;
    private PeekLease? shortcutPeek;
    private LimitPreview? limitPreview;
    private SaturationPreview? saturationPreview;
    private LoginStatus? login;
    private string? outputError;
    private string? settingsError;
    private bool disposed;
    private DateTimeOffset? sunrise;
    private GeoCoordinate? effectiveLocation;
    private DateTimeOffset nextSunriseRefresh;
    private DateTimeOffset nextAutoRefresh;
    private AutoSample? sample;
    private string? autoError;
    private DisplayEffect[] lastApplied = [];
    private bool forceApply;
    private DisplayEffect[] targetEffects = [];
    private Fade? fade;

    private static readonly TimeSpan LimitPreviewDuration = TimeSpan.FromSeconds(2);
    private sealed record LimitPreview(long Timestamp, LearningChannel Channel, int Value);
    private sealed record SaturationPreview(long Timestamp, int Value);
    private sealed record PeekLease(long Timestamp, bool WasPaused);
    private sealed record Fade(long Timestamp, TimeSpan Duration, DisplayEffect[] From, bool GlobalLevels);
    private readonly record struct Levels(int Color, int Whitepoint, int Saturation);

    public ProductEngine(string settingsDirectory, IDisplayOutput output, IAutoCalculator? auto = null,
        TimeProvider? clock = null, ISystemSettings? system = null, string version = "2.0.0")
    {
        this.output = output;
        this.auto = auto;
        this.clock = clock ?? TimeProvider.System;
        this.system = system;
        this.version = version;
        store = new(settingsDirectory);
        (settings, settingsError) = store.Load();
        RefreshCore();
    }

    public ProductStatus Snapshot() => Snapshot(refresh: true);

    public ProductStatus Snapshot(bool refresh)
    {
        lock (gate)
        {
            if (disposed)
                return new() { Running = false };
            if (refresh)
                RefreshCore();
            return SnapshotCore();
        }
    }

    public void Refresh()
    {
        lock (gate)
        {
            if (!disposed)
                RefreshCore();
        }
    }

    public void SetDisplays(IReadOnlyList<DisplayDescriptor> inventory)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var next = inventory.Where(display => !string.IsNullOrWhiteSpace(display.Key))
                .DistinctBy(display => display.Key, StringComparer.OrdinalIgnoreCase)
                .Select(display => display with { Kelvins = display.Kelvins is { Count: 101 } ? display.Kelvins.ToArray() : null })
                .ToArray();
            displays = next;
            forceApply = true;
            RefreshCore(.7);
        }
    }

    public void ReapplyOutput()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            forceApply = true;
            RefreshCore();
        }
    }

    public void SetForegroundApp(ForegroundApp? app)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (foreground == app)
                return;
            saturationPreview = null;
            foreground = app;
            InvalidateAuto();
            RefreshCore(.4);
        }
    }

    public void SetLoginStatus(bool enabled, bool requiresApproval = false)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            login = new(enabled, requiresApproval);
        }
    }

    public void SetAutomaticLocation(double? latitude, double? longitude)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!settings.DeviceLocationEnabled || !ValidLocation(latitude, longitude)
                || settings.LastLatitude == latitude && settings.LastLongitude == longitude)
                return;
            TrySave(settings with { LastLatitude = latitude, LastLongitude = longitude });
            InvalidateAuto(resetSunrise: true);
            RefreshCore(2, globalLevels: true);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            TrySave(settings, flushLearning: true);
            disposed = true;
            output.Dispose();
        }
    }

    private DateTimeOffset Now => clock.GetUtcNow();
    private bool Enabled => displays.Any(display => Preference(display.Key).Enabled);
    private bool Peeking => peek != null || shortcutPeek != null;
    private bool Paused => settings.PausedUntil > Now;
    private StoredRule? ActiveRule => foreground == null ? null : FindRule(foreground.BundleID)
        ?? FindRule(foreground.ExecutablePath ?? foreground.BundleID)
        ?? FindRule(ExecutableName(foreground.ExecutablePath ?? foreground.BundleID));
    private StoredRule? FindRule(string id) => settings.Rules.FirstOrDefault(rule =>
        rule.BundleID.Equals(id, StringComparison.OrdinalIgnoreCase));

    private static string ExecutableName(string id) => id[(Math.Max(id.LastIndexOf('\\'), id.LastIndexOf('/')) + 1)..];

    private DisplayPreference Preference(string key) => settings.Displays.GetValueOrDefault(key) ?? new();

    private Dictionary<string, DisplayPreference> CopyDisplays() => new(settings.Displays, StringComparer.OrdinalIgnoreCase);

    private bool TrySave(Settings candidate, bool flushLearning = false)
    {
        if (candidate == settings && !(flushLearning && learnedStateDirty))
            return true;
        try
        {
            store.Save(candidate);
            settings = candidate;
            learnedStateDirty = false;
            nextLearningSave = default;
            settingsError = null;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            settingsError = "Redlight could not save the settings. " + error.Message;
            return false;
        }
    }

    private void RefreshCore(double transitionSeconds = 0, bool globalLevels = false)
    {
        var timestamp = clock.GetTimestamp();
        var now = Now;
        if (limitPreview is { } preview &&
            (clock.GetElapsedTime(preview.Timestamp, timestamp) >= LimitPreviewDuration || !settings.Adaptive))
            limitPreview = null;
        if (saturationPreview is { } saturation && (settings.SaturationEnabled ||
            clock.GetElapsedTime(saturation.Timestamp, timestamp) >= LimitPreviewDuration))
            saturationPreview = null;
        if (LeaseExpired(peek, timestamp))
        {
            peek = null;
            transitionSeconds = Math.Max(transitionSeconds, .15);
        }
        if (LeaseExpired(shortcutPeek, timestamp))
        {
            shortcutPeek = null;
            transitionSeconds = Math.Max(transitionSeconds, .15);
        }
        if (settings.PausedUntil is { } deadline)
        {
            if (deadline <= now)
            {
                TrySave(settings with { PausedUntil = null });
                transitionSeconds = Math.Max(transitionSeconds, .7);
            }
            else if (!settings.PauseUsesDeadline && deadline - now > TimeSpan.FromMinutes(settings.PauseMinutes))
            {
                TrySave(settings with { PausedUntil = now.AddMinutes(settings.PauseMinutes) });
            }
        }

        RefreshAuto(now);
        var (_, levels) = GetLevels();
        if (limitPreview is { } limit)
            levels = limit.Channel == LearningChannel.Color
                ? levels with { Color = limit.Value }
                : levels with { Whitepoint = limit.Value };
        var hideTint = Paused || Peeking || ActiveRule?.Kind == "pause";
        var desired = displays.Select(display =>
        {
            var preference = Preference(display.Key);
            return hideTint || !preference.Enabled
                ? new DisplayEffect(display.Key, false, 100, 100, 100, preference.Inverted)
                : new DisplayEffect(display.Key, true,
                    preference.ColorOverride ?? levels.Color,
                    preference.WhitepointOverride ?? levels.Whitepoint,
                    preference.SaturationOverride ?? levels.Saturation,
                    preference.Inverted);
        }).ToArray();
        if (!targetEffects.SequenceEqual(desired))
        {
            var current = Render(timestamp);
            targetEffects = desired;
            fade = transitionSeconds > 0
                ? new(timestamp, TimeSpan.FromSeconds(transitionSeconds), current, globalLevels)
                : fade is { } previous
                    ? new(timestamp, previous.Duration - clock.GetElapsedTime(previous.Timestamp, timestamp), current, previous.GlobalLevels)
                    : null;
        }
        var rendered = Render(timestamp);
        if (saturationPreview is { } drag && !hideTint && ActiveRule?.Saturation is null)
        {
            // Preview only this channel. A color or white-point fade continues underneath.
            rendered = rendered.Select(effect => effect.Enabled && Preference(effect.Key).Enabled &&
                Preference(effect.Key).SaturationOverride is null ? effect with { Saturation = drag.Value } : effect).ToArray();
        }
        if (!forceApply && outputError == null && lastApplied.SequenceEqual(rendered))
            return;
        try
        {
            output.Apply(rendered);
            lastApplied = rendered;
            forceApply = false;
            outputError = null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            outputError = error.Message;
        }
    }

    private DisplayEffect[] Render(long timestamp)
    {
        if (fade == null)
            return targetEffects;
        if (fade.Duration <= TimeSpan.Zero || clock.GetElapsedTime(fade.Timestamp, timestamp) >= fade.Duration)
        {
            fade = null;
            return targetEffects;
        }
        var time = clock.GetElapsedTime(fade.Timestamp, timestamp) / fade.Duration;
        var amount = time * time * (3 - 2 * time);
        return targetEffects.Select(target =>
        {
            var start = fade.From.FirstOrDefault(effect => effect.Key.Equals(target.Key, StringComparison.OrdinalIgnoreCase))
                ?? new(target.Key, false, 100, 100, 100, target.Inverted);
            return target with
            {
                Enabled = start.Enabled || target.Enabled,
                Color = Whole(start.Color + (target.Color - start.Color) * amount),
                Whitepoint = Whole(start.Whitepoint + (target.Whitepoint - start.Whitepoint) * amount),
                Saturation = Whole(start.Saturation + (target.Saturation - start.Saturation) * amount)
            };
        }).ToArray();
    }

    private (Levels Set, Levels Target) GetLevels()
    {
        var set = new Levels(settings.Color, settings.Whitepoint, settings.Saturation);
        if (settings.Adaptive && sample is { Elevation: not null } calculated)
        {
            var learned = settings.LearningEnabled && auto is ILearnedAutoCalculator;
            set = set with
            {
                Color = learned ? Whole(calculated.Color) : ApplyAuto(
                    AutoBaseline(calculated, settings, LearningChannel.Color), settings.ColorOffset, settings.Limits.Color),
                Whitepoint = learned ? Whole(calculated.Whitepoint) : ApplyAuto(
                    AutoBaseline(calculated, settings, LearningChannel.Whitepoint), settings.WhitepointOffset, settings.Limits.Whitepoint)
            };
        }
        var target = set with { Saturation = settings.SaturationEnabled ? set.Saturation : 100 };
        if (ActiveRule is { } rule)
        {
            target = rule.Kind switch
            {
                "hold" => new(rule.Color, rule.Whitepoint, rule.Saturation ?? target.Saturation),
                "shift" => new(Shift(target.Color, rule.Color, settings.Limits.Color),
                    Shift(target.Whitepoint, rule.Whitepoint, settings.Limits.Whitepoint),
                    Whole(target.Saturation + (rule.Saturation ?? 0))),
                _ => target
            };
        }
        return (set, target);
    }

    private bool LeaseExpired(PeekLease? lease, long timestamp) =>
        lease is { } active && clock.GetElapsedTime(active.Timestamp, timestamp) >= TimeSpan.FromSeconds(4);

    private int Shift(int baseline, int offset, BandStatus band)
    {
        if (!settings.Adaptive)
            return Whole(baseline + offset);
        if (band.Min == band.Max)
            return baseline;
        return Whole(Math.Clamp(baseline + offset, Math.Min(band.Min, baseline), Math.Max(band.Max, baseline)));
    }

    private ProductStatus SnapshotCore()
    {
        var (set, target) = GetLevels();
        var descriptor = KelvinDisplay();
        var scale = descriptor?.Kelvins;
        var knownKelvins = scale?.OfType<double>().ToArray();
        var currentRule = ActiveRule;
        var currentApp = foreground == null ? null : currentRule?.ToStatus(foreground.Name)
            ?? new AppStatus(foreground.BundleID, foreground.Name, JsonSerializer.SerializeToElement<object?>(null));
        var activeApp = Enabled && currentRule != null ? currentApp : null;
        var statusLine = StatusLine(activeApp?.Name, currentRule);
        var colorAutoIsDefault = settings.Limits.Color == Settings.FactoryLimits.Color && settings.ColorOffset == 0
            && settings.PendingColor == null && (learningStatus?.ColorAnchors ?? 0) == 0;
        var whitepointAutoIsDefault = settings.Limits.Whitepoint == Settings.FactoryLimits.Whitepoint && settings.WhitepointOffset == 0
            && settings.PendingWhitepoint == null && (learningStatus?.WhitepointAnchors ?? 0) == 0;
        return new()
        {
            On = Enabled && !Paused,
            Enabled = Enabled,
            Displays = displays.Select((display, index) =>
            {
                var preference = Preference(display.Key);
                return new DisplayStatus(display.Key, index + 1, display.Name, preference.Enabled, preference.Inverted,
                    preference.ColorOverride, preference.WhitepointOverride, preference.SaturationOverride)
                {
                    InternalPanel = display.InternalPanel,
                    Kelvins = display.Kelvins?.ToArray(),
                    KelvinSource = display.KelvinSource
                };
            }).ToArray(),
            Color = new(set.Color, target.Color),
            Whitepoint = new(set.Whitepoint, target.Whitepoint),
            ColorIsDefault = colorAutoIsDefault && (settings.Adaptive || settings.Color == 100),
            WhitepointIsDefault = whitepointAutoIsDefault && (settings.Adaptive || settings.Whitepoint == 100),
            ColorAutoSettingsAreDefault = colorAutoIsDefault,
            WhitepointAutoSettingsAreDefault = whitepointAutoIsDefault,
            Saturation = new(set.Saturation, target.Saturation),
            ColorKelvin = scale is null ? null : new(scale[set.Color], scale[target.Color]),
            Kelvins = scale?.ToArray(),
            KelvinSource = descriptor?.KelvinSource,
            KelvinDisplayKey = scale == null ? null : descriptor?.Key,
            KelvinRange = knownKelvins is { Length: > 0 } ? new(knownKelvins.Min(), knownKelvins.Max()) : null,
            SaturationEnabled = settings.SaturationEnabled,
            ActivePreset = settings.ActivePreset,
            Presets = (PresetStatus[])settings.Presets.Clone(),
            Adaptive = settings.Adaptive,
            Elevation = settings.Adaptive ? sample?.Elevation : null,
            StatusLine = statusLine,
            Limits = settings.Limits,
            Appearance = system?.Appearance ?? settings.Appearance,
            Login = system?.Login ?? login ?? new(settings.Login, false),
            Version = version,
            Fading = fade is not null,
            PausedUntil = Paused ? settings.PausedUntil : null,
            PauseMinutes = settings.PauseMinutes,
            Peeking = Peeking,
            EffectiveLocation = effectiveLocation,
            LocationSource = settings.Latitude.HasValue ? "manual" :
                settings.DeviceLocationEnabled && settings.LastLatitude.HasValue ? "auto" : "timeZone",
            DeviceLocationEnabled = settings.DeviceLocationEnabled,
            Latitude = settings.Latitude,
            Longitude = settings.Longitude,
            Bedtime = settings.Bedtime,
            EffectiveBedtime = settings.Adaptive ? sample?.EffectiveBedtime : null,
            Wake = settings.Wake,
            Learning = LearningStatus(),
            ActiveApp = activeApp,
            CurrentApp = currentApp,
            ForegroundAppId = foreground?.BundleID,
            ForegroundProcessId = foreground?.ProcessId,
            AppRules = settings.Rules.Select(rule => rule.ToStatus(
                currentRule == rule ? foreground?.Name : null)).ToArray(),
            Capabilities = output.Capabilities,
            OutputError = outputError,
            SettingsError = settingsError,
            CanUpdate = system?.CanUpdate ?? false,
            NextSunrise = sunrise > Now ? sunrise : null,
            NextSunset = settings.Adaptive && sunset > Now ? sunset : null,
            SolarTimeline = SolarTimelineStatus()
        };
    }

    private DisplayDescriptor? KelvinDisplay() =>
        displays.FirstOrDefault(display => Preference(display.Key).Enabled) ?? displays.FirstOrDefault();

    private double KelvinPercent(double kelvin)
    {
        var scale = KelvinDisplay()?.Kelvins;
        if (scale == null || !double.IsFinite(kelvin))
            throw Invalid("Color temperature in kelvin is unavailable for this display.");
        var known = scale.OfType<double>().ToArray();
        if (known.Length == 0 || kelvin < known.Min() - 5 || kelvin > known.Max() + 5)
            throw Invalid("Color temperature is outside this display’s kelvin range.");
        var target = Math.Clamp(kelvin, known.Min(), known.Max());
        for (var index = 0; index < scale.Count - 1; index++)
        {
            if (scale[index] is double lower && scale[index + 1] is double upper
                && target >= Math.Min(lower, upper) && target <= Math.Max(lower, upper))
                return index + (upper != lower ? (target - lower) / (upper - lower) : 0);
        }
        for (var index = scale.Count - 1; index >= 0; index--)
        {
            if (scale[index] == target)
                return index;
        }
        throw Invalid("This color temperature falls between uncalibrated points on the display.");
    }

    internal static int Whole(double percent) => (int)Math.Round(Math.Clamp(percent, 0, 100), MidpointRounding.AwayFromZero);
    private static double Banded(double value, BandStatus band) => Math.Clamp(value, band.Min, band.Max);
    private static int ApplyAuto(double baseline, double offset, BandStatus band) => Whole(Banded(baseline + offset, band));
    internal static bool ValidIdentity(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= 1024 && !value.Any(char.IsControl);
    private static bool ValidLocation(double? latitude, double? longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;
}
