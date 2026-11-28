using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace RedlightShell;

internal sealed partial class SettingsPage
{
    private void AddSchedule(StackPanel parent, string title, string command, string suggested)
    {
        var saved = Value(status, command);
        var fieldId = $"{command}-time";
        var field = Input($"{title} (24-hour time)", fieldId, saved ?? suggested, "HH:mm");
        object? SetTime()
        {
            if (TimeOnly.TryParseExact(field.Text.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time))
                return new { command, value = time.ToString("HH:mm", CultureInfo.InvariantCulture) };

            Report("Enter a time such as 07:00 or 22:30.");
            field.Focus(FocusState.Programmatic);
            return null;
        }

        parent.Children.Add(field);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(CommandButton("Set", $"{command}-set", SetTime, $"Set {title.ToLowerInvariant()}", fieldId));
        if (saved is not null)
            buttons.Children.Add(CommandButton("Turn off", $"{command}-off",
                () => new { command, value = "off" }, $"Turn off {title.ToLowerInvariant()}", fieldId));
        else
            buttons.Children.Add(Body("Off"));
        parent.Children.Add(buttons);
        BindEnter(field, SetTime, fieldId);
    }

    private void AddLearning(StackPanel parent)
    {
        var learning = Field(status, "learning");
        if (learning.ValueKind != JsonValueKind.Object)
            return;

        var enabled = Truth(learning, "enabled");
        var toggle = Switch("Learn my adjustments", "LearningEnabled", enabled,
            on => new { command = "learn", value = on ? "on" : "off" });
        ToolTipService.SetToolTip(toggle, "Auto learns how you set the sliders at different times of day.");
        parent.Children.Add(toggle);
        if (enabled)
        {
            var summary = Items(learning, "summary").Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()).ToArray();
            parent.Children.Add(Body(summary.Length == 0
                ? "Adjust the sliders in Auto to teach Redlight your preferences."
                : string.Join("\n", summary)));
            if (Number(learning, "anchors") > 0)
            {
                var confirm = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
                var showConfirm = ActionButton("Reset learning", "LearningReset", () => confirm.Visibility = Visibility.Visible);
                confirm.Children.Add(Body("Reset what Redlight learned on both sliders? Your limits are kept."));
                confirm.Children.Add(CommandButton("Reset both sliders", "LearningConfirmReset",
                    () => new { command = "learn", value = "reset" }));
                confirm.Children.Add(ActionButton("Cancel", "LearningCancelReset", () =>
                {
                    confirm.Visibility = Visibility.Collapsed;
                    showConfirm.Focus(FocusState.Programmatic);
                }));
                parent.Children.Add(showConfirm);
                parent.Children.Add(confirm);
            }
        }
        if (Number(learning, "backups") > 0)
            parent.Children.Add(CommandButton("Restore last learning backup", "LearningRestore",
                () => new { command = "learn", value = "restore" }));
    }

    private void BuildLocation()
    {
        var panel = Card("Source");
        var source = Value(status, "locationSource");
        var usesWindowsLocation = Truth(status, "deviceLocationEnabled");
        var manual = source?.Equals("manual", StringComparison.OrdinalIgnoreCase) == true;
        panel.Children.Add(Body(source?.ToLowerInvariant() switch
        {
            "manual" => "Auto uses your saved coordinates.",
            "auto" or "locationservices" or "windows" or "system" or "device" => "Auto uses the last location provided by Windows.",
            "timezone" => "Auto estimates your location from the Windows time zone.",
            _ => "Location is unavailable.",
        }));
        if (!Connected)
            return;

        string[] locationFields = ["LocationSource", "Latitude", "Longitude"];
        var mode = Choice("Location source", "LocationSource", ["Automatic", "Coordinates"], manual ? 1 : 0, draft: true);
        panel.Children.Add(mode);
        var coordinates = new StackPanel { Spacing = 8, Visibility = manual ? Visibility.Visible : Visibility.Collapsed };
        var latitude = Input("Latitude (−90 to 90)", "Latitude", CoordinateText("latitude"));
        var longitude = Input("Longitude (−180 to 180)", "Longitude", CoordinateText("longitude"));
        object? SetCoordinates()
        {
            if (!ReadCoordinate(latitude.Text, 90, out var lat) || !ReadCoordinate(longitude.Text, 180, out var lon))
            {
                Report("Enter latitude from −90 to 90 and longitude from −180 to 180.");
                return null;
            }
            return new { command = "location", value = "manual", latitude = lat, longitude = lon };
        }

        coordinates.Children.Add(latitude);
        coordinates.Children.Add(longitude);
        coordinates.Children.Add(CommandButton("Set coordinates", "SetCoordinates", SetCoordinates, savedFields: locationFields));
        BindEnter(latitude, SetCoordinates, locationFields);
        BindEnter(longitude, SetCoordinates, locationFields);
        panel.Children.Add(coordinates);
        var automatic = CommandButton("Use the time-zone estimate", "SetAutomaticLocation",
            () => new { command = "location", value = "timezone" }, savedFields: locationFields);
        automatic.Visibility = !manual && usesWindowsLocation ? Visibility.Visible : Visibility.Collapsed;
        panel.Children.Add(automatic);
        var windows = Card("Windows location services");
        var device = EmberControls.Button(palette, "Use Windows location", "UseWindowsLocation");
        device.Click += async (_, _) =>
        {
            device.IsEnabled = false;
            Report(null);
            try
            {
                var result = await DeviceLocation.ReadAsync();
                if (result.Latitude is double lat && result.Longitude is double lon)
                    await Execute(new { command = "location", value = "device", latitude = lat, longitude = lon }, locationFields);
                else
                    Report(result.Error ?? "Windows could not determine your location.");
            }
            finally { device.IsEnabled = true; }
        };
        windows.Children.Add(device);
        windows.Children.Add(Link("Open Windows location permissions", "WindowsLocationPrivacy", "ms-settings:privacy-location"));
        mode.SelectionChanged += (_, _) =>
        {
            if (!restoringChoices)
                Report(null);
            coordinates.Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            automatic.Visibility = mode.SelectedIndex == 0 && (manual || usesWindowsLocation)
                ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    private string CoordinateText(string field) =>
        Number(status, field)?.ToString("G", CultureInfo.CurrentCulture) ?? "";

    private static bool ReadCoordinate(string value, double limit, out double coordinate) =>
        (double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out coordinate) ||
         double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out coordinate)) &&
        double.IsFinite(coordinate) && Math.Abs(coordinate) <= limit;

    private void BindEnter(TextBox input, Func<object?> command, params string[] savedFields)
    {
        var submitting = false;
        input.KeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || submitting)
                return;

            args.Handled = true;
            var request = command();
            if (request is null)
                return;

            submitting = true;
            try { await Execute(request, savedFields); }
            finally { submitting = false; }
        };
    }
}
