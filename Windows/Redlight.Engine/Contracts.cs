using System.Text.Json;
using System.Text.Json.Serialization;

namespace Redlight.Engine;

public sealed record DisplayDescriptor(string Key, string Name, bool Primary = false)
{
    public bool? InternalPanel { get; init; }
    public IReadOnlyList<double?>? Kelvins { get; init; }
    public string? KelvinSource { get; init; }
}

public sealed record DisplayEffect(string Key, bool Enabled, double Color, double Whitepoint, double Saturation, bool Inverted);
public sealed record OutputCapabilities(bool Saturation = true, bool PerDisplayInvert = true, bool PerDisplayFilter = true, bool DesktopWideColorTransform = false);

public interface IDisplayOutput : IDisposable
{
    OutputCapabilities Capabilities => new();
    bool SupportsFastTransitions => false;
    void Apply(IReadOnlyList<DisplayEffect> displays);
}

public sealed record ForegroundApp(string BundleID, string Name)
{
    public string? ExecutablePath { get; init; }
    public uint ProcessId { get; init; }
}
public sealed record PresetStatus(string Id, string Name, int Color, int Whitepoint);
public sealed record DisplayStatus(string Key, int Number, string Name, bool Enabled, bool Inverted,
    int? ColorOverride, int? WhitepointOverride, int? SaturationOverride)
{
    public bool? InternalPanel { get; init; }
    public IReadOnlyList<double?>? Kelvins { get; init; }
    public string? KelvinSource { get; init; }
}

public sealed record SolarSampleStatus(DateTimeOffset At, double Elevation, int Color)
{
    public int? Whitepoint { get; init; }
}
public sealed record LevelStatus(int Set, int Target);
public sealed record BandStatus(double Min, double Max);
public sealed record LimitStatus(BandStatus Color, BandStatus Whitepoint);
public sealed record LoginStatus(bool Enabled, bool RequiresApproval, bool PathMismatch = false);
public sealed record KelvinStatus(double? Set, double? Target);
public sealed record LearnedShape(IReadOnlyList<double> Learned, IReadOnlyList<double> Plain, IReadOnlyList<bool> Known);
public sealed record LearningStatus(bool Enabled, int Anchors, IReadOnlyList<string> Summary,
    int ColorAnchors, int WhitepointAnchors, int Backups, LearnedShape? ColorShape = null, LearnedShape? WhitepointShape = null);
public sealed record AppStatus([property: JsonPropertyName("bundleID")] string BundleID, string Name, JsonElement Rule);

public record ProductStatus
{
    public bool Running { get; init; } = true;
    public bool On { get; init; }
    public bool Enabled { get; init; }
    public IReadOnlyList<DisplayStatus> Displays { get; init; } = [];
    public LevelStatus Color { get; init; } = new(100, 100);
    public LevelStatus Whitepoint { get; init; } = new(100, 100);
    public bool ColorIsDefault { get; init; } = true;
    public bool WhitepointIsDefault { get; init; } = true;
    public bool ColorAutoSettingsAreDefault { get; init; } = true;
    public bool WhitepointAutoSettingsAreDefault { get; init; } = true;
    public LevelStatus Saturation { get; init; } = new(0, 100);
    public KelvinStatus? ColorKelvin { get; init; }
    public IReadOnlyList<double?>? Kelvins { get; init; }
    public string? KelvinSource { get; init; }
    public string? KelvinDisplayKey { get; init; }
    public BandStatus? KelvinRange { get; init; }
    public bool SaturationEnabled { get; init; }
    public string? ActivePreset { get; init; }
    public IReadOnlyList<PresetStatus> Presets { get; init; } = [];
    public bool Adaptive { get; init; }
    public double? Elevation { get; init; }
    public string StatusLine { get; init; } = "";
    public LimitStatus Limits { get; init; } = new(new(0, 100), new(50, 100));
    public string Appearance { get; init; } = "light";
    public LoginStatus Login { get; init; } = new(false, false);
    public string Version { get; init; } = "2.0.0";
    public bool Fading { get; init; }
    public DateTimeOffset? PausedUntil { get; init; }
    public int PauseMinutes { get; init; } = 30;
    public bool Peeking { get; init; }
    public GeoCoordinate? EffectiveLocation { get; init; }
    public string LocationSource { get; init; } = "timeZone";
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public string? Bedtime { get; init; }
    public bool? EffectiveBedtime { get; init; }
    public bool? EffectiveWake { get; init; }
    public string? Wake { get; init; }
    public LearningStatus? Learning { get; init; }
    public AppStatus? ActiveApp { get; init; }
    public AppStatus? CurrentApp { get; init; }
    public string? ForegroundAppId { get; init; }
    public uint? ForegroundProcessId { get; init; }
    public IReadOnlyList<AppStatus> AppRules { get; init; } = [];
    public bool? AppRulesTruncated { get; init; }
    public OutputCapabilities Capabilities { get; init; } = new();
    public string? OutputError { get; init; }
    public string? AutoError { get; init; }
    public string? SettingsError { get; init; }
    public bool CanUpdate { get; init; }
    public DateTimeOffset? NextSunrise { get; init; }
    public DateTimeOffset? NextSunset { get; init; }
    public IReadOnlyList<SolarSampleStatus> SolarTimeline { get; init; } = [];
    public bool DeviceLocationEnabled { get; init; }
    public Guid LocationRevision { get; init; }
    public bool DeviceLocationCached { get; init; }
}

public sealed record CommandError(string Code, string Message);
public sealed record CommandReply(bool Ok, ProductStatus? Status = null, CommandError? Error = null)
{
    public const int CurrentVersion = 9;
    public int V => CurrentVersion;

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed record AutoInput(DateTimeOffset Now, double? Latitude, double? Longitude, string? Bedtime,
    string? Wake, IReadOnlyList<PresetStatus> Presets, LimitStatus Limits);

public sealed record AutoSample(double Color, double Whitepoint, double? Elevation, string StatusLine,
    string LocationSource, int FromAnchor = 0, int ToAnchor = 0, double Fraction = 0)
{
    public bool? Rising { get; init; }
    public double? BandedColor { get; init; }
    public double? BandedWhitepoint { get; init; }
    public bool? EffectiveBedtime { get; init; }
    public bool? EffectiveWake { get; init; }
}

public sealed record SolarTimelinePrediction(IReadOnlyList<SolarSampleStatus> Points, DateTimeOffset? NextSunset);

public interface ISolarTimelinePredictor
{
    SolarTimelinePrediction? PredictTimeline(AutoInput input, string? state, LearningAction context);
}

public sealed record GeoCoordinate(double Latitude, double Longitude);

public interface IAutoTimeZoneSource
{
    (string Id, int StandardOffsetSeconds, bool FixedOffset) LocalTimeZone();
    GeoCoordinate? ResolveApproximateLocation(AutoInput input,
        (string Id, int StandardOffsetSeconds, bool FixedOffset) zone) => null;
}

public interface IAutoCalculator
{
    AutoSample Calculate(AutoInput input);
    DateTimeOffset? NextSunrise(AutoInput input);
    (DateTimeOffset? Sunrise, GeoCoordinate? Location) ResolveSunrise(AutoInput input) =>
        (NextSunrise(input), input.Latitude is double lat && input.Longitude is double lon ? new(lat, lon) : null);

    (DateTimeOffset? Sunrise, GeoCoordinate? Location, double? Elevation) ResolveEnvironment(AutoInput input)
    {
        var (sunrise, location) = ResolveSunrise(input);
        return (sunrise, location, null);
    }
}

public interface ISystemSettings
{
    string Appearance { get; }
    LoginStatus Login { get; }
    void SetAppearance(string appearance);
    void SetLogin(bool enabled);
    bool CanUpdate => false;
    void RequestUpdate() => throw new InvalidOperationException("The update service is unavailable.");
}
