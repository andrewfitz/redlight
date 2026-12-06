using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

namespace Redlight.Engine;

public sealed partial class ProductEngine
{
    public CommandReply Execute(JsonElement request)
    {
        lock (gate)
        {
            if (disposed)
                return new(false, Error: new("unreachable", "Redlight is quitting."));
            RefreshCore();
            var formerSettings = settings;
            var formerlyPeeking = Peeking;
            var formerPeek = peek;
            var formerShortcutPeek = shortcutPeek;
            var wasPreviewing = limitPreview is not null;
            try
            {
                var (command, args) = ParseRequest(request);
                if (command is "status" or "displayList" or "appsList")
                    return new(true, SnapshotCore());
                if (command == "saturationPreview")
                {
                    if (args.Value.ValueKind == JsonValueKind.Null)
                        saturationPreview = null;
                    else if (!settings.SaturationEnabled && SupportsSaturation)
                        saturationPreview = new(clock.GetTimestamp(), Whole(Percent(args.Value)));
                    RefreshCore();
                    return new(true);
                }
                if (command == "limitPreview")
                {
                    var previousPreview = limitPreview?.Channel;
                    if (args.Value.ValueKind is JsonValueKind.Null)
                    {
                        if (limitPreview is null)
                            return new(true);
                        limitPreview = null;
                    }
                    else
                    {
                        var channel = Channel(args.Get("channel"));
                        var value = Whole(Number(args.Value));
                        if (!settings.Adaptive)
                            return new(true);
                        limitPreview = new(clock.GetTimestamp(), channel, value);
                    }
                    RefreshCore(immediate: ChannelMask(limitPreview?.Channel ?? previousPreview));
                    return new(true);
                }
                var previewChannel = limitPreview?.Channel;
                limitPreview = null;
                var wasPauseRule = ActiveRule?.Kind == "pause";
                plannedSample = null;
                plannedLearning = null;
                bool deviceLocation = command == "location" && TextOrNull(args.Value) == "device";
                var receivedAt = deviceLocation ? Now : default;
                var acquiredAt = deviceLocation ? DeviceLocationAcquisition(args, receivedAt) : default;
                var (candidate, transition) = Plan(command, args);
                if (!TryCommitSettings(candidate))
                {
                    peek = formerPeek;
                    shortcutPeek = formerShortcutPeek;
                    if (wasPreviewing && limitPreview is null)
                        RefreshCore();
                    return new(false, SnapshotCore(), new("system", settingsError!));
                }
                if (saturationPreview is { } drag)
                    saturationPreview = command == "saturation" ? drag with { Value = candidate.Saturation } : null;
                if (plannedSample is { } learnedSample)
                    sample = learnedSample;
                if (plannedLearning is { } learnedStatus)
                    learningStatus = learnedStatus;
                var settingsChanged = candidate != formerSettings;
                var levelNudge = command is "color" or "colorKelvin" or "whitepoint" or "step" or "shortcutStep";
                if (command == "location")
                    locationRevision = Guid.NewGuid();
                if (command == "location" && settingsChanged)
                    InvalidateAuto(resetSunrise: true);
                else if (candidate.Adaptive && (settingsChanged || Peeking != formerlyPeeking)
                    && !(levelNudge && plannedSample is not null))
                    InvalidateAuto();
                if (settingsChanged && command is "bedtime" or "wake" or "savePreset" or "limits" or "limitsKelvin")
                    nextTimelineRefresh = default;
                else if (predictedTimeline != null && (candidate.LearnedState != formerSettings.LearnedState
                    || candidate.LearningEnabled != formerSettings.LearningEnabled || candidate.ColorOffset != formerSettings.ColorOffset
                    || candidate.WhitepointOffset != formerSettings.WhitepointOffset))
                    nextTimelineRefresh = levelNudge && args.Get("slider").ValueKind == JsonValueKind.True ? Now.AddMilliseconds(350) : default;
                var immediate = command switch
                {
                    "color" or "colorKelvin" or "limitsKelvin" => LevelChannels.Color,
                    "whitepoint" => LevelChannels.Whitepoint,
                    "step" or "shortcutStep" or "limits" => ChannelMask(Channel(args.Get("channel", "_0"))),
                    "reset" => ChannelMask(Channel(args.Get("channel", "value", "_0"))),
                    "saturation" or "saturationStep" or "saturationEnabled" => LevelChannels.Saturation,
                    "displayOverride" => AdjustmentChannel(args.Get("channel").GetString()),
                    "adaptive" when formerSettings.Adaptive && !candidate.Adaptive && transition == 0 => LevelChannels.All,
                    "appsAdjust" when settingsChanged => AdjustmentChannel(args.Get("channel").GetString()),
                    _ => LevelChannels.None
                };
                if (wasPauseRule != (ActiveRule?.Kind == "pause"))
                {
                    transition = .7;
                    immediate = LevelChannels.None;
                }
                bool globalLevels = command is "adaptive" or "location" or "wake" or "bedtime" or "learn" or "preset";
                if (deviceLocation)
                    RecordDeviceFix(acquiredAt, receivedAt);
                RefreshCore(transition, globalLevels, immediate | ChannelMask(previewChannel),
                    snapChanges: command is "appsSet" or "apps" or "appsRemove" or "appsClear");
                var omitStatus = command is "color" or "colorKelvin" or "whitepoint" or "saturation" or "appsAdjust"
                    && args.Get("includeStatus").ValueKind == JsonValueKind.False;
                return new(true, omitStatus ? null : SnapshotCore());
            }
            catch (CommandFailure error)
            {
                peek = formerPeek;
                shortcutPeek = formerShortcutPeek;
                if (wasPreviewing && limitPreview is null)
                    RefreshCore();
                return new(false, SnapshotCore(), new(error.Code, error.Message));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException
                or IOException or UnauthorizedAccessException or Win32Exception)
            {
                peek = formerPeek;
                shortcutPeek = formerShortcutPeek;
                if (wasPreviewing && limitPreview is null)
                    RefreshCore();
                return new(false, SnapshotCore(), new("system", error.Message));
            }
        }
    }

    private void RequireSaturation()
    {
        if (!SupportsSaturation)
            throw SystemFailure("Saturation is unavailable in the current output mode.");
    }

    private static LevelChannels AdjustmentChannel(string? channel) => channel switch
    {
        "color" => LevelChannels.Color,
        "whitepoint" => LevelChannels.Whitepoint,
        "saturation" => LevelChannels.Saturation,
        _ => LevelChannels.None
    };

    private static LevelChannels ChannelMask(LearningChannel? channel) => channel switch
    {
        LearningChannel.Color => LevelChannels.Color,
        LearningChannel.Whitepoint => LevelChannels.Whitepoint,
        _ => LevelChannels.None
    };

    private (Settings Candidate, double FadeSeconds) Plan(string command, Arguments args)
    {
        var (set, _) = GetLevels();
        var current = settings;
        switch (command)
        {
            case "status":
            case "displayList":
            case "appsList":
            case "quit":
                return (current, 0);
            case "master":
                return (PlanMaster(Switch(args.Value, Enabled && !Paused)), .7);
            case "display":
            case "invert":
            case "displayOverride":
                return (PlanDisplays(command, args), command == "display" ? .7 : 0);
            case "color":
                return (Nudge(current, LearningChannel.Color, Percent(args.Value), args.Bool("slider", false)), 0);
            case "colorKelvin":
                return (Nudge(current, LearningChannel.Color, KelvinPercent(Number(args.Value)), args.Bool("slider", false)), 0);
            case "whitepoint":
                return (Nudge(current, LearningChannel.Whitepoint, Percent(args.Value), args.Bool("slider", false)), 0);
            case "step":
            case "shortcutStep":
            {
                var channel = Channel(args.Get("channel", "_0"));
                var delta = Delta(args.Get("value", "delta", "_1"));
                if (delta == 0)
                    return (current, 0);
                if (command == "shortcutStep" && ActiveRule is { Kind: "hold" or "shift" } rule)
                    return (StepRule(rule, channel, delta), 0);
                return (Nudge(current, channel, Whole((channel == LearningChannel.Color ? set.Color : set.Whitepoint) + delta), false), 0);
            }
            case "saturation":
                RequireSaturation();
                return (current with { Saturation = Whole(Percent(args.Value)) }, 0);
            case "saturationStep":
                RequireSaturation();
                return (current with { Saturation = Whole(set.Saturation + Delta(args.Value)) }, 0);
            case "saturationEnabled":
                RequireSaturation();
                return (current with { SaturationEnabled = Switch(args.Value, current.SaturationEnabled) }, 0);
            case "pause":
            {
                var pause = Switch(args.Value, Paused);
                return (pause ? Paused ? current : StartPause(30) : current with { PausedUntil = null }, .7);
            }
            case "pauseFor":
            {
                var length = args.Get("value", "minutes", "duration", "_0");
                if (length.ValueKind == JsonValueKind.String && length.GetString() is "sunrise" or "untilSunrise"
                    || length.ValueKind == JsonValueKind.Object && length.TryGetProperty("untilSunrise", out _))
                    return (PauseUntilSunrise(), .7);
                if (length.ValueKind == JsonValueKind.Object && length.TryGetProperty("minutes", out var payload))
                    length = new Arguments(payload).Value;
                var minutes = Number(length);
                if (minutes < 1 || minutes > 1440 || minutes != Math.Truncate(minutes))
                    throw Invalid("A pause must be a whole number of minutes from 1 to 1440.");
                return (StartPause((int)minutes), .7);
            }
            case "peek":
            {
                var source = TextOrNull(args.Get("source"));
                if (source is not (null or "command" or "shortcut"))
                    throw Invalid("Peek source must be command or shortcut.");
                return (PlanPeek(String(args.Value), source == "shortcut"), .15);
            }
            case "adaptive":
            {
                var enabled = Switch(args.Value, current.Adaptive);
                if (enabled == current.Adaptive)
                    return (current, 0);
                bool freeze = !enabled && Array.Exists(fades, static fade => fade is { GlobalLevels: true }) && !Paused && !Peeking && ActiveRule is null;
                if (freeze)
                {
                    // Freeze the displayed Auto frame. Per-display overrides are independent
                    // of the global sliders, so sample only channels displaying global output.
                    var visible = lastApplied.Where(effect => Preference(effect.Key).Enabled).ToArray();
                    var color = visible.FirstOrDefault(effect => Preference(effect.Key).ColorOverride == null);
                    var whitepoint = visible.FirstOrDefault(effect => Preference(effect.Key).WhitepointOverride == null);
                    set = set with { Color = color?.Color ?? set.Color, Whitepoint = whitepoint?.Whitepoint ?? set.Whitepoint };
                }
                return (current with
                {
                    Adaptive = enabled,
                    ActivePreset = enabled ? null : current.ActivePreset,
                    Color = Whole(set.Color),
                    Whitepoint = Whole(set.Whitepoint)
                }, freeze ? 0 : 2);
            }
            case "limits":
            case "limitsKelvin":
            {
                var channel = command == "limitsKelvin" ? LearningChannel.Color : Channel(args.Get("channel", "_0"));
                var min = args.Get("min");
                var max = args.Get("max");
                var band = command == "limitsKelvin"
                    ? NormalizeKelvinBand(KelvinPercent(Number(min)), KelvinPercent(Number(max)))
                    : new BandStatus(Percent(min), Percent(max));
                if (band.Min > band.Max)
                    throw Invalid("Limits require a minimum at or below the maximum.");
                var next = ChangeBand(current, channel, band);
                if (current.LearningEnabled && current.LearnedState != null && LearningAvailable)
                {
                    var upper = args.Get("upper");
                    next = PlanLearned(next, LearningActionKind.SetLimits, channel,
                        upperLimit: upper.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : Boolean(upper));
                }
                return (next, 0);
            }
            case "reset":
                return (ResetChannel(current, Channel(args.Get("channel", "value", "_0"))), 0);
            case "preset":
            case "savePreset":
            {
                var id = String(args.Value).ToLowerInvariant();
                if (id == "late")
                    id = "deep-red";
                var index = Array.FindIndex(current.Presets, preset => preset.Id == id);
                if (index < 0)
                    throw Invalid("Choose Day, Warm, Sunset, Night, or Late.");
                if (command == "savePreset")
                {
                    var updated = current.Presets[index] with { Color = Whole(set.Color), Whitepoint = Whole(set.Whitepoint) };
                    var presets = current.Presets;
                    if (updated != presets[index])
                    {
                        presets = (PresetStatus[])presets.Clone();
                        presets[index] = updated;
                    }
                    var next = current with { Presets = presets, ActivePreset = current.Adaptive ? null : id };
                    if (next.Adaptive)
                        next = RebasePreset(next, set);
                    return (next, 0);
                }
                var selected = current.Presets[index];
                return (current with
                {
                    Adaptive = false, Color = selected.Color, Whitepoint = selected.Whitepoint, ActivePreset = id
                }, 2);
            }
            case "appearance":
            {
                var value = String(args.Value);
                if (value == "toggle")
                    value = (system?.Appearance ?? current.Appearance) == "dark" ? "light" : "dark";
                if (value is not ("light" or "dark"))
                    throw Invalid("Appearance must be light, dark, or toggle.");
                if (system == null)
                    return (current with { Appearance = value }, 0);
                system.SetAppearance(value);
                if (system.Appearance != value)
                    throw SystemFailure("Windows did not apply the requested appearance.");
                return (current, 0);
            }
            case "login":
            {
                var enabled = Boolean(args.Value);
                if (system == null)
                    return (current with { Login = enabled }, 0);
                system.SetLogin(enabled);
                login = system.Login;
                if (login.Enabled != enabled || login.RequiresApproval)
                    throw SystemFailure("Windows did not apply the requested launch-at-login setting.");
                return (current, 0);
            }
            case "location":
                return (PlanLocation(args), 2);
            case "bedtime":
                return (current with { Bedtime = Schedule(args) }, 2);
            case "wake":
                return (current with { Wake = Schedule(args) }, 2);
            case "learn":
                return (PlanLearning(current, String(args.Value)), 2);
            case "apps":
                return PlanAppsEnvelope(args);
            case "appsAdjust":
                return (PlanAppAdjustment(args), 0);
            case "appsSet":
                return (PlanAppRule(args), 0);
            case "appsRemove":
                return (RemoveRule(AppIdentity(args)), 0);
            case "appsClear":
                return (ClearRules(), 0);
            case "update":
                if (system?.CanUpdate != true)
                    throw SystemFailure("The update service is unavailable for this copy of Redlight.");
                system.RequestUpdate();
                return (current, 0);
            default:
                throw Invalid($"Unknown command: {command}.");
        }
    }

    private Settings PlanMaster(bool enabled)
    {
        var current = settings;
        if (enabled && Enabled)
            return current with { PausedUntil = null };
        var preferences = CopyDisplays();
        if (!enabled)
        {
            var remembered = Enabled ? displays.Where(display => Preference(display.Key).Enabled)
                .Select(display => display.Key).ToArray() : current.RememberedDisplays;
            foreach (var key in preferences.Keys.ToArray())
                preferences[key] = preferences[key] with { Enabled = false };
            ClearPeek();
            if (preferences.All(pair => pair.Value == Preference(pair.Key)) && current.PausedUntil is null)
                return current;
            return current with { Displays = preferences, PausedUntil = null, RememberedDisplays = remembered };
        }
        if (displays.Length == 0)
            throw Invalid("There are no connected displays.");
        var restore = displays.Where(display => current.RememberedDisplays.Contains(display.Key, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (restore.Length == 0)
            restore = [displays.FirstOrDefault(display => display.Primary) ?? displays[0]];
        foreach (var display in restore)
            preferences[display.Key] = Preference(display.Key) with { Enabled = true };
        return current with { Displays = preferences, PausedUntil = null };
    }

    private Settings PlanDisplays(string command, Arguments args)
    {
        var addressed = SelectDisplays(args.Get("selector", "display", "_0"));
        var preferences = CopyDisplays();
        if (command == "displayOverride")
        {
            var channel = String(args.Get("channel"));
            if (channel is not ("color" or "whitepoint" or "saturation"))
                throw Invalid("Choose color, whitepoint, or saturation.");
            if (channel == "saturation" && !output.Capabilities.Saturation && args.Value.ValueKind != JsonValueKind.Null)
                throw Invalid("Saturation is unavailable for this output.");
            int? value = args.Value.ValueKind == JsonValueKind.Null ? null : Whole(Percent(args.Value));
            foreach (var display in addressed)
            {
                var preference = Preference(display.Key);
                preferences[display.Key] = channel switch
                {
                    "color" => preference with { ColorOverride = value },
                    "whitepoint" => preference with { WhitepointOverride = value },
                    _ => preference with { SaturationOverride = value }
                };
            }
        }
        else
        {
            var enabled = Switch(args.Get("value", "state", "_1"), addressed.Any(display =>
                command == "display" ? Preference(display.Key).Enabled : Preference(display.Key).Inverted));
            if (command == "invert" && enabled && !output.Capabilities.PerDisplayInvert
                && !output.Capabilities.DesktopWideColorTransform)
                throw Invalid("Inversion is unavailable for this output.");
            foreach (var display in addressed)
            {
                var preference = Preference(display.Key);
                preferences[display.Key] = command == "display" ? preference with { Enabled = enabled }
                    : preference with { Inverted = enabled };
            }
        }
        if (command == "display" && Enabled && !displays.Any(display => preferences.GetValueOrDefault(display.Key)?.Enabled == true))
        {
            ClearPeek();
            return settings with { Displays = preferences, PausedUntil = null };
        }
        return addressed.All(display => preferences[display.Key] == Preference(display.Key)) ? settings
            : settings with { Displays = preferences };
    }

    private DisplayDescriptor[] SelectDisplays(JsonElement selector)
    {
        var kind = "";
        if (selector.ValueKind == JsonValueKind.Object)
        {
            var item = SingleProperty(selector, "display selector");
            kind = item.Name;
            if (kind is not ("all" or "number" or "name" or "key"))
                throw Invalid("Choose a display number, name, key, or all.");
            selector = new Arguments(item.Value).Value;
        }
        if (kind == "all" || kind == "" && selector.ValueKind == JsonValueKind.String
            && selector.GetString()?.Equals("all", StringComparison.OrdinalIgnoreCase) == true)
            return displays.Length == 0 ? throw Invalid("No connected displays.") : displays;
        if (selector.ValueKind == JsonValueKind.Number)
        {
            if (!selector.TryGetInt32(out var number) || number < 1 || number > displays.Length)
                throw Invalid($"Display number must be from 1 to {displays.Length}; use display list.");
            return [displays[number - 1]];
        }
        var text = String(selector).Trim();
        if (text.Length == 0)
            throw Invalid("A display name must be a unique nonempty substring.");
        var matches = kind == "name" ? [] : displays.Where(display =>
            display.Key.Equals(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0 && kind != "key")
            matches = displays.Where(display => display.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length switch
        {
            0 => throw Invalid("No connected display matches; use display list."),
            1 => matches,
            _ => throw Invalid("Display name is ambiguous; use a display number from display list.")
        };
    }

    private Settings StartPause(int minutes)
    {
        if (!Enabled)
            throw Invalid("Turn Redlight on before pausing.");
        ClearPeek();
        return settings with { PausedUntil = Now.AddMinutes(minutes), PauseMinutes = minutes, PauseUsesDeadline = false };
    }

    private Settings PauseUntilSunrise()
    {
        if (!Enabled)
            throw Invalid("Turn Redlight on before pausing.");
        var now = Now;
        if (sunrise is not { } deadline || deadline <= now || deadline > now.AddHours(25))
            throw Invalid("Redlight could not find a sunrise here in the next 25 hours.");
        ClearPeek();
        return settings with
        {
            PausedUntil = deadline,
            PauseMinutes = (int)Math.Ceiling((deadline - now).TotalMinutes),
            PauseUsesDeadline = true
        };
    }

    private void ClearPeek()
    {
        peek = null;
        shortcutPeek = null;
    }

    private Settings PlanPeek(string action, bool shortcut)
    {
        ref var lease = ref (shortcut ? ref shortcutPeek : ref peek);
        switch (action)
        {
            case "on":
                if (!Enabled)
                    throw Invalid("Turn Redlight on before peeking.");
                lease = new(clock.GetTimestamp(), lease?.WasPaused ?? Paused);
                break;
            case "renew":
                if (lease != null)
                    lease = lease with { Timestamp = clock.GetTimestamp() };
                break;
            case "off":
                lease = null;
                break;
            case "tap":
                if (lease is { } active)
                {
                    lease = null;
                    return active.WasPaused ? settings with { PausedUntil = null }
                        : StartPause(30);
                }
                break;
            default:
                throw Invalid("Peek must be on, off, renew, or tap.");
        }
        return settings;
    }

    private Settings StepRule(StoredRule rule, LearningChannel channel, int delta)
    {
        var target = GetLevels().Target;
        var shown = channel == LearningChannel.Color ? target.Color : target.Whitepoint;
        return SetShownRuleLevel(rule, channel, Whole(shown) + delta);
    }

    private Settings SetShownRuleLevel(StoredRule rule, LearningChannel channel, int value)
    {
        var color = channel == LearningChannel.Color;
        var set = GetLevels().Set;
        var baseline = Whole(color ? set.Color : set.Whitepoint);
        var band = color ? settings.Limits.Color : settings.Limits.Whitepoint;
        var amount = color ? rule.Color : rule.Whitepoint;
        var shown = rule.Kind == "hold" ? amount : Whole(Shift(baseline, amount, band));
        var desired = rule.Kind == "hold" ? Whole(value) : Whole(Shift(baseline, value - baseline, band));
        if (desired == shown)
            return settings;
        var next = rule.Kind == "hold" ? desired : desired - baseline;
        return ReplaceRule(rule, color ? rule with { Color = next } : rule with { Whitepoint = next });
    }

    private Settings PlanAppAdjustment(Arguments args)
    {
        var bundleId = AppIdentity(args);
        var foregroundId = String(args.Get("foregroundAppId"));
        var process = args.Get("foregroundProcessId");
        if (process.ValueKind != JsonValueKind.Number || !process.TryGetUInt32(out var processId))
            throw Invalid("An app adjustment needs the foreground process ID.");
        var channel = String(args.Get("channel"));
        var value = Percent(args.Value);

        // The popup can lose its target before a queued drag value reaches the engine.
        if (foreground is null || foreground.ProcessId != processId ||
            !foreground.BundleID.Equals(foregroundId, StringComparison.OrdinalIgnoreCase) ||
            ActiveRule is not { Kind: "hold" or "shift" } rule ||
            !rule.BundleID.Equals(bundleId, StringComparison.OrdinalIgnoreCase))
            return settings;

        if (channel != "saturation")
            return SetShownRuleLevel(rule, Channel(args.Get("channel")), Whole(value));

        RequireSaturation();
        var percent = Whole(value);
        var baseline = settings.SaturationEnabled ? settings.Saturation : 100;
        int? saturation = percent == 100 ? null : rule.Kind == "shift" ? percent - baseline : percent;
        return ReplaceRule(rule, rule with { Saturation = saturation });
    }

    private Settings ReplaceRule(StoredRule old, StoredRule updated) =>
        updated == old ? settings : StoreRule(old, updated);

    private DateTimeOffset DeviceLocationAcquisition(Arguments args, DateTimeOffset now)
    {
        var revision = args.Get("locationRevision");
        if (revision.ValueKind == JsonValueKind.Undefined)
            return now; // Existing location commands can submit coordinates directly.
        if (revision.ValueKind != JsonValueKind.String || !revision.TryGetGuid(out var requestedRevision))
            throw Invalid("A valid location revision is required.");
        if (requestedRevision != locationRevision)
            throw Invalid("Location settings or the Windows time zone changed. Try again to use Windows location.");
        var timestamp = args.Get("acquiredAt");
        if (timestamp.ValueKind != JsonValueKind.String || !timestamp.TryGetDateTimeOffset(out var acquiredAt)
            || !IsCurrentDeviceFix(acquiredAt, now))
            throw Invalid("Windows returned an out-of-date location. Try again.");
        return acquiredAt;
    }

    private Settings PlanLocation(Arguments args)
    {
        var value = args.Value;
        if (value.ValueKind == JsonValueKind.Object)
        {
            var kind = SingleProperty(value, "location");
            if (kind.Name == "automatic")
                return settings with { Latitude = null, Longitude = null, DeviceLocationEnabled = true };
            if (kind.Name == "manual")
                return LocationCoordinates(new(kind.Value));
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var mode = value.GetString();
            if (mode is "auto" or "automatic")
                return settings with { Latitude = null, Longitude = null, DeviceLocationEnabled = true };
            if (mode is "timezone" or "timeZone")
                return settings with { Latitude = null, Longitude = null, LastLatitude = null,
                    LastLongitude = null, LastLocationOffsetSeconds = null, DeviceLocationEnabled = false };
            if (mode == "device")
            {
                var device = LocationCoordinates(args);
                // The initial refresh observed the zone used by the location revision.
                return device with { LastLatitude = device.Latitude, LastLongitude = device.Longitude,
                    LastLocationOffsetSeconds = (lastAutoZone ?? AutoZone()).StandardOffsetSeconds,
                    DeviceLocationEnabled = true, Latitude = null, Longitude = null };
            }
            if (mode != "manual")
                throw Invalid("Location must be auto or manual.");
        }
        return LocationCoordinates(args);
    }

    private Settings LocationCoordinates(Arguments args)
    {
        var latitude = Number(args.Get("latitude"));
        var longitude = Number(args.Get("longitude"));
        if (!ValidLocation(latitude, longitude))
            throw Invalid("Latitude must be from −90 to 90 and longitude from −180 to 180.");
        return settings with { Latitude = latitude, Longitude = longitude };
    }

    private static string? Schedule(Arguments args)
    {
        var value = args.Value;
        if (value.ValueKind == JsonValueKind.Object)
        {
            var kind = SingleProperty(value, "schedule");
            if (kind.Name == "off")
                return null;
            if (kind.Name == "at")
                args = new(kind.Value);
            else
                throw Invalid("Use a 24-hour time as HH:mm, or off.");
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (text == "off")
                return null;
            if (SettingsStore.ReadSchedule(text) is { } schedule)
                return schedule;
            throw Invalid("Use a 24-hour time as HH:mm, or off.");
        }
        var hour = Number(args.Get("hour"));
        var minute = Number(args.Get("minute"));
        if (hour is < 0 or > 23 || minute is < 0 or > 59 || hour != Math.Truncate(hour) || minute != Math.Truncate(minute))
            throw Invalid("Use a 24-hour time as HH:mm, or off.");
        return new TimeOnly((int)hour, (int)minute).ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    private (Settings, double) PlanAppsEnvelope(Arguments args)
    {
        var action = SingleProperty(args.Value, "apps command");
        var payload = new Arguments(action.Value);
        return action.Name switch
        {
            "set" => (PlanAppRule(payload), 0),
            "remove" => (RemoveRule(AppIdentity(payload)), 0),
            "clear" => (ClearRules(), 0),
            _ => throw Invalid("Choose apps set, remove, or clear.")
        };
    }

    private Settings PlanAppRule(Arguments args)
    {
        var id = AppIdentity(args);
        var previous = FindRule(id) ?? (foreground is { } app && app.BundleID.Equals(id, StringComparison.OrdinalIgnoreCase)
            ? FindVersionedRule(app.ExecutablePath ?? id) : null);
        var suppliedName = TextOrNull(args.Get("name"))?.Trim();
        var executable = foreground?.ExecutablePath ?? foreground?.BundleID;
        var activeName = foreground != null && (foreground.BundleID.Equals(id, StringComparison.OrdinalIgnoreCase)
            || executable?.Equals(id, StringComparison.OrdinalIgnoreCase) == true
            || executable != null && (ExecutableName(executable).Equals(id, StringComparison.OrdinalIgnoreCase)
                || ApplicationIdentity.StablePath(executable).Equals(ApplicationIdentity.StablePath(id),
                    StringComparison.OrdinalIgnoreCase)))
            ? foreground.Name : null;
        var name = string.IsNullOrEmpty(suppliedName) ? previous?.Name ?? activeName ?? id : suppliedName;
        if (name.Length > 1024 || name.Any(char.IsControl))
            throw Invalid("An app name must be 1024 characters or fewer and contain no control characters.");
        var rule = args.Get("rule", "_1");
        (string Kind, Arguments Values) parsed = rule.ValueKind == JsonValueKind.Object
            ? ParseRule(rule)
            : (String(args.Get("kind", "rule")), args);
        if (parsed.Kind is not ("pause" or "hold" or "shift" or "colored"))
            throw Invalid("A rule must be pause, hold, shift, or colored.");
        var lower = parsed.Kind == "shift" ? -100 : 0;
        int Read(JsonElement value)
        {
            var number = Number(value);
            if (number < lower || number > 100)
                throw Invalid($"A {parsed.Kind} takes percentages from {lower} to 100.");
            return (int)Math.Round(number, MidpointRounding.AwayFromZero);
        }
        var stored = new StoredRule(previous?.BundleID ?? id, name, parsed.Kind);
        if (parsed.Kind is not ("pause" or "colored"))
        {
            var saturation = parsed.Values.Get("saturation");
            int? amount = saturation.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : Read(saturation);
            if (amount.HasValue)
                RequireSaturation();
            stored = stored with
            {
                Color = Read(parsed.Values.Get("color")),
                Whitepoint = Read(parsed.Values.Get("whitepoint")),
                Saturation = parsed.Kind == "hold" && amount == 100 ? null : amount
            };
        }
        return stored == previous ? settings : StoreRule(previous, stored);
    }

    // Reserve the rest of the 256 KiB IPC frame for display, timeline and host status.
    private const int AppRuleReplyBudget = 128 * 1024;

    private static int RuleReplyBytes(AppStatus rule) =>
        JsonSerializer.SerializeToUtf8Bytes(rule, CommandReply.JsonOptions).Length + 1;

    private Settings StoreRule(StoredRule? previous, StoredRule updated)
    {
        var updatedSize = RuleReplyBytes(updated.ToStatus());
        var previousSize = previous is null ? 0 : RuleReplyBytes(previous.ToStatus());
        if (updatedSize > previousSize &&
            settings.Rules.Sum(rule => RuleReplyBytes(rule.ToStatus())) + updatedSize - previousSize > AppRuleReplyBudget)
            throw Invalid("The app rule list is full. Remove a rule or shorten its name.");

        return settings with { Rules = previous is null ? [.. settings.Rules, updated] :
            settings.Rules.Select(rule => rule == previous ? updated : rule).ToArray() };
    }

    private Settings ClearRules() => settings.Rules.Length == 0 ? settings : settings with { Rules = [] };

    private static (string, Arguments) ParseRule(JsonElement rule)
    {
        var arguments = new Arguments(rule);
        if (TextOrNull(arguments.Get("kind")) is { } kind)
            return (kind, arguments);
        var property = SingleProperty(rule, "app rule");
        return (property.Name, new(property.Value));
    }

    private Settings RemoveRule(string id)
    {
        var old = FindRule(id) ?? throw Invalid($"{id} has no rule; use redlight apps list.");
        return settings with { Rules = settings.Rules.Where(rule => rule != old).ToArray() };
    }

    private static string AppIdentity(Arguments args)
    {
        var value = String(args.Get("bundleID", "bundleId", "id", "_0", "value"));
        if (!ValidIdentity(value))
            throw Invalid("Provide an executable name, path, or application ID.");
        return value;
    }

    private static BandStatus NormalizeKelvinBand(double a, double b) => new(Math.Min(a, b), Math.Max(a, b));

    private static (string, Arguments) ParseRequest(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object)
            throw Invalid("A command request must be a JSON object.");
        if (request.TryGetProperty("v", out var version) &&
            (version.ValueKind != JsonValueKind.Number || !version.TryGetDecimal(out var protocol)
                || protocol != CommandReply.CurrentVersion))
            throw SystemFailure("Command protocol version mismatch; update Redlight.");
        if (!request.TryGetProperty("command", out var command))
            throw Invalid("A command request must contain a command.");
        if (command.ValueKind == JsonValueKind.String)
            return (String(command), new(request));
        if (command.ValueKind == JsonValueKind.Object && command.TryGetProperty("command", out var flatCommand))
            return (String(flatCommand), new(command));
        var action = SingleProperty(command, "command");
        return (action.Name, new(action.Value));
    }

    private static JsonProperty SingleProperty(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw Invalid($"A {label} must be a JSON object.");
        using var iterator = value.EnumerateObject();
        if (!iterator.MoveNext())
            throw Invalid($"Specify one {label}.");
        var property = iterator.Current;
        if (iterator.MoveNext())
            throw Invalid($"Specify one {label}.");
        return property;
    }

    private readonly record struct Arguments(JsonElement Payload)
    {
        public JsonElement Value => Get("value", "_0", "state");
        public JsonElement Get(params string[] keys)
        {
            if (Payload.ValueKind != JsonValueKind.Object)
                return Payload;
            foreach (var key in keys)
            {
                if (Payload.TryGetProperty(key, out var value))
                    return value;
            }
            return default;
        }
        public bool Bool(string key, bool fallback)
        {
            var value = Get(key);
            return value.ValueKind == JsonValueKind.Undefined ? fallback : Boolean(value);
        }
    }

    private static string? TextOrNull(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string String(JsonElement value) => TextOrNull(value) ?? throw Invalid("A text value is required.");
    private static double Number(JsonElement value) => value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var result) && double.IsFinite(result) ? result : throw Invalid("A finite number is required.");

    private static bool Boolean(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Invalid("A true or false value is required.")
    };

    private static bool Switch(JsonElement value, bool current) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => value.GetString() switch
        {
            "on" => true,
            "off" => false,
            "toggle" => !current,
            _ => throw Invalid("Use on, off, or toggle.")
        },
        _ => throw Invalid("Use on, off, or toggle.")
    };

    private static double Percent(JsonElement value)
    {
        var number = Number(value);
        return number is >= 0 and <= 100 ? number : throw Invalid("A percentage must be from 0 to 100.");
    }

    private static int Delta(JsonElement value)
    {
        var amount = Number(value);
        return amount != 0 && Math.Abs(amount) <= 100
            ? (int)Math.Round(amount, MidpointRounding.AwayFromZero)
            : throw Invalid("A step must be a nonzero percentage up to 100.");
    }

    private static LearningChannel Channel(JsonElement element) => String(element) switch
    {
        "color" => LearningChannel.Color,
        "whitepoint" => LearningChannel.Whitepoint,
        _ => throw Invalid("Choose color or whitepoint.")
    };

    private sealed class CommandFailure(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private static CommandFailure Invalid(string message) => new("invalidInput", message);
    private static CommandFailure SystemFailure(string message) => new("system", message);
}
