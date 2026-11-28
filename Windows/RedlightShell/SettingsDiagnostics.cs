using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace RedlightShell;

internal sealed partial class SettingsPage
{
    private void BuildDiagnostics()
    {
        var details = Card("Display backend");
        var lines = new List<string>
        {
            Connected ? "Redlight engine connected." : "Redlight engine disconnected.",
            $"Process architecture {RuntimeInformation.ProcessArchitecture}",
        };
        if (Value(status, "outputError") is { } outputError)
            lines.Add($"Display output error · {outputError}");
        if (Value(status, "settingsError") is { } settingsError)
            lines.Add($"Settings error · {settingsError}");

        if (Value(status, "outputPreferenceError") is { } preferenceError)
            lines.Add($"Output preference error · {preferenceError}");
        if (Value(status, "hotkeyError") is { } hotkeyError)
            lines.Add($"Shortcut error · {hotkeyError}");
        if (Value(status, "trayError") is { } trayError)
            lines.Add($"Notification area error · {trayError}");

        var capabilities = Field(status, "capabilities");
        if (capabilities.ValueKind == JsonValueKind.Object)
        {
            lines.Add(Availability("Per-display control", Truth(capabilities, "perDisplayFilter")));
            lines.Add(Availability("Per-display color inversion", Truth(capabilities, "perDisplayInvert")));
            lines.Add(Availability("Desktop-wide color transform", Truth(capabilities, "desktopWideColorTransform")));
            lines.Add(Availability("Saturation control", Truth(capabilities, "saturation")));
        }

        var reports = Items(status, "outputReports").ToArray();
        foreach (var display in Items(status, "displays"))
        {
            var report = reports.FirstOrDefault(item => Value(item, "key") == Value(display, "key"));
            var name = Value(display, "name") ?? "Display";
            var displayState = Truth(display, "enabled") ? "Enabled" : "Disabled";
            var backend = Value(report, "backend");
            lines.Add(backend is null ? $"{name} · {displayState}" : $"{name} · {displayState} · {backend}");
            if (Value(report, "detail") is { Length: > 0 } detail)
                lines.Add(detail);
        }

        foreach (var line in lines)
            details.Children.Add(Body(line));
        var copyFeedback = Body("");
        AutomationProperties.SetLiveSetting(copyFeedback, AutomationLiveSetting.Polite);
        Children.Add(ActionButton("Copy diagnostics", "CopyDiagnostics", () =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(string.Join(Environment.NewLine, lines));
                Clipboard.SetContent(data);
                Clipboard.Flush();
                Report(null);
                copyFeedback.Text = "Diagnostics copied.";
            }
            catch (COMException)
            {
                Report("Windows could not copy the diagnostics. Try again.");
            }
        }));
        Children.Add(copyFeedback);

        AddOutputPreferences();
        AddDesktopEffects();
        var windows = Card("Windows display settings");
        windows.Children.Add(Body("Windows Night light can add its own tint. Check the Windows display settings if the color looks different from the current Redlight settings."));
        windows.Children.Add(Link("Open Windows display settings", "WindowsDisplaySettings", "ms-settings:display"));
    }

    private void AddOutputPreferences()
    {
        if (Field(status, "outputPreferences").ValueKind != JsonValueKind.Object)
            return;

        var advanced = Card("Advanced display output");
        advanced.Children.Add(Body("SDR hardware gamma applies color through a compatible display driver. Redlight uses its standard overlay if hardware gamma is unavailable."));
        var preferences = Field(status, "outputPreferences");
        advanced.Children.Add(Switch("Prefer SDR hardware gamma", "PreferSdrGamma",
            Truth(preferences, "preferSdrGamma"), on => new { command = "outputPreferences", preferSdrGamma = on }));
        advanced.Children.Add(Body("Desktop-wide color applies inversion and saturation to the entire Windows desktop. Those effects cannot differ by display with this backend."));
        advanced.Children.Add(Switch("Allow desktop-wide color transforms", "AllowDesktopColorTransform",
            Truth(preferences, "allowDesktopColorTransform"),
            on => new { command = "outputPreferences", allowDesktopColorTransform = on }));
    }

    private void AddDesktopEffects()
    {
        var capabilities = Field(status, "capabilities");
        if (!Truth(capabilities, "desktopWideColorTransform"))
            return;

        var displays = Items(status, "displays").ToArray();
        if (displays.Length == 0)
            return;

        var desktop = Card("Desktop-wide effects");
        desktop.Children.Add(Body("All active displays must use SDR and matching inversion and saturation settings."));
        var invertedCount = displays.Count(display => Truth(display, "inverted"));
        if (invertedCount > 0 && invertedCount < displays.Length)
            desktop.Children.Add(Body("Inversion currently differs by display."));
        desktop.Children.Add(Switch("Invert every display", "DesktopInvert",
            invertedCount == displays.Length, on => new { command = "invert", selector = "all", value = on }));

        desktop.Children.Add(Switch("Enable desktop saturation", "DesktopSaturationEnabled",
            Truth(status, "saturationEnabled"), on => new { command = "saturationEnabled", value = on }));
        var current = Number(Field(status, "saturation"), "set") ?? 100;
        var field = Input("Desktop saturation (%)", "DesktopSaturation", current.ToString("0", CultureInfo.InvariantCulture));
        object? SetSaturation()
        {
            if (Percent(field.Text, 0, 100, out var value))
                return new { command = "saturation", value };

            Report("Enter a whole-number saturation level from 0 to 100.");
            return null;
        }
        desktop.Children.Add(field);
        desktop.Children.Add(CommandButton("Set saturation", "SetDesktopSaturation", SetSaturation));
        BindEnter(field, SetSaturation);
    }

    private static string Availability(string feature, bool available) =>
        $"{feature} · {(available ? "Available" : "Unavailable")}";

    private Button Link(string label, string id, string uri)
    {
        var button = EmberControls.Button(palette, label, id);
        button.Click += async (_, _) =>
        {
            try
            {
                if (!await Launcher.LaunchUriAsync(new Uri(uri)))
                    Report("Windows could not open the requested page.");
                else
                    Report(null);
            }
            catch (COMException)
            {
                Report("Windows could not open the requested page.");
            }
        };
        return button;
    }

    private void BuildAbout()
    {
        var about = Card("Redlight for Windows");
        about.Children.Add(Body("By Andrew Fitzgerald"));
        var version = Value(status, "version") ??
            typeof(Redlight.Updates.ReleaseChecker).Assembly.GetName().Version?.ToString(3);
        if (version is not null)
            about.Children.Add(Body($"Version {version}"));
        about.Children.Add(Body($"Process architecture {RuntimeInformation.ProcessArchitecture}"));
        about.Children.Add(Link("Redlight on GitHub", "OpenRedlightRepository", "https://github.com/andrewfitz/redlight"));
    }
}
