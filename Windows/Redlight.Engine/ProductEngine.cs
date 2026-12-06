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
    private (ForegroundApp? Foreground, StoredRule[]? Rules, StoredRule? Rule) ruleLookup;
    private PeekLease? peek;
    private PeekLease? shortcutPeek;
    private LimitPreview? limitPreview;
    private SaturationPreview? saturationPreview;
    private LoginStatus? login;
    private string? outputError;
    private string? settingsError;
    private Settings? pendingSettings;
    private long pendingSettingsSince;
    private long settingsChangedAt;
    private long? lastSettingsFailure;
    private static readonly TimeSpan SettingsDebounce = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan SettingsMaximumDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SettingsRetryDelay = TimeSpan.FromSeconds(1);
    private bool disposed;
    private DateTimeOffset? sunrise;
    private GeoCoordinate? effectiveLocation;
    private DateTimeOffset nextSunriseRefresh;
    private DateTimeOffset nextAutoRefresh;
    private AutoSample? sample;
    private string? autoError;
    private readonly string? automationUnavailable;
    private DisplayEffect[] lastApplied = [];
    private bool forceApply;
    private DisplayEffect[] targetEffects = [];
    private readonly Fade?[] fades = new Fade?[4];
    private bool Fading => Array.Exists(fades, static fade => fade is not null);
    private int outputFailures;
    private long outputFailedAt;
    private TimeSpan OutputRetryDelay => TimeSpan.FromMilliseconds(100 << Math.Min(outputFailures - 1, 5));
    private bool quitting;
    private (Levels Levels, bool Hidden, DisplayDescriptor[] Displays,
        Dictionary<string, DisplayPreference> Preferences, bool SaturationSupported)? effectInputs;
    private static readonly DisplayPreference DefaultPreference = new();

    private static readonly TimeSpan LimitPreviewDuration = TimeSpan.FromSeconds(2);
    private sealed record LimitPreview(long Timestamp, LearningChannel Channel, int Value);
    private sealed record SaturationPreview(long Timestamp, int Value);
    private sealed record PeekLease(long Timestamp, bool WasPaused);
    private sealed record Fade(long Timestamp, TimeSpan Duration, DisplayEffect[] From, bool GlobalLevels);
    [Flags]
    private enum LevelChannels { None = 0, Color = 1, Whitepoint = 2, Saturation = 4, All = 7 }

    private readonly record struct Levels(double Color, double Whitepoint, double Saturation);

    public ProductEngine(string settingsDirectory, IDisplayOutput output, IAutoCalculator? auto = null,
        TimeProvider? clock = null, ISystemSettings? system = null, string version = "2.0.0", string? automationUnavailable = null)
    {
        this.output = output;
        this.auto = auto;
        this.clock = clock ?? TimeProvider.System;
        this.system = system;
        this.version = version;
        this.automationUnavailable = automationUnavailable;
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
                .Select(display => display with { Kelvins = display.Kelvins is { Count: 101 } ? Array.AsReadOnly(display.Kelvins.ToArray()) : null })
                .ToArray();
            displays = next;
            forceApply = true;
            outputFailures = 0;
            RefreshCore(.7);
        }
    }

    public void ReapplyOutput()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            forceApply = true;
            outputFailures = 0;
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
            var wasPauseRule = ActiveRule?.Kind == "pause";
            foreground = app;
            InvalidateAuto();
            RefreshCore(wasPauseRule != (ActiveRule?.Kind == "pause") ? .7 : .4);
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

    public void SetAutomaticLocation(double? latitude, double? longitude, int? acquiredOffset = null, DateTimeOffset? acquiredAt = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var zone = AutoZone();
            var now = Now;
            ObserveAutoZone(zone, now);
            var offset = zone.StandardOffsetSeconds;
            if (!settings.DeviceLocationEnabled || settings.Latitude.HasValue || !ValidLocation(latitude, longitude)
                || acquiredOffset.HasValue && acquiredOffset != offset
                || acquiredAt is { } timestamp && !IsCurrentDeviceFix(timestamp, now))
                return;
            if (settings.LastLocationOffsetSeconds == offset && settings.LastLatitude == latitude && settings.LastLongitude == longitude)
            {
                RecordDeviceFix(acquiredAt ?? now, now);
                return;
            }
            if (!TryCommitSettings(settings with { LastLatitude = latitude, LastLongitude = longitude, LastLocationOffsetSeconds = offset }))
                return;
            RecordDeviceFix(acquiredAt ?? now, now);
            InvalidateAuto(resetSunrise: true);
            RefreshCore(2, globalLevels: true);
        }
    }

    public void BeginQuit()
    {
        lock (gate)
        {
            if (disposed || quitting)
                return;
            quitting = true;
            outputFailures = 0;
            RefreshCore(.7);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            FlushSettings();
            disposed = true;
            output.Dispose();
        }
    }

    private DateTimeOffset Now => clock.GetUtcNow();
    private bool Enabled => displays.Any(display => Preference(display.Key).Enabled);
    private bool Peeking => peek != null || shortcutPeek != null;
    private bool Paused => settings.PausedUntil > Now;
    private bool SupportsSaturation => output.Capabilities is { Saturation: true } or { DesktopWideColorTransform: true };
    private StoredRule? ActiveRule
    {
        get
        {
            if (ruleLookup.Foreground != foreground || ruleLookup.Rules != settings.Rules)
                ruleLookup = (foreground, settings.Rules, ResolveForegroundRule());
            return ruleLookup.Rule;
        }
    }

    private StoredRule? ResolveForegroundRule()
    {
        if (foreground is null)
            return null;
        var executable = foreground.ExecutablePath ?? foreground.BundleID;
        return FindRule(foreground.BundleID) ?? FindRule(executable)
            ?? FindVersionedRule(executable) ?? FindRule(ExecutableName(executable));
    }

    private StoredRule? FindVersionedRule(string executable)
    {
        var stable = ApplicationIdentity.StablePath(executable);
        if (stable == executable)
            return null;
        return FindRule(stable) ?? Array.Find(settings.Rules, rule =>
            ApplicationIdentity.StablePath(rule.BundleID).Equals(stable, StringComparison.OrdinalIgnoreCase));
    }

    private StoredRule? FindRule(string id)
    {
        foreach (var rule in settings.Rules)
        {
            if (rule.BundleID.Equals(id, StringComparison.OrdinalIgnoreCase))
                return rule;
        }
        return null;
    }

    private static string ExecutableName(string id) => id[(Math.Max(id.LastIndexOf('\\'), id.LastIndexOf('/')) + 1)..];

    private DisplayPreference Preference(string key) => settings.Displays.GetValueOrDefault(key) ?? DefaultPreference;

    private Dictionary<string, DisplayPreference> CopyDisplays() => new(settings.Displays, StringComparer.OrdinalIgnoreCase);

    public void FlushSettings()
    {
        lock (gate)
        {
            if (!disposed)
                FlushPendingSettings(includeLearning: true);
        }
    }

    private bool TryCommitSettings(Settings candidate)
    {
        if (candidate == settings)
            return true;
        if (store.WriteBlockReason is not null)
            return false;

        var timestamp = clock.GetTimestamp();
        if (pendingSettings is null)
            pendingSettingsSince = timestamp;
        settingsChangedAt = timestamp;
        pendingSettings = settings = candidate;
        return true;
    }

    private TimeSpan? SettingsRefreshDelay(long timestamp)
    {
        if (pendingSettings is null)
            return null;
        if (lastSettingsFailure is { } failedAt)
            return SettingsRetryDelay - clock.GetElapsedTime(failedAt, timestamp);

        var trailing = SettingsDebounce - clock.GetElapsedTime(settingsChangedAt, timestamp);
        var maximum = SettingsMaximumDelay - clock.GetElapsedTime(pendingSettingsSince, timestamp);
        return trailing < maximum ? trailing : maximum;
    }

    private bool FlushPendingSettings(bool includeLearning = false)
    {
        var candidate = includeLearning && (learnedStateDirty || pendingSettings is not null) ? settings : pendingSettings;
        if (candidate is null || store.WriteBlockReason is not null)
            return candidate is null;
        try
        {
            store.Save(candidate);
            pendingSettings = null;
            lastSettingsFailure = null;
            settingsError = null;
            if (candidate == settings)
                learnedStateDirty = false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            lastSettingsFailure = clock.GetTimestamp();
            settingsError = "Redlight could not save the settings. " + error.Message;
            return false;
        }
    }

    private void RefreshCore(double transitionSeconds = 0, bool globalLevels = false, LevelChannels immediate = LevelChannels.None, bool snapChanges = false)
    {
        var timestamp = clock.GetTimestamp();
        if (SettingsRefreshDelay(timestamp) is { } saveIn && saveIn <= TimeSpan.Zero)
            FlushPendingSettings();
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
                TryCommitSettings(settings with { PausedUntil = null });
                transitionSeconds = Math.Max(transitionSeconds, .7);
            }
            else if (!settings.PauseUsesDeadline && deadline - now > TimeSpan.FromMinutes(settings.PauseMinutes))
            {
                TryCommitSettings(settings with { PausedUntil = now.AddMinutes(settings.PauseMinutes) });
            }
        }

        var wasRising = sample?.Rising;
        RefreshAuto(now);
        if (!quitting && settings.Adaptive &&
            (animateLearningDay || wasRising is bool rising && sample?.Rising is bool newRising && rising != newRising))
        {
            transitionSeconds = Math.Max(transitionSeconds, 2);
            globalLevels = true;
        }
        var activeRule = ActiveRule;
        var saturationSupported = SupportsSaturation;
        var (_, levels) = GetLevels(activeRule, saturationSupported);
        if (limitPreview is { } limit)
            levels = limit.Channel == LearningChannel.Color
                ? levels with { Color = limit.Value }
                : levels with { Whitepoint = limit.Value };
        var hideTint = quitting || Paused || Peeking || activeRule?.Kind == "pause";
        if (hideTint && !quitting)
            immediate = LevelChannels.None;
        if (!saturationSupported)
            immediate |= LevelChannels.Saturation;
        for (var channel = 0; channel < fades.Length; channel++)
        {
            if ((immediate & (LevelChannels)(1 << channel)) != 0)
                fades[channel] = null;
        }
        var inputs = (levels, hideTint, displays, settings.Displays, saturationSupported);
        if (effectInputs != inputs)
        {
            effectInputs = inputs;
            var desired = new DisplayEffect[displays.Length];
            for (var index = 0; index < displays.Length; index++)
            {
                var key = displays[index].Key;
                var preference = Preference(key);
                desired[index] = hideTint || !preference.Enabled
                    ? new(key, false, 100, 100, 100, !quitting && preference.Inverted)
                    : new(key, true, preference.ColorOverride ?? levels.Color,
                        preference.WhitepointOverride ?? levels.Whitepoint,
                        saturationSupported ? preference.SaturationOverride ?? levels.Saturation : 100, preference.Inverted);
            }
            if (!targetEffects.SequenceEqual(desired))
            {
                var current = AlignEffects(lastApplied, desired);
                var previousTarget = AlignEffects(targetEffects, desired);
                var inventoryChanged = !targetEffects.Select(effect => effect.Key)
                    .SequenceEqual(desired.Select(effect => effect.Key), StringComparer.OrdinalIgnoreCase);
                for (var channel = 0; channel < fades.Length; channel++)
                {
                    if (!inventoryChanged && desired.Select(effect => Level(effect, channel))
                        .SequenceEqual(previousTarget.Select(effect => Level(effect, channel))))
                        continue;
                    if ((snapChanges && transitionSeconds == 0) ||
                        (immediate & (LevelChannels)(1 << channel)) != 0 ||
                        desired.Select(effect => Level(effect, channel))
                            .SequenceEqual(current.Select(effect => Level(effect, channel))))
                    {
                        fades[channel] = null;
                        continue;
                    }
                    var duration = transitionSeconds > 0 ? TimeSpan.FromSeconds(transitionSeconds) :
                        fades[channel] is { } previous
                            ? previous.Duration - clock.GetElapsedTime(previous.Timestamp, timestamp) : TimeSpan.Zero;
                    fades[channel] = duration > TimeSpan.Zero
                        ? new(timestamp, duration, current, transitionSeconds > 0 ? globalLevels : fades[channel]!.GlobalLevels)
                        : null;
                }
                targetEffects = desired;
            }
        }
        var rendered = Render(timestamp);
        if (saturationSupported && saturationPreview is { } drag && !hideTint && activeRule?.Saturation is null)
        {
            // Preview only this channel. A color or white-point fade continues underneath.
            var previewed = new DisplayEffect[rendered.Length];
            for (var index = 0; index < previewed.Length; index++)
            {
                var effect = rendered[index];
                var preference = Preference(effect.Key);
                previewed[index] = effect.Enabled && preference.Enabled && preference.SaturationOverride is null
                    ? effect with { Saturation = drag.Value } : effect;
            }
            rendered = previewed;
        }
        if (outputFailures > 0 && clock.GetElapsedTime(outputFailedAt, timestamp) < OutputRetryDelay)
            return;
        if (!forceApply && outputError == null && lastApplied.SequenceEqual(rendered))
            return;
        try
        {
            output.Apply(rendered);
            lastApplied = rendered;
            forceApply = false;
            outputError = null;
            outputFailures = 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            outputError = error.Message;
            outputFailedAt = clock.GetTimestamp();
            outputFailures = Math.Min(outputFailures + 1, 6);
        }
    }

    private DisplayEffect[] Render(long timestamp)
    {
        Span<double> progress = stackalloc double[fades.Length];
        for (var channel = 0; channel < fades.Length; channel++)
        {
            if (fades[channel] is not { } transition)
                continue;
            var elapsed = clock.GetElapsedTime(transition.Timestamp, timestamp);
            if (elapsed >= transition.Duration)
                fades[channel] = null;
            else
            {
                var time = elapsed / transition.Duration;
                progress[channel] = 1 - time * time * (3 - 2 * time);
            }
        }
        if (!Fading)
            return targetEffects;
        var rendered = new DisplayEffect[targetEffects.Length];
        for (var index = 0; index < rendered.Length; index++)
        {
            var target = targetEffects[index];
            rendered[index] = target with
            {
                Enabled = target.Enabled || fades[0]?.From[index].Enabled == true
                    || fades[1]?.From[index].Enabled == true || fades[2]?.From[index].Enabled == true
                    || fades[3]?.From[index].Enabled == true,
                Color = Interpolate(fades[0], index, 0, target.Color, progress[0]),
                Whitepoint = Interpolate(fades[1], index, 1, target.Whitepoint, progress[1]),
                Saturation = Interpolate(fades[2], index, 2, target.Saturation, progress[2])
            };
        }
        return rendered;
    }

    private static double Interpolate(Fade? fade, int index, int channel, double target, double remaining) =>
        fade is null ? target : target + (Level(fade.From[index], channel) - target) * remaining;

    private static double Level(DisplayEffect effect, int channel) => channel switch
    {
        0 => effect.Color,
        1 => effect.Whitepoint,
        2 => effect.Saturation,
        _ => effect.Enabled ? 1 : 0
    };

    private static DisplayEffect[] AlignEffects(DisplayEffect[] current, DisplayEffect[] desired)
    {
        var aligned = new DisplayEffect[desired.Length];
        for (var index = 0; index < desired.Length; index++)
        {
            var target = desired[index];
            aligned[index] = current.FirstOrDefault(effect => effect.Key.Equals(target.Key, StringComparison.OrdinalIgnoreCase))
                ?? new(target.Key, false, 100, 100, 100, target.Inverted);
        }
        return aligned;
    }

    private (Levels Set, Levels Target) GetLevels() => GetLevels(ActiveRule);

    private (Levels Set, Levels Target) GetLevels(StoredRule? activeRule, bool? supportsSaturation = null)
    {
        var set = new Levels(settings.Color, settings.Whitepoint, settings.Saturation);
        if (settings.Adaptive && sample is { Elevation: not null } calculated)
        {
            var learned = settings.LearningEnabled && LearningAvailable;
            set = set with
            {
                Color = learned ? Math.Clamp(calculated.Color, 0, 100) : ApplyAutoContinuous(
                    AutoBaseline(calculated, settings, LearningChannel.Color), settings.ColorOffset, settings.Limits.Color),
                Whitepoint = learned ? Math.Clamp(calculated.Whitepoint, 0, 100) : ApplyAutoContinuous(
                    AutoBaseline(calculated, settings, LearningChannel.Whitepoint), settings.WhitepointOffset, settings.Limits.Whitepoint)
            };
        }
        var saturationSupported = supportsSaturation ?? SupportsSaturation;
        var target = set with { Saturation = saturationSupported && settings.SaturationEnabled ? set.Saturation : 100 };
        if (activeRule is { } rule)
        {
            target = rule.Kind switch
            {
                "hold" => new(rule.Color, rule.Whitepoint, (saturationSupported ? rule.Saturation : null) ?? target.Saturation),
                "shift" => new(Shift(target.Color, rule.Color, settings.Limits.Color),
                    Shift(target.Whitepoint, rule.Whitepoint, settings.Limits.Whitepoint),
                    Math.Clamp(target.Saturation + (saturationSupported ? rule.Saturation ?? 0 : 0), 0, 100)),
                // Full color keeps the tint and leaves out the saturation pass.
                "colored" => target with { Saturation = 100 },
                _ => target
            };
        }
        return (set, target);
    }

    private bool LeaseExpired(PeekLease? lease, long timestamp) =>
        lease is { } active && clock.GetElapsedTime(active.Timestamp, timestamp) >= TimeSpan.FromSeconds(4);

    private double Shift(double baseline, double offset, BandStatus band)
    {
        if (!settings.Adaptive)
            return Math.Clamp(baseline + offset, 0, 100);
        if (band.Min == band.Max)
            return baseline;
        return Math.Clamp(baseline + offset, Math.Min(band.Min, baseline), Math.Max(band.Max, baseline));
    }

    private ProductStatus SnapshotCore()
    {
        var appStatus = SnapshotApps();
        var (set, target) = GetLevels(appStatus.Rule);
        var displayStatus = SnapshotDisplays();
        var descriptor = displayStatus.KelvinDisplay;
        var scale = descriptor?.Kelvins;
        var enabled = displayStatus.Enabled;
        var now = Now;
        var paused = settings.PausedUntil > now;
        var activeApp = enabled && appStatus.Rule != null ? appStatus.Current : null;
        var statusLine = StatusLine(activeApp?.Name, appStatus.Rule);
        var colorAutoIsDefault = settings.Limits.Color == Settings.FactoryLimits.Color && settings.ColorOffset == 0
            && settings.PendingColor == null && (learningStatus?.ColorAnchors ?? 0) == 0;
        var whitepointAutoIsDefault = settings.Limits.Whitepoint == Settings.FactoryLimits.Whitepoint && settings.WhitepointOffset == 0
            && settings.PendingWhitepoint == null && (learningStatus?.WhitepointAnchors ?? 0) == 0;
        return new()
        {
            On = enabled && !paused && !quitting,
            Enabled = enabled,
            Displays = displayStatus.Displays,
            Color = new(Whole(set.Color), Whole(target.Color)),
            Whitepoint = new(Whole(set.Whitepoint), Whole(target.Whitepoint)),
            ColorIsDefault = colorAutoIsDefault && (settings.Adaptive || settings.Color == 100),
            WhitepointIsDefault = whitepointAutoIsDefault && (settings.Adaptive || settings.Whitepoint == 100),
            ColorAutoSettingsAreDefault = colorAutoIsDefault,
            WhitepointAutoSettingsAreDefault = whitepointAutoIsDefault,
            Saturation = new(Whole(set.Saturation), Whole(target.Saturation)),
            ColorKelvin = scale is null ? null : new(scale[Whole(set.Color)], scale[Whole(target.Color)]),
            Kelvins = scale,
            KelvinSource = descriptor?.KelvinSource,
            KelvinDisplayKey = scale == null ? null : descriptor?.Key,
            KelvinRange = displayStatus.KelvinRange,
            SaturationEnabled = settings.SaturationEnabled,
            ActivePreset = settings.ActivePreset,
            Presets = SnapshotPresets(),
            Adaptive = settings.Adaptive,
            Elevation = settings.Adaptive ? sample?.Elevation : manualElevation,
            AutoError = automationUnavailable ?? (learningStateUnavailable
                ? "The saved learning model cannot be read by this version of Redlight." : autoError),
            StatusLine = statusLine,
            Limits = settings.Limits,
            Appearance = system?.Appearance ?? settings.Appearance,
            Login = system?.Login ?? login ?? new(settings.Login, false),
            Version = version,
            Fading = Fading,
            PausedUntil = paused ? settings.PausedUntil : null,
            PauseMinutes = settings.PauseMinutes,
            Peeking = Peeking,
            EffectiveLocation = effectiveLocation,
            LocationSource = settings.Latitude.HasValue ? "manual" :
                HasDeviceFix(settings) ? "auto" : "timeZone",
            DeviceLocationEnabled = settings.DeviceLocationEnabled,
            LocationRevision = locationRevision,
            DeviceLocationCached = !settings.Latitude.HasValue && HasDeviceFix(settings)
                && (deviceFixTime is not { } fix || fix.AgeAtReceipt + clock.GetElapsedTime(fix.ReceivedAt) >= DeviceLocationFreshness),
            Latitude = settings.Latitude,
            Longitude = settings.Longitude,
            Bedtime = settings.Bedtime,
            EffectiveBedtime = settings.Adaptive ? sample?.EffectiveBedtime : null,
            Wake = settings.Wake,
            EffectiveWake = settings.Adaptive ? sample?.EffectiveWake : null,
            Learning = LearningStatus(),
            ActiveApp = activeApp,
            CurrentApp = appStatus.Current,
            ForegroundAppId = foreground?.BundleID,
            ForegroundProcessId = foreground?.ProcessId,
            AppRules = appStatus.Rules,
            AppRulesTruncated = appStatus.Truncated ? true : null,
            Capabilities = output.Capabilities,
            OutputError = outputError,
            SettingsError = settingsError,
            CanUpdate = system?.CanUpdate ?? false,
            NextSunrise = sunrise > now ? sunrise : null,
            NextSunset = settings.Adaptive && sunset > now ? sunset : null,
            SolarTimeline = SolarTimelineStatus(now)
        };
    }

    private double KelvinPercent(double kelvin)
    {
        var displayStatus = SnapshotDisplays();
        var scale = displayStatus.KelvinDisplay?.Kelvins;
        if (scale == null || !double.IsFinite(kelvin))
            throw Invalid("Color temperature in kelvin is unavailable for this display.");
        if (displayStatus.KelvinRange is not { } range || kelvin < range.Min - 5 || kelvin > range.Max + 5)
            throw Invalid("Color temperature is outside this display’s kelvin range.");
        var target = Math.Clamp(kelvin, range.Min, range.Max);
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
    private static int ApplyAuto(double baseline, double offset, BandStatus band) => Whole(ApplyAutoContinuous(baseline, offset, band));
    private static double ApplyAutoContinuous(double baseline, double offset, BandStatus band) => Banded(baseline + offset, band);
    internal static bool ValidIdentity(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= 1024 && !value.Any(char.IsControl);
    private static bool ValidLocation(double? latitude, double? longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;
}
