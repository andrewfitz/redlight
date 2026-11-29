using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;

namespace RedlightShell;

internal sealed partial class SettingsPage
{
    private void BuildDisplay(JsonElement display)
    {
        if (display.ValueKind != JsonValueKind.Object)
        {
            Children.Add(Body(Connected ? "This display is disconnected." : "Display controls require the Redlight engine."));
            return;
        }

        var selector = Value(display, "key");
        var capabilities = Field(status, "capabilities");
        var report = DisplayReport(selector);
        bool Supports(string feature) => report.ValueKind != JsonValueKind.Object || Truth(report, feature);
        var output = Card("Display output");
        output.Children.Add(Body($"Windows display mode · {DisplayMode(report)}"));
        output.Children.Add(Body($"Redlight output · {DisplayPath(report)}"));
        if (HdrProfileStatus(report) is { } profile)
            output.Children.Add(Body(profile));
        if (Value(report, "detail") is { Length: > 0 } detail)
            output.Children.Add(Body(detail));
        if (Value(report, "displayMode") is "hdr" or "advancedColor")
            output.Children.Add(Link("Open Windows display settings", "DisplayOutputWindowsSettings", "ms-settings:display"));

        var panel = Card("Display effects");
        if (Truth(capabilities, "perDisplayFilter"))
            panel.Children.Add(Switch("Enable Redlight on this display", "DisplayEnabled", Truth(display, "enabled"),
                on => new { command = "display", selector, value = on ? "on" : "off" }));
        if (Truth(capabilities, "perDisplayInvert") && Supports("supportsInvert"))
            panel.Children.Add(Switch("Invert colors on this display", "DisplayInvert", Truth(display, "inverted"),
                on => new { command = "invert", selector, value = on ? "on" : "off" }));

        if (Truth(capabilities, "perDisplayFilter"))
        {
            var overrides = Card("Per-display levels");
            overrides.Children.Add(Body("A custom level replaces the global setting on this display."));
            AddOverride(overrides, display, "Color", "color", Supports("supportsColor"));
            AddOverride(overrides, display, "White point", "whitepoint", Supports("supportsWhitepoint"));
            AddOverride(overrides, display, "Saturation", "saturation",
                Truth(capabilities, "saturation") && Supports("supportsSaturation"));
        }
        else
            panel.Children.Add(Body("The current Windows output cannot filter this display individually."));
    }

    private JsonElement DisplayReport(string? key) =>
        Items(status, "outputReports").FirstOrDefault(item =>
            string.Equals(Value(item, "key"), key, StringComparison.OrdinalIgnoreCase));

    private static string DisplayMode(JsonElement report) => Value(report, "displayMode") switch
    {
        "sdr" => "SDR",
        "hdr" => "HDR",
        "advancedColor" => "Advanced Color",
        _ => "Unknown",
    };

    private static string DisplayPath(JsonElement report)
    {
        var backend = Value(report, "backend");
        return Value(report, "state") switch
        {
            "active" => backend ?? "Active",
            "partial" => backend is null ? "Partially applied" : $"{backend} (partially applied)",
            "inactive" => "No effect active",
            "unsupported" => "Unavailable",
            "error" => backend is null ? "Output error" : $"{backend} (output error)",
            _ => "Awaiting engine status",
        };
    }

    private static string? HdrProfileStatus(JsonElement report) => Value(report, "profileState") switch
    {
        "available" => "HDR calibration · Ready",
        "active" => "HDR calibration · Active",
        "missing" => "HDR calibration · Baseline unavailable",
        "unsupported" => "HDR calibration · Unsupported",
        "error" => "HDR calibration · Error",
        _ => null,
    };

    private void AddOverride(StackPanel parent, JsonElement display, string label, string channel, bool supported)
    {
        var selector = Value(display, "key");
        var current = Number(display, $"{channel}Override");
        var fieldId = $"Display-{channel}-value";
        if (!supported)
        {
            parent.Children.Add(Body(current is null
                ? $"{label} is unavailable with this display output."
                : $"{label} override ({current:0}%) is saved and unavailable with this display output."));
            if (current is not null)
                parent.Children.Add(CommandButton("Use global", $"Display-{channel}-clear",
                    () => new { command = "displayOverride", selector, channel, value = (int?)null },
                    $"Use global {label.ToLowerInvariant()}", fieldId));
            return;
        }

        var field = Input($"{label} override (%)", fieldId,
            current?.ToString("0", CultureInfo.InvariantCulture) ?? "", "Global");
        object? SetOverride()
        {
            if (Percent(field.Text, 0, 100, out var value))
                return new { command = "displayOverride", selector, channel, value };

            Report($"Enter a whole-number {label.ToLowerInvariant()} level from 0 to 100.");
            return null;
        }

        parent.Children.Add(field);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(CommandButton("Set", $"Display-{channel}-set", SetOverride, $"Set {label.ToLowerInvariant()} override", fieldId));
        if (current is not null)
            row.Children.Add(CommandButton("Use global", $"Display-{channel}-clear",
                () => new { command = "displayOverride", selector, channel, value = (int?)null },
                $"Use global {label.ToLowerInvariant()}", fieldId));
        parent.Children.Add(row);
        BindEnter(field, SetOverride, fieldId);
    }

    private void BuildPresets()
    {
        var panel = Card("Preset slots");
        panel.Children.Add(Body("Apply a preset or overwrite its slot with the current levels. Auto uses these slots as its daylight stops."));
        foreach (var preset in Items(status, "presets"))
        {
            var id = Value(preset, "id");
            var name = Value(preset, "name") ?? id;
            if (id is null || name is null)
                continue;

            var color = Number(preset, "color");
            var whitepoint = Number(preset, "whitepoint");
            var active = Value(status, "activePreset") == id;
            panel.Children.Add(EmberControls.Label(active ? $"{name} (active)" : name, palette.Text, 14, true));
            panel.Children.Add(Body($"Color {color:0}% · White point {whitepoint:0}%"));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(CommandButton("Apply", $"Preset-{id}-apply",
                () => new { command = "preset", value = id }, $"Apply {name} preset"));
            var confirm = new StackPanel { Spacing = 6, Visibility = Microsoft.UI.Xaml.Visibility.Collapsed };
            var save = ActionButton("Overwrite…", $"Preset-{id}-edit",
                () => confirm.Visibility = Microsoft.UI.Xaml.Visibility.Visible, $"Overwrite {name} preset");
            row.Children.Add(save);
            panel.Children.Add(row);
            confirm.Children.Add(Body($"Overwrite {name} with the current color and white point?"));
            var write = EmberControls.Button(palette, "Overwrite", $"Preset-{id}-save", $"Confirm overwrite {name} preset");
            write.Click += async (_, _) =>
            {
                write.IsEnabled = false;
                try
                {
                    if (await Execute(new { command = "savePreset", value = id }))
                        confirm.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                }
                finally { write.IsEnabled = true; }
            };
            confirm.Children.Add(write);
            confirm.Children.Add(ActionButton("Cancel", $"Preset-{id}-cancel", () =>
            {
                confirm.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                save.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            }));
            panel.Children.Add(confirm);
        }
    }

    private static bool Percent(string text, int minimum, int maximum, out int result) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result) &&
        result >= minimum && result <= maximum;
}
