using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Redlight.Engine;

internal sealed record DisplayPreference(bool Enabled = false, bool Inverted = false,
    int? ColorOverride = null, int? WhitepointOverride = null, int? SaturationOverride = null);

internal sealed record StoredRule(string BundleID, string Name, string Kind, int Color = 0,
    int Whitepoint = 0, int? Saturation = null)
{
    public AppStatus ToStatus(string? name = null)
    {
        object value = Kind is "pause" or "colored" ? new { } : new { Color, Whitepoint, Saturation };
        var rule = new Dictionary<string, object> { [Kind] = value };
        return new(BundleID, name ?? Name, JsonSerializer.SerializeToElement(rule, CommandReply.JsonOptions));
    }
}

internal sealed record Settings
{
    public int SchemaVersion { get; init; } = 2;
    public int Color { get; init; } = 100;
    public int Whitepoint { get; init; } = 100;
    public int Saturation { get; init; }
    public bool SaturationEnabled { get; init; }
    public bool Adaptive { get; init; }
    public bool LearningEnabled { get; init; } = true;
    public string? LearnedState { get; init; }
    public double ColorOffset { get; init; }
    public double WhitepointOffset { get; init; }
    public double? PendingColor { get; init; }
    public double? PendingWhitepoint { get; init; }
    public LimitStatus Limits { get; init; } = FactoryLimits;
    public PresetStatus[] Presets { get; init; } = (PresetStatus[])FactoryPresets.Clone();
    public string? ActivePreset { get; init; }
    public Dictionary<string, DisplayPreference> Displays { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string[] RememberedDisplays { get; init; } = [];
    public StoredRule[] Rules { get; init; } = [];
    public string Appearance { get; init; } = "light";
    public bool Login { get; init; }
    public DateTimeOffset? PausedUntil { get; init; }
    public int PauseMinutes { get; init; } = 30;
    public bool PauseUsesDeadline { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public int? LastLocationOffsetSeconds { get; init; }
    public bool DeviceLocationEnabled { get; init; } = true;
    public double? LastLatitude { get; init; }
    public double? LastLongitude { get; init; }
    public string? Bedtime { get; init; }
    public string? Wake { get; init; }
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; init; }

    internal static readonly LimitStatus FactoryLimits = new(new(0, 100), new(50, 100));
    internal static readonly PresetStatus[] FactoryPresets =
    [
        new("day", "Day", 100, 100),
        new("warm", "Warm", 70, 80),
        new("sunset", "Sunset", 50, 53),
        new("night", "Night", 25, 27),
        new("deep-red", "Late", 0, 7)
    ];
}

internal sealed class SettingsStore
{
    private readonly string path;
    private string? unreadablePath;
    private const int BackupLimit = 3;
    private static readonly JsonSerializerOptions ReadOptions = new(CommandReply.JsonOptions)
    {
        NumberHandling = JsonNumberHandling.Strict
    };
    public string? WriteBlockReason { get; private set; }

    public SettingsStore(string directory)
    {
        path = Path.Combine(directory, "settings.json");
    }

    public (Settings Settings, string? Error) Load()
    {
        byte[] bytes;
        try
        {
            bytes = ReadSettings();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            SweepOldFiles();
            return (new(), null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            WriteBlockReason = "Redlight could not open the saved settings. Restart Redlight after restoring access. " + error.Message;
            return (new(), WriteBlockReason);
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object)
                throw new JsonException("Redlight settings must be an object.");
            var legacy = !data.TryGetProperty("schemaVersion", out var schema);
            if (!legacy)
            {
                if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version < 0)
                {
                    WriteBlockReason = "Redlight could not identify the version of the saved settings.";
                    return (new(), WriteBlockReason);
                }
                if (version > 2)
                {
                    WriteBlockReason = "These settings require a newer version of Redlight.";
                    return (new(), WriteBlockReason);
                }
                legacy = version < 2;
            }

            var normalized = Normalize(ReadFields(data, legacy), data, legacy);
            if (legacy)
            {
                try { Save(normalized); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return (normalized, "Redlight could not save the migrated settings. " + error.Message);
                }
            }
            return (normalized, null);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            unreadablePath = path + ".unreadable-" + Guid.NewGuid().ToString("N");
            return (new(), "Redlight could not read the saved settings. " + error.Message);
        }
        finally
        {
            SweepOldFiles();
        }
    }

    private byte[] ReadSettings()
    {
        // Sharing violations and access errors can be transient during startup.
        for (var attempt = 0; ; attempt++)
        {
            try { return File.ReadAllBytes(path); }
            catch (Exception error) when (attempt < 10 && (error is UnauthorizedAccessException ||
                error is IOException and not (FileNotFoundException or DirectoryNotFoundException)))
            {
                Thread.Sleep(100);
            }
        }
    }

    private static Settings ReadFields(JsonElement data, bool legacy)
    {
        var known = new HashSet<string>(StringComparer.Ordinal)
        {
            "schemaVersion", "presets", "rules", "color", "whitepoint"
        };
        if (legacy)
            known.UnionWith(["intensity", "colorPercent", "whitepointPercent", "activePresetIndex", "appRules"]);

        T Field<T>(string key, T fallback)
        {
            known.Add(key);
            if (data.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                try { return value.Deserialize<T>(ReadOptions) ?? fallback; }
                catch (JsonException) { }
            }
            return fallback;
        }

        double Finite(string key, double fallback)
        {
            var value = Field(key, fallback);
            return double.IsFinite(value) ? value : fallback;
        }

        double? OptionalNumber(string key)
        {
            var value = Field<double?>(key, null);
            return value is { } number && double.IsFinite(number) ? number : null;
        }

        known.Add("displays");
        var displays = new Dictionary<string, DisplayPreference>(StringComparer.OrdinalIgnoreCase);
        if (data.TryGetProperty("displays", out var inventory) && inventory.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in inventory.EnumerateObject())
            {
                try
                {
                    if (entry.Value.Deserialize<DisplayPreference>(ReadOptions) is { } display)
                        displays[entry.Name] = display;
                }
                catch (JsonException) { }
            }
        }

        var saturation = Field("saturation", 0);
        var saturationEnabled = Field("saturationEnabled", false);
        if (legacy && !data.TryGetProperty("saturationEnabled", out _) &&
            data.TryGetProperty("saturation", out var oldValue) && oldValue.ValueKind == JsonValueKind.Number &&
            oldValue.TryGetDouble(out var fraction) && fraction is >= 0 and <= 1)
        {
            saturation = ProductEngine.Whole(fraction * 100);
            saturationEnabled = fraction < 1;
        }

        known.Add("limits");
        var limits = data.TryGetProperty("limits", out var savedLimits) && savedLimits.ValueKind == JsonValueKind.Object
            ? new LimitStatus(ReadBand(savedLimits, "color", Settings.FactoryLimits.Color),
                ReadBand(savedLimits, "whitepoint", Settings.FactoryLimits.Whitepoint))
            : Settings.FactoryLimits;
        var settings = new Settings
        {
            Color = LegacyPercent(data, "color", "colorPercent", "intensity", 100, 0, legacy),
            Whitepoint = LegacyPercent(data, "whitepoint", "whitepointPercent", "whitepoint", 100, .25, legacy),
            Saturation = saturation,
            SaturationEnabled = saturationEnabled,
            Adaptive = Field("adaptive", false),
            LearningEnabled = Field("learningEnabled", true),
            LearnedState = Field<string?>("learnedState", null),
            ColorOffset = Finite("colorOffset", 0),
            WhitepointOffset = Finite("whitepointOffset", 0),
            PendingColor = OptionalNumber("pendingColor"),
            PendingWhitepoint = OptionalNumber("pendingWhitepoint"),
            Limits = limits,
            ActivePreset = Field<string?>("activePreset", null),
            Displays = displays,
            RememberedDisplays = Field<string[]>("rememberedDisplays", []),
            Appearance = Field("appearance", "light"),
            Login = Field("login", false),
            PausedUntil = Field<DateTimeOffset?>("pausedUntil", null),
            PauseMinutes = Field("pauseMinutes", 30),
            PauseUsesDeadline = Field("pauseUsesDeadline", false),
            Latitude = OptionalNumber("latitude"),
            Longitude = OptionalNumber("longitude"),
            DeviceLocationEnabled = Field("deviceLocationEnabled", true),
            LastLocationOffsetSeconds = Field<int?>("lastLocationOffsetSeconds", null),
            LastLatitude = OptionalNumber("lastLatitude"),
            LastLongitude = OptionalNumber("lastLongitude"),
            Bedtime = ReadSchedule(Field<string?>("bedtime", null)),
            Wake = ReadSchedule(Field<string?>("wake", null))
        };

        var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in data.EnumerateObject())
            if (!known.Contains(property.Name))
                extra[property.Name] = property.Value.Clone();
        return settings with { ExtraFields = extra.Count > 0 ? extra : null };
    }

    internal static string? ReadSchedule(string? text) =>
        TimeOnly.TryParseExact(text, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToString("HH:mm", CultureInfo.InvariantCulture) : null;

    private static BandStatus ReadBand(JsonElement limits, string key, BandStatus fallback)
    {
        if (limits.TryGetProperty(key, out var element) && element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("min", out var min) && min.ValueKind == JsonValueKind.Number &&
            min.TryGetDouble(out var low) && element.TryGetProperty("max", out var max) &&
            max.ValueKind == JsonValueKind.Number && max.TryGetDouble(out var high))
            return NormalizeBand(new(low, high), fallback);
        return fallback;
    }

    public void Save(Settings settings)
    {
        if (WriteBlockReason is { } reason)
            throw new IOException(reason);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, settings, CommandReply.JsonOptions);
                file.Flush(flushToDisk: true);
            }
            if (unreadablePath is not null && File.Exists(path) && !File.Exists(unreadablePath))
                File.Copy(path, unreadablePath);
            File.Move(temp, path, overwrite: true);
            if (unreadablePath is not null)
            {
                unreadablePath = null;
                SweepOldFiles();
            }
        }
        finally
        {
            if (File.Exists(temp))
                TryDelete(temp);
        }
    }

    private void SweepOldFiles()
    {
        var directory = Path.GetDirectoryName(path)!;
        var fileName = Path.GetFileName(path);
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var temp in Directory.EnumerateFiles(directory, fileName + ".*.tmp"))
            {
                var name = Path.GetFileName(temp);
                if (Guid.TryParseExact(name[(fileName.Length + 1)..^4], "N", out _) &&
                    File.GetLastWriteTimeUtc(temp) < cutoff)
                    TryDelete(temp);
            }

            foreach (var backup in Directory.EnumerateFiles(directory, fileName + ".unreadable-*")
                .Where(file => Guid.TryParseExact(Path.GetFileName(file)[(fileName.Length + 12)..], "N", out _))
                .OrderByDescending(File.GetCreationTimeUtc).Skip(BackupLimit))
                TryDelete(backup);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static Settings Normalize(Settings settings, JsonElement data, bool legacy)
    {
        var presets = (PresetStatus[])Settings.FactoryPresets.Clone();
        if (data.TryGetProperty("presets", out var saved) && saved.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in saved.EnumerateArray())
            {
                if (index >= presets.Length)
                    break;
                if (item.ValueKind == JsonValueKind.Object)
                {
                    var id = item.TryGetProperty("id", out var identifier) && identifier.ValueKind == JsonValueKind.String
                        ? identifier.GetString() : null;
                    var slot = id == null ? index : Array.FindIndex(presets, p => p.Id == id || id == "late" && p.Id == "deep-red");
                    if (slot >= 0)
                    {
                        var preset = presets[slot];
                        presets[slot] = preset with
                        {
                            Color = LegacyPercent(item, "color", "colorPercent", "intensity", preset.Color, 0, legacy),
                            Whitepoint = LegacyPercent(item, "whitepoint", "whitepointPercent", "whitepoint", preset.Whitepoint, .25, legacy)
                        };
                    }
                }
                index++;
            }
        }
        var displays = new Dictionary<string, DisplayPreference>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in settings.Displays ?? [])
        {
            if (!string.IsNullOrWhiteSpace(key) && value is not null)
                displays[key] = value with
                {
                    ColorOverride = Clamp(value.ColorOverride),
                    WhitepointOverride = Clamp(value.WhitepointOverride),
                    SaturationOverride = Clamp(value.SaturationOverride)
                };
        }
        var rules = ReadRules(data);
        var active = settings.ActivePreset == "late" ? "deep-red" : settings.ActivePreset;
        if (legacy && active == null && data.TryGetProperty("activePresetIndex", out var savedSlot)
            && savedSlot.ValueKind == JsonValueKind.Number && savedSlot.TryGetInt32(out var activeIndex)
            && activeIndex >= 0 && activeIndex < presets.Length)
            active = presets[activeIndex].Id;
        var validPreset = !settings.Adaptive && presets.Any(preset => preset.Id == active &&
            preset.Color == settings.Color && preset.Whitepoint == settings.Whitepoint);
        var manualLocationValid = settings.Latitude is >= -90 and <= 90 && settings.Longitude is >= -180 and <= 180;
        var detectedLocationValid = settings.LastLatitude is >= -90 and <= 90 && settings.LastLongitude is >= -180 and <= 180;
        return settings with
        {
            SchemaVersion = 2,
            Saturation = Math.Clamp(settings.Saturation, 0, 100),
            Limits = new(NormalizeBand(settings.Limits?.Color, Settings.FactoryLimits.Color),
                NormalizeBand(settings.Limits?.Whitepoint, Settings.FactoryLimits.Whitepoint)),
            Presets = presets,
            ActivePreset = validPreset ? active : null,
            Rules = rules,
            Latitude = manualLocationValid ? settings.Latitude : null,
            Longitude = manualLocationValid ? settings.Longitude : null,
            LastLocationOffsetSeconds = detectedLocationValid && settings.LastLocationOffsetSeconds is >= -64800 and <= 64800
                ? settings.LastLocationOffsetSeconds : null,
            LastLatitude = detectedLocationValid ? settings.LastLatitude : null,
            LastLongitude = detectedLocationValid ? settings.LastLongitude : null,
            Displays = displays,
            RememberedDisplays = settings.RememberedDisplays ?? [],
            PauseMinutes = Math.Clamp(settings.PauseMinutes, 1, settings.PauseUsesDeadline ? 1500 : 1440)
        };
    }

    private static StoredRule[] ReadRules(JsonElement data)
    {
        if (!data.TryGetProperty("rules", out var saved) && !data.TryGetProperty("appRules", out saved))
            return [];
        if (saved.ValueKind == JsonValueKind.Object && saved.TryGetProperty("rules", out var rules))
            saved = rules;
        if (saved.ValueKind != JsonValueKind.Array)
            return [];

        var accepted = new List<StoredRule>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in saved.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var id = ReadText(item, "bundleID") ?? ReadText(item, "bundleId");
            if (!ProductEngine.ValidIdentity(id) || seen.Contains(id!))
                continue;
            var name = ReadText(item, "name");
            if (name is null || name.Length > 1024 || name.Any(char.IsControl))
                name = id!;
            var kind = ReadText(item, "kind");
            var levels = item;
            if (item.TryGetProperty("rule", out var envelope) && envelope.ValueKind == JsonValueKind.Object)
            {
                var properties = envelope.EnumerateObject().ToArray();
                if (properties.Length != 1 || properties[0].Value.ValueKind != JsonValueKind.Object)
                    continue;
                kind = properties[0].Name;
                levels = properties[0].Value;
            }
            if (kind is not ("pause" or "hold" or "shift" or "colored"))
                continue;
            var floor = kind == "shift" ? -100 : 0;
            var color = ReadRuleAmount(levels, "color", floor);
            var whitepoint = ReadRuleAmount(levels, "whitepoint", floor);
            var saturation = ReadRuleAmount(levels, "saturation", floor);
            if (kind is "colored")
            {
                color = 0;
                whitepoint = 0;
                saturation = null;
            }
            else if (kind != "pause" && (color == null || whitepoint == null))
                continue;
            if (kind == "hold" && saturation == 100)
                saturation = null;
            accepted.Add(new(id!, name, kind, color ?? 0, whitepoint ?? 0, saturation));
            seen.Add(id!);
        }
        return [.. accepted];
    }

    private static string? ReadText(JsonElement item, string key) =>
        item.TryGetProperty(key, out var data) && data.ValueKind == JsonValueKind.String ? data.GetString() : null;

    private static int? ReadRuleAmount(JsonElement item, string key, int floor)
    {
        if (!item.TryGetProperty(key, out var data) || data.ValueKind != JsonValueKind.Number
            || !data.TryGetDouble(out var value) || value < floor || value > 100)
            return null;
        return (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static int? Clamp(int? value) => value is int number ? Math.Clamp(number, 0, 100) : null;

    private static int LegacyPercent(JsonElement item, string current, string percent, string legacy, int fallback, double floor,
        bool legacyDocument)
    {
        double Read(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var number) ? number : double.NaN;
        var explicitPercent = Read(percent);
        if (legacyDocument && double.IsFinite(explicitPercent))
            return ProductEngine.Whole(explicitPercent);
        var value = Read(current);
        // Legacy white point shared the same name but used physical output (0.25...1).
        if (double.IsFinite(value) && (current != legacy || value > 1 || !legacyDocument
            || item.TryGetProperty("id", out _)))
            return ProductEngine.Whole(value);
        var old = Read(legacy);
        return legacyDocument && double.IsFinite(old)
            ? ProductEngine.Whole((old - floor) * 100 / (1 - floor)) : fallback;
    }

    private static BandStatus NormalizeBand(BandStatus? band, BandStatus fallback)
    {
        if (band is null || !double.IsFinite(band.Min) || !double.IsFinite(band.Max) || band.Min > band.Max)
            return fallback;
        return new(Math.Clamp(band.Min, 0, 100), Math.Clamp(band.Max, 0, 100));
    }
}
