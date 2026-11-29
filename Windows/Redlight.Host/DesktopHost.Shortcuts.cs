using System.Collections.Concurrent;
using System.Text.Json;
using Redlight.Client;
using Redlight.Engine;
using Redlight.Services;

namespace Redlight.Host;

internal sealed partial class DesktopHost
{
    private readonly ConcurrentQueue<ShortcutEvent> shortcutEvents = new();
    private long? activeShortcutPeek;

    private void QueueShortcut(ShortcutEvent gesture)
    {
        shortcutEvents.Enqueue(gesture);
        RequestRefresh();
    }

    private void DrainShortcutEvents(bool away)
    {
        while (shortcutEvents.TryDequeue(out var gesture))
        {
            if (!away || gesture.Gesture == ShortcutGesture.PeekEnd)
                ExecuteShortcut(gesture);
        }
    }

    private CommandReply ChangeHotkeyRecording(JsonElement command)
    {
        services.SetHotkeyRecording(ReadBool(command, "value", false));
        return HotkeysChanged();
    }

    private CommandReply ApplySuggestedHotkeys()
    {
        hotkeys.UseSuggested(services);
        return HotkeysChanged();
    }

    private CommandReply HotkeysChanged()
    {
        // Rebinding cancels held shortcuts on the message thread. Finish their lease cleanup
        // before reporting the new binding state to the client.
        DrainShortcutEvents(locked || disconnected || suspended || displaySleeping);
        return new(true, engine.Snapshot());
    }

    private void ExecuteShortcut(ShortcutEvent gesture)
    {
        if (gesture.Gesture == ShortcutGesture.Step)
        {
            StepShortcut(gesture);
            return;
        }

        if (gesture.Gesture == ShortcutGesture.PauseTap)
        {
            CompletePauseShortcut(gesture, ExecuteDesktopCommand(new { command = "pause", value = "toggle" }));
            return;
        }

        if (gesture.Gesture == ShortcutGesture.Perform)
        {
            var reply = ExecuteDesktopCommand(ActionCommand(gesture.Action));
            string? text = reply.Ok && reply.Status is { } status ? gesture.Action switch
            {
                DesktopAction.Toggle => status.On ? "Redlight On" : "Redlight Off",
                DesktopAction.ToggleAdaptive => status.Adaptive ? "Auto On" : "Auto Off",
                DesktopAction.ToggleAppearance => status.Appearance == "dark" ? "Dark Mode" : "Light Mode",
                _ => status.Presets.FirstOrDefault(preset => preset.Id == status.ActivePreset)?.Name
            } : reply.Error?.Message;
            CompleteShortcut(gesture, reply.Ok, text);
            return;
        }

        if (gesture.Gesture != ShortcutGesture.PeekBegin && activeShortcutPeek != gesture.Sequence)
            return;
        string value = gesture.Gesture switch
        {
            ShortcutGesture.PeekBegin => "on",
            ShortcutGesture.PeekRenew => "renew",
            ShortcutGesture.PeekEnd => "off",
            ShortcutGesture.PeekTap => "tap",
            _ => throw new ArgumentOutOfRangeException(nameof(gesture))
        };
        var peekReply = ExecuteDesktopCommand(new { command = "peek", source = "shortcut", value });
        if (gesture.Gesture == ShortcutGesture.PeekTap && !peekReply.Ok)
            ExecuteDesktopCommand(new { command = "peek", source = "shortcut", value = "off" });
        if (gesture.Gesture is ShortcutGesture.PeekTap or ShortcutGesture.PeekEnd)
            activeShortcutPeek = null;
        else if (gesture.Gesture == ShortcutGesture.PeekBegin && peekReply.Ok)
            activeShortcutPeek = gesture.Sequence;
        if (gesture.Gesture == ShortcutGesture.PeekBegin && !peekReply.Ok)
        {
            string? error = peekReply.Status?.Enabled == false ? "Redlight Is Off" : peekReply.Error?.Message;
            CompleteShortcut(gesture, false, error);
        }
        else if (gesture.Gesture == ShortcutGesture.PeekTap)
        {
            CompletePauseShortcut(gesture, peekReply);
        }
    }

    private void CompletePauseShortcut(ShortcutEvent gesture, CommandReply reply)
    {
        string? text = !reply.Ok ? reply.Error?.Message : reply.Status is { Enabled: true } result
            ? result.PausedUntil is null ? "Resumed" : $"Paused · {PauseDuration(result.PauseMinutes)}"
            : null;
        CompleteShortcut(gesture, reply.Ok, text);
    }

    private void CompleteShortcut(ShortcutEvent gesture, bool canContinue, string? message, double? level = null) =>
        services.CompleteShortcut(gesture, canContinue, message, level, outputSettings.Current.ExcludeCompositorFromCapture);

    private void StepShortcut(ShortcutEvent gesture)
    {
        bool color = gesture.Action is DesktopAction.Warmer or DesktopAction.Cooler;
        string channel = color ? "color" : "whitepoint";
        int delta = gesture.Action is DesktopAction.Warmer or DesktopAction.Dimmer ? -5 : 5;
        var before = engine.Snapshot();
        var reply = ExecuteDesktopCommand(new { command = "shortcutStep", channel, value = delta });
        if (!reply.Ok || reply.Status is not { } after)
        {
            CompleteShortcut(gesture, false, reply.Error?.Message);
            return;
        }

        var oldLevel = color ? before.Color : before.Whitepoint;
        var newLevel = color ? after.Color : after.Whitepoint;
        var kind = RuleName(after.CurrentApp);
        bool appRule = kind is "hold" or "shift";
        int level = appRule ? newLevel.Target : newLevel.Set;
        var beforeRule = before.CurrentApp?.Rule.GetRawText();
        var afterRule = after.CurrentApp?.Rule.GetRawText();
        bool changed = appRule ? beforeRule != afterRule : oldLevel.Set != newLevel.Set;
        var band = color ? after.Limits.Color : after.Limits.Whitepoint;
        string text = $"{(color ? "Color Temp" : "White Point")} {level}%";
        if (appRule && after.CurrentApp is { } target)
            text += $" · {target.Name}: {(kind == "hold" ? "Hold" : "Shift")}";
        else if (!changed && after.Adaptive && band.Min != band.Max && (delta < 0 ? band.Min > 0 : band.Max < 100))
            text += " · Auto limit";

        if (after.PausedUntil is not null)
            text += " · Paused";
        else if (kind == "pause" && after.ActiveApp is { } app)
            text += $" · Off for {app.Name}";
        else if (!after.On)
            text += " · Off";
        CompleteShortcut(gesture, changed, text, level / 100.0);
    }

    private static string? RuleName(AppStatus? app)
    {
        if (app is not { Rule.ValueKind: JsonValueKind.Object })
            return null;
        var fields = app.Rule.EnumerateObject();
        return fields.MoveNext() ? fields.Current.Name : null;
    }

    private static string PauseDuration(int minutes) => minutes % 60 == 0
        ? $"{minutes / 60} hr"
        : $"{minutes} min";

    private CommandReply ExecuteDesktopCommand(object command) =>
        engine.Execute(JsonSerializer.SerializeToElement(command, PipeProtocol.JsonOptions));
}
