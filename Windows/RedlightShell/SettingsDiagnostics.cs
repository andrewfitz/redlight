using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Redlight.Client;
using Windows.System;

namespace RedlightShell;

internal sealed partial class SettingsPage
{
    private string? fluxDiagnostic;
    private bool checkingFlux;

    private void BuildDiagnostics()
    {
        var details = Card("Display backend");
        var lines = new List<string>
        {
            Connected ? "Redlight engine connected." : "Redlight engine disconnected.",
            $"Version {ProductVersion.Describe(typeof(SettingsPage).Assembly)}",
            $"Windows {Environment.OSVersion.Version} · {RuntimeInformation.OSArchitecture}",
            $"Process architecture {RuntimeInformation.ProcessArchitecture}",
        };
        if (Value(status, "outputError") is { } outputError)
            lines.Add($"Display output error · {outputError}");
        if (Value(status, "autoError") is { } autoError)
            lines.Add($"Auto error · {autoError}");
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

        lines.Add("Kelvin describes the requested Redlight color. Layered overlay opacity can limit the warmth shown on screen.");
        foreach (var display in Items(status, "displays"))
        {
            var report = DisplayReport(Value(display, "key"));
            var name = Value(display, "name") ?? "Display";
            var displayState = Truth(display, "enabled") ? "Enabled" : "Disabled";
            lines.Add($"{name} · {DisplayMode(report)} · {displayState} · {DisplayPath(report)}");
            if (HdrProfileStatus(report) is { } profile)
                lines.Add(profile);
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
                data.SetText(string.Join(Environment.NewLine,
                    lines.Append(fluxDiagnostic ?? "f.lux process · Check available in Troubleshooting.")
                        .Append("Windows Night light and vendor warmer status · Check in their own settings.")));
                Clipboard.SetContent(data);
                Clipboard.Flush();
                Report(null);
                copyFeedback.Text = "Diagnostics copied.";
                EmberControls.RaiseLiveRegion(copyFeedback);
            }
            catch (COMException)
            {
                Report("Windows could not copy the diagnostics. Try again.");
            }
        }));
        Children.Add(copyFeedback);

        var openLog = EmberControls.Button(palette, "Open engine log", "OpenHostLog");
        openLog.Click += async (_, _) =>
        {
            openLog.IsEnabled = false;
            try
            {
                var path = Path.Combine(ProductProfile.SettingsDirectory, "host-error.log");
                var file = await StorageFile.GetFileFromPathAsync(path);
                if (!await Launcher.LaunchFileAsync(file))
                    Report("Windows could not open the Redlight engine log.");
            }
            catch (FileNotFoundException)
            {
                Report("Redlight has not written an engine log.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException)
            {
                Report("Windows could not open the Redlight engine log.");
            }
            finally { openLog.IsEnabled = true; }
        };
        Children.Add(openLog);

        AddOutputPreferences();
        AddDesktopEffects();
        AddOtherColorEffects();
    }

    private void AddOtherColorEffects()
    {
        var effects = Card("Other color effects");
        effects.Children.Add(Body("Windows Night light, f.lux, and graphics or monitor utilities can change the color you see when Redlight is active."));
        effects.Children.Add(Body("Check Night light and vendor warmers in their own settings."));
        effects.Children.Add(Link("Open Night light settings", "WindowsNightLightSettings", "ms-settings:nightlight"));
        effects.Children.Add(Link("Open Windows display settings", "WindowsDisplaySettings", "ms-settings:display"));

        var check = EmberControls.Button(palette, "Check for f.lux", "CheckFlux");
        check.IsEnabled = !checkingFlux;
        var result = Body(fluxDiagnostic ?? "");
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        check.Click += async (_, _) =>
        {
            checkingFlux = true;
            check.IsEnabled = false;
            try
            {
                fluxDiagnostic = await Task.Run(CheckFluxProcess);
                result.Text = fluxDiagnostic;
                EmberControls.RaiseLiveRegion(result);
            }
            finally
            {
                checkingFlux = false;
                check.IsEnabled = true;
                if (!result.IsLoaded && section == "diagnostics")
                {
                    lastView = null;
                    Render();
                }
            }
        };
        effects.Children.Add(check);
        effects.Children.Add(result);
    }

    private static string CheckFluxProcess()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            var session = current.SessionId;
            var matches = Process.GetProcessesByName("flux");
            try
            {
                return matches.Any(process => process.SessionId == session)
                    ? "f.lux process found in this Windows session. Check f.lux to see whether its tint is active."
                    : "No f.lux process found in this Windows session.";
            }
            finally
            {
                foreach (var process in matches)
                    process.Dispose();
            }
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return "Redlight could not check for f.lux. Check its notification area icon.";
        }
    }

    private void AddOutputPreferences()
    {
        var preferences = Field(status, "outputPreferences");
        if (preferences.ValueKind != JsonValueKind.Object)
            return;

        var advanced = Card("Advanced display output");
        var compositorPreference = Field(preferences, "useMonitorCompositor").ValueKind;
        var hasCompositorSetting = compositorPreference != JsonValueKind.Undefined;
        var compositorAllowed = hasCompositorSetting && compositorPreference != JsonValueKind.False;
        var gammaEnabled = Truth(preferences, "preferSdrGamma");
        var desktopTransformEnabled = Truth(preferences, "allowDesktopColorTransform");
        if (hasCompositorSetting)
        {
            advanced.Children.Add(Body("Automatic output selects a backend based on each display mode and the active effects."));
            advanced.Children.Add(Switch("Always use the compositor on supported displays", "UseMonitorCompositor",
                compositorPreference == JsonValueKind.True,
                on => new { command = "outputPreferences", useMonitorCompositor = on ? (bool?)true : null }));
            if (!compositorAllowed)
                advanced.Children.Add(CommandButton("Restore automatic compositor use", "UseAutomaticCompositor",
                    () => new { command = "outputPreferences", useMonitorCompositor = (bool?)null }));
            if (Field(preferences, "excludeCompositorFromCapture").ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                advanced.Children.Add(Switch("Hide the display filter from supported captures", "ExcludeCompositorFromCapture",
                    Truth(preferences, "excludeCompositorFromCapture"),
                    on => new { command = "outputPreferences", excludeCompositorFromCapture = on }));
                advanced.Children.Add(Body("Applies to the standard overlay and per-display compositor. Results depend on the capture app and graphics driver."));
            }
        }
        advanced.Children.Add(Body("SDR hardware gamma applies color through a compatible display driver. If the driver declines, Redlight checks whether it can filter the entire desktop."));
        advanced.Children.Add(Switch("Prefer SDR hardware gamma", "PreferSdrGamma",
            gammaEnabled, on => new { command = "outputPreferences", preferSdrGamma = on }));
        advanced.Children.Add(Body("Desktop-wide color includes Start, Search and Quick Settings. It supports warmth, white point, saturation and inversion when all active displays use SDR and share the same settings."));
        advanced.Children.Add(Switch("Allow desktop-wide color transforms", "AllowDesktopColorTransform",
            desktopTransformEnabled,
            on => new { command = "outputPreferences", allowDesktopColorTransform = on }));
        if (compositorAllowed || gammaEnabled || desktopTransformEnabled)
            advanced.Children.Add(CommandButton("Use layered tint only", "UseLayeredTintOnly",
                () => hasCompositorSetting
                    ? (object)new { command = "outputPreferences", useMonitorCompositor = false, preferSdrGamma = false, allowDesktopColorTransform = false }
                    : new { command = "outputPreferences", preferSdrGamma = false, allowDesktopColorTransform = false }));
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
        desktop.Children.Add(Body("All active displays must use SDR and matching color, white point, saturation and inversion settings."));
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
        desktop.Children.Add(CommandButton("Set saturation", "SetDesktopSaturation", SetSaturation, savedFields: ["DesktopSaturation"]));
        BindEnter(field, SetSaturation, "DesktopSaturation");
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
        var about = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Stretch };
        about.Children.Add(new Image
        {
            Source = new BitmapImage(new Uri("ms-appx:///Redlight.ico")),
            Width = 72,
            Height = 72,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0),
        });

        TextBlock Centered(string text, Microsoft.UI.Xaml.Media.Brush brush, double size, bool bold = false)
        {
            var label = EmberControls.Label(text, brush, size, bold);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            return label;
        }

        about.Children.Add(Centered("Redlight", palette.Text, 22, bold: true));
        about.Children.Add(Centered("by Andrew Fitzgerald", palette.Muted, 12));
        var version = ProductVersion.Describe(typeof(SettingsPage).Assembly);
        about.Children.Add(Centered($"Version {version}", palette.Muted, 11));
        var repository = Link("github.com/andrewfitz/redlight", "OpenRedlightRepository",
            "https://github.com/andrewfitz/redlight");
        repository.Background = Transparent;
        repository.Foreground = palette.Muted;
        repository.HorizontalAlignment = HorizontalAlignment.Center;
        repository.Margin = new Thickness(0, 1, 0, 6);
        about.Children.Add(repository);
        var releases = Link("Version history", "OpenVersionHistory", "https://github.com/andrewfitz/redlight/releases");
        releases.HorizontalAlignment = HorizontalAlignment.Center;
        about.Children.Add(releases);
        Children.Add(about);
    }
}
