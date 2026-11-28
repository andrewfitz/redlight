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
