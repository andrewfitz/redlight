using System.Text.Json;
using System.Text.Json.Nodes;

namespace Redlight.Engine;

internal sealed record DisplayPreference(bool Enabled = false, bool Inverted = false,
    int? ColorOverride = null, int? WhitepointOverride = null, int? SaturationOverride = null);

internal sealed record StoredRule(string BundleID, string Name, string Kind, int Color = 0,
    int Whitepoint = 0, int? Saturation = null)
{
    public AppStatus ToStatus(string? name = null)
    {
        object value = Kind == "pause" ? new { } : new { Color, Whitepoint, Saturation };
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
    public bool DeviceLocationEnabled { get; init; } = true;
    public double? LastLatitude { get; init; }
    public double? LastLongitude { get; init; }
    public string? Bedtime { get; init; }
    public string? Wake { get; init; }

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
    private bool futureSchema;

    public SettingsStore(string directory)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "settings.json");
    }

    public (Settings Settings, string? Error) Load()
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object)
                throw new JsonException("Redlight settings must be an object.");
            if (data.TryGetProperty("schemaVersion", out var schema) && schema.GetInt32() > 2)
            {
                futureSchema = true;
                return (new(), "These settings require a newer version of Redlight.");
            }
            var canonical = JsonNode.Parse(data.GetRawText())!.AsObject();
            var legacy = !data.TryGetProperty("schemaVersion", out schema) || schema.GetInt32() < 2;
            canonical["schemaVersion"] = 2;
            canonical["color"] = LegacyPercent(data, "color", "colorPercent", "intensity", 100, 0, legacy);
            canonical["whitepoint"] = LegacyPercent(data, "whitepoint", "whitepointPercent", "whitepoint", 100, .25, legacy);
            if (legacy && data.TryGetProperty("saturation", out var saturation)
                && saturation.ValueKind == JsonValueKind.Number && saturation.TryGetDouble(out var oldSaturation)
                && oldSaturation is >= 0 and <= 1 && !data.TryGetProperty("saturationEnabled", out _))
            {
                canonical["saturation"] = ProductEngine.Whole(oldSaturation * 100);
                canonical["saturationEnabled"] = oldSaturation < 1;
            }
            canonical.Remove("presets");
            canonical.Remove("rules");
            var settings = canonical.Deserialize<Settings>(CommandReply.JsonOptions) ?? throw new JsonException();
            var normalized = Normalize(settings, data, legacy);
            if (legacy)
            {
                try
                {
                    Save(normalized);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return (normalized, "Redlight could not save the migrated settings. " + error.Message);
                }
            }
            return (normalized, null);
        }
        catch (FileNotFoundException)
        {
            return (new(), null);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException
            or InvalidOperationException or FormatException)
        {
            unreadablePath = path + ".unreadable-" + Guid.NewGuid().ToString("N");
            return (new(), "Redlight could not read the saved settings. " + error.Message);
        }
    }

    public void Save(Settings settings)
    {
        if (futureSchema)
            throw new IOException("These settings require a newer version of Redlight.");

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
            unreadablePath = null;
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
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
            LastLatitude = detectedLocationValid ? settings.LastLatitude : null,
            LastLongitude = detectedLocationValid ? settings.LastLongitude : null,
            Displays = displays,
            RememberedDisplays = settings.RememberedDisplays ?? [],
            PauseMinutes = Math.Clamp(settings.PauseMinutes, 1, 1440)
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
            var name = ReadText(item, "name") ?? id!;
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
            if (kind is not ("pause" or "hold" or "shift"))
                continue;
            var floor = kind == "shift" ? -100 : 0;
            var color = ReadRuleAmount(levels, "color", floor);
            var whitepoint = ReadRuleAmount(levels, "whitepoint", floor);
            var saturation = ReadRuleAmount(levels, "saturation", floor);
            if (kind != "pause" && (color == null || whitepoint == null))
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
        if (double.IsFinite(explicitPercent))
            return ProductEngine.Whole(explicitPercent);
        var value = Read(current);
        // Legacy white point shared the same name but used physical output (0.25...1).
        if (double.IsFinite(value) && (current != legacy || value > 1 || !legacyDocument
            || item.TryGetProperty("id", out _)))
            return ProductEngine.Whole(value);
        var old = Read(legacy);
        return double.IsFinite(old) ? ProductEngine.Whole((old - floor) * 100 / (1 - floor)) : Math.Clamp(fallback, 0, 100);
    }

    private static BandStatus NormalizeBand(BandStatus? band, BandStatus fallback)
    {
        if (band is null || !double.IsFinite(band.Min) || !double.IsFinite(band.Max) || band.Min > band.Max)
            return fallback;
        return new(Math.Clamp(band.Min, 0, 100), Math.Clamp(band.Max, 0, 100));
    }
}
