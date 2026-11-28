using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Redlight.Engine;
using Redlight.Output;
using Redlight.Services;

namespace Redlight.Host;

internal sealed record OutputPreferences(bool PreferSdrGamma = false, bool AllowDesktopColorTransform = false,
    bool UseMonitorCompositor = false, bool ExcludeCompositorFromCapture = false);

internal static class DesktopStatusResponse
{
    internal static readonly JsonSerializerOptions ShortcutJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<DesktopAction>(allowIntegerValues: false) }
    };

    private const int MaximumDiagnosticDisplays = 64;
    private const int MaximumDiagnosticReports = 128;
    private const int MaximumDiagnosticTextLength = 96;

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
                    report.SupportsWhitepoint, report.SupportsSaturation, report.SupportsInvert
                })
            }
        }, CommandReply.JsonOptions);
    }

    private static string? Bounded(string? value) =>
        value is { Length: > MaximumDiagnosticTextLength } ? value[..MaximumDiagnosticTextLength] : value;

    internal static byte[] Encode(CommandReply reply, IReadOnlyList<HotkeyBinding> shortcuts,
        IReadOnlyList<HotkeyRegistrationFailure> shortcutFailures, IReadOnlyList<DisplayOutputReport> outputReports,
        OutputPreferences outputPreferences, string? trayError = null, string? hotkeyError = null,
        string? outputPreferenceError = null)
    {
        var options = CommandReply.JsonOptions;
        var envelope = JsonSerializer.SerializeToNode(reply, options)!.AsObject();
        if (envelope["status"] is JsonObject status)
        {
            status["hotkeys"] = JsonSerializer.SerializeToNode(shortcuts, ShortcutJsonOptions);
            status["hotkeyFailures"] = JsonSerializer.SerializeToNode(shortcutFailures, ShortcutJsonOptions);
            status["outputReports"] = JsonSerializer.SerializeToNode(outputReports, options);
            status["outputPreferences"] = JsonSerializer.SerializeToNode(outputPreferences, options);
            if (trayError is not null)
                status["trayError"] = trayError;
            if (hotkeyError is not null)
                status["hotkeyError"] = hotkeyError;
            if (outputPreferenceError is not null)
                status["outputPreferenceError"] = outputPreferenceError;
        }
        return JsonSerializer.SerializeToUtf8Bytes(envelope, options);
    }
}
