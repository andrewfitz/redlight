using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Redlight.Client;
using Redlight.Engine;
using Redlight.Output;
using Redlight.Services;
using Redlight.Updates;

namespace Redlight.Host;

internal sealed record OutputPreferences(bool PreferSdrGamma = true, bool AllowDesktopColorTransform = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? UseMonitorCompositor = null,
    bool ExcludeCompositorFromCapture = false);

internal static class DesktopStatusResponse
{
    internal static readonly JsonSerializerOptions ShortcutJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<DesktopAction>(allowIntegerValues: false) }
    };

    private static readonly JsonSerializerOptions StatusJsonOptions = new(CommandReply.JsonOptions)
    {
        Converters = { new JsonStringEnumConverter<DesktopAction>(allowIntegerValues: false) }
    };

    private sealed record HostStatus : ProductStatus
    {
        internal HostStatus(ProductStatus status) : base(status) { }

        public int HostProcessId => Environment.ProcessId;
        public WindowsUpdateState? Updates { get; init; }
        public required IReadOnlyList<HotkeyBinding> Hotkeys { get; init; }
        public required IReadOnlyList<HotkeyRegistrationFailure> HotkeyFailures { get; init; }
        public required IReadOnlyList<DisplayOutputReport> OutputReports { get; init; }
        public required OutputPreferences OutputPreferences { get; init; }
        public string? TrayError { get; init; }
        public string? HotkeyError { get; init; }
        public string? OutputPreferenceError { get; init; }
    }

    private const int MaximumDiagnosticDisplays = 64;
    private const int MaximumDiagnosticReports = 128;
    private const int MaximumDiagnosticTextLength = 96;

    internal static byte[] EncodeAppCandidates(IEnumerable<ForegroundApp> running, string? recent)
    {
        const int maximumCandidates = 64;
        var candidates = new List<JsonElement>();
        // Reserve space for the response envelope, separators and the array delimiters.
        int remaining = PipeProtocol.MaximumFrameBytes - 256;
        foreach (var app in running
            .Where(app => !string.IsNullOrWhiteSpace(app.BundleID) && app.BundleID.Length <= 1024 &&
                !app.BundleID.Any(char.IsControl) && app.Name.Length <= 1024 && !app.Name.Any(char.IsControl))
            .DistinctBy(app => app.BundleID, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(app => string.Equals(app.BundleID, recent, StringComparison.OrdinalIgnoreCase))
            .ThenBy(app => app.Name, StringComparer.Create(CultureInfo.CurrentCulture,
                CompareOptions.IgnoreCase | CompareOptions.NumericOrdering))
            .Take(maximumCandidates))
        {
            var candidate = JsonSerializer.SerializeToElement(new
            {
                bundleID = app.BundleID,
                app.Name,
                executablePath = app.ExecutablePath is { Length: <= 1024 } path ? path : null
            }, CommandReply.JsonOptions);
            remaining -= System.Text.Encoding.UTF8.GetByteCount(candidate.GetRawText()) + 1;
            if (remaining < 0)
                break;
            candidates.Add(candidate);
        }
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = CommandReply.CurrentVersion,
            ok = true,
            candidates
        }, CommandReply.JsonOptions);
    }

    internal static byte[] EncodeDiagnostics(ProductStatus snapshot, IReadOnlyList<DisplayOutputReport> outputReports,
        bool hotkeyFailures, bool trayError, bool hotkeyError, bool outputPreferenceError)
    {
        var issues = new List<string>();
        if (snapshot.OutputError is not null) issues.Add("outputError");
        if (snapshot.SettingsError is not null) issues.Add("settingsError");
        if (trayError) issues.Add("trayError");
        if (hotkeyError) issues.Add("hotkeyError");
        if (outputPreferenceError) issues.Add("outputPreferenceError");
        if (hotkeyFailures) issues.Add("hotkeyFailures");
        if (snapshot.Displays.Count > MaximumDiagnosticDisplays || outputReports.Count > MaximumDiagnosticReports)
            issues.Add("truncatedOutputs");

        var displays = snapshot.Displays.Take(MaximumDiagnosticDisplays).ToArray();
        var numbers = displays.ToDictionary(display => display.Key, display => display.Number,
            StringComparer.OrdinalIgnoreCase);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = CommandReply.CurrentVersion,
            ok = true,
            status = new
            {
                snapshot.Running, version = Bounded(snapshot.Version), snapshot.On,
                paused = snapshot.PausedUntil.HasValue, snapshot.Peeking, issues,
                displays = displays.Select(display => new
                {
                    display.Number, name = Bounded(display.Name), display.Enabled,
                    kelvinSource = Bounded(display.KelvinSource)
                }),
                outputReports = outputReports.Take(MaximumDiagnosticReports).Select(report => new
                {
                    number = numbers.TryGetValue(report.Key, out int number) ? (int?)number : null,
                    state = Bounded(report.State), backend = Bounded(report.Backend), report.SupportsColor,
                    report.SupportsWhitepoint, report.SupportsSaturation, report.SupportsInvert,
                    displayMode = Bounded(report.DisplayMode), profileState = Bounded(report.ProfileState)
                })
            }
        }, CommandReply.JsonOptions);
    }

    private static string? Bounded(string? value) =>
        value is { Length: > MaximumDiagnosticTextLength } ? value[..MaximumDiagnosticTextLength] : value;

    internal static byte[] Encode(CommandReply reply, IReadOnlyList<HotkeyBinding> shortcuts,
        IReadOnlyList<HotkeyRegistrationFailure> shortcutFailures, IReadOnlyList<DisplayOutputReport> outputReports,
        OutputPreferences outputPreferences, string? trayError = null, string? hotkeyError = null,
        string? outputPreferenceError = null, WindowsUpdateState? updates = null)
    {
        if (reply.Status is not { } status)
            return JsonSerializer.SerializeToUtf8Bytes(reply, CommandReply.JsonOptions);

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            reply.Ok,
            Status = new HostStatus(status)
            {
                Updates = updates,
                Hotkeys = shortcuts,
                HotkeyFailures = shortcutFailures,
                OutputReports = outputReports,
                OutputPreferences = outputPreferences,
                TrayError = trayError,
                HotkeyError = hotkeyError,
                OutputPreferenceError = outputPreferenceError
            },
            reply.Error,
            reply.V
        }, StatusJsonOptions);
    }
}
