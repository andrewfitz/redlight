using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace RedlightShell;

internal sealed partial class SettingsPage
{
    private void AddSchedule(StackPanel parent, string title, string command, string suggested)
    {
        var saved = Value(status, command);
        var fieldId = $"{command}-time";
        var remembered = ShellPreferences.ScheduleDraft(command);
        var culture = CultureInfo.CurrentCulture;
        string DisplayTime(string value) => TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture)
            .ToString("t", culture);
        string? NormalizedTime(string value)
        {
            if (TimeOnly.TryParseExact(value.Trim(), "t", culture, DateTimeStyles.AllowWhiteSpaces, out var time) ||
                TimeOnly.TryParseExact(value.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
                return time.ToString("HH:mm", CultureInfo.InvariantCulture);
            return null;
        }

        var field = Input(title, fieldId, DisplayTime(saved ?? remembered ?? suggested), DisplayTime(suggested));
        var edited = false;
        async Task RememberTime(bool commit = false)
        {
            var normalized = NormalizedTime(field.Text);
            if ((!edited && !commit) || normalized is null || normalized == remembered)
                return;

            remembered = normalized;
            try
            {
                await ShellPreferences.RememberScheduleDraft(command, normalized);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                if (remembered == normalized)
                    remembered = null;
                if (IsLoaded)
                    Report("Windows could not remember the schedule time for the next visit.");
            }
        }
        field.LostFocus += async (_, _) => await RememberTime();
        field.Unloaded += async (_, _) => await RememberTime();
        field.Header = null;
        field.Width = 80;
        field.MinWidth = 0;
        field.MinHeight = 22;
        field.Padding = new Thickness(6, 1, 6, 1);
        field.FontSize = 13;
        field.Background = palette.Trough;
        field.BorderBrush = palette.Line;
        field.CornerRadius = new CornerRadius(6);
        field.VerticalAlignment = VerticalAlignment.Center;
        var timeHelp = $"Enter a time such as {DisplayTime(suggested)}.";
        ToolTipService.SetToolTip(field, timeHelp);
        AutomationProperties.SetHelpText(field, timeHelp);
        object? SetTime()
        {
            if (NormalizedTime(field.Text) is { } normalized)
            {
                _ = RememberTime(commit: true);
                return new { command, value = normalized };
            }

            Report(timeHelp);
            field.Focus(FocusState.Programmatic);
            return null;
        }

        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var set = CommandButton("Set", $"{command}-set", SetTime, $"Set {title.ToLowerInvariant()}", fieldId);
        MakeChip(set, prominent: true);
        void UpdateSet() => set.Visibility = saved is not null && NormalizedTime(field.Text) != saved
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateSet();
        field.TextChanged += (_, _) =>
        {
            edited = true;
            UpdateSet();
        };
        var toggle = SwitchControl(title, $"{command}-enabled", saved is not null, on =>
        {
            if (on)
                return SetTime();

            _ = RememberTime(commit: true);
            SaveDraft(DraftKey(fieldId), field.Text, DisplayTime(remembered ?? suggested));
            return new { command, value = "off" };
        }, fieldId);
        options.Children.Add(field);
        options.Children.Add(set);
        options.Children.Add(toggle);
        AddDividedRow(parent, LabeledRow(title, options));
        if (saved is not null && command == "wake" && Field(status, "effectiveWake").ValueKind == JsonValueKind.False)
            parent.Children.Add(Body("Clear by is inactive outside the hours between solar midnight and solar noon."));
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
        AddDividedRow(parent, toggle);
        if (enabled)
        {
            var summary = Items(learning, "summary").Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()).ToArray();
            var hasAnchors = Number(learning, "anchors") > 0;
            var chartCount = 0;
            if (hasAnchors)
            {
                foreach (var (property, label) in new[] { ("colorShape", "Color temp"), ("whitepointShape", "White point") })
                {
                    var description = summary.FirstOrDefault(text => text?.StartsWith(label, StringComparison.Ordinal) == true)
                        ?? "So far your settings match Auto's own.";
                    if (LearningChart(Field(learning, property), property, label, description) is { } chart)
                    {
                        parent.Children.Add(chart);
                        chartCount++;
                    }
                }
            }
            if (chartCount == 0)
            {
                var description = Body(summary.Length > 0 ? string.Join("\n", summary) : hasAnchors
                    ? "So far your settings match Auto's own."
                    : "Nothing learned yet. Adjust the sliders in Auto and it learns how you like them.");
                description.FontSize = 11;
                description.Margin = new Thickness(0, 2, 0, 8);
                parent.Children.Add(description);
            }
            if (hasAnchors)
            {
                var confirm = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
                Button? showConfirm = null;
                showConfirm = ActionButton("Reset learning", "LearningReset", () =>
                {
                    showConfirm!.Visibility = Visibility.Collapsed;
                    confirm.Visibility = Visibility.Visible;
                    if (FocusManager.FindFirstFocusableElement(confirm) is Control first)
                        first.Focus(FocusState.Programmatic);
                });
                MakeChip(showConfirm);
                showConfirm.Margin = new Thickness(0, 0, 0, 6);
                confirm.Children.Add(Body("Reset what Redlight learned on both sliders? Your limits are kept. You can restore the saved learning backup here."));
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var cancel = ActionButton("Cancel", "LearningCancelReset", () =>
                {
                    confirm.Visibility = Visibility.Collapsed;
                    showConfirm.Visibility = Visibility.Visible;
                    showConfirm.Focus(FocusState.Programmatic);
                });
                MakeChip(cancel);
                var reset = CommandButton("Reset both sliders", "LearningConfirmReset",
                    () => new { command = "learn", value = "reset" });
                MakeChip(reset, prominent: true);
                actions.Children.Add(cancel);
                actions.Children.Add(reset);
                confirm.Children.Add(actions);
                confirm.Margin = new Thickness(0, 0, 0, 6);
                parent.Children.Add(showConfirm);
                parent.Children.Add(confirm);
            }
        }
        if (Number(learning, "backups") > 0)
            parent.Children.Add(CommandButton("Restore last learning backup", "LearningRestore",
                () => new { command = "learn", value = "restore" }));
    }

    private FrameworkElement? LearningChart(JsonElement shape, string id, string label, string description)
    {
        var learned = Items(shape, "learned").Select(item => item.GetDouble()).ToArray();
        var plain = Items(shape, "plain").Select(item => item.GetDouble()).ToArray();
        var known = Items(shape, "known").Select(item => item.GetBoolean()).ToArray();
        if (learned.Length < 2 || plain.Length != learned.Length || known.Length != learned.Length)
            return null;

        var canvas = new Canvas { Height = 40, IsHitTestVisible = false };
        canvas.SizeChanged += (_, args) =>
        {
            canvas.Children.Clear();
            Point Sample(int index, double value) => new(
                3 + index * Math.Max(0, args.NewSize.Width - 6) / (learned.Length - 1),
                3 + (1 - Math.Clamp(value, 0, 1)) * 34);
            void DrawLine(double[] values, bool baseline)
            {
                var line = new Polyline { Stroke = baseline ? palette.Tertiary : palette.Muted,
                    StrokeThickness = baseline ? 1 : 1.5 };
                if (baseline)
                    line.StrokeDashArray = new DoubleCollection { 2, 3 };
                var points = new PointCollection();
                for (var i = 0; i < values.Length; i++)
                    points.Add(Sample(i, values[i]));
                line.Points = points;
                canvas.Children.Add(line);
            }
            DrawLine(plain, true);
            DrawLine(learned, false);
            for (var i = 0; i < known.Length; i++)
            {
                var point = Sample(i, learned[i]);
                var dot = new Ellipse { Width = 4, Height = 4, StrokeThickness = 1,
                    Stroke = known[i] ? palette.Muted : palette.Tertiary,
                    Fill = known[i] ? palette.Muted : palette.Surface };
                Canvas.SetLeft(dot, point.X - 2);
                Canvas.SetTop(dot, point.Y - 2);
                canvas.Children.Add(dot);
            }
        };
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var title = EmberControls.Label(label, palette.Tertiary, 11);
        title.VerticalAlignment = VerticalAlignment.Center;
        EmberControls.Column(row, title, 0);
        EmberControls.Column(row, canvas, 1);
        AutomationProperties.SetAccessibilityView(title, AccessibilityView.Raw);
        var chart = new LearningChartPanel();
        chart.Children.Add(row);
        AutomationProperties.SetName(chart, $"{label} through the day. {description}");
        AutomationProperties.SetAutomationId(chart, $"LearningChart-{id}");
        ToolTipService.SetToolTip(chart, description);
        return chart;
    }

    private sealed class LearningChartPanel : StackPanel
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new ChartPeer(this);

        private sealed class ChartPeer(LearningChartPanel owner) : FrameworkElementAutomationPeer(owner)
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
            protected override string GetClassNameCore() => nameof(LearningChartPanel);
            protected override bool IsContentElementCore() => true;
            protected override bool IsControlElementCore() => true;
        }
    }

    private static readonly string[] LocationFields = ["LocationSource", "Latitude", "Longitude", "LocationError"];

    private void AddLocation(StackPanel parent)
    {
        var source = Value(status, "locationSource")?.ToLowerInvariant();
        var manual = source == "manual";
        var selected = drafts.TryGetValue(DraftKey("LocationSource"), out var draft) && draft is int preference
            ? preference : manual ? 1 : 0;
        var panel = new StackPanel { Spacing = 8 };
        var sourceLabel = EmberControls.Label("Now using", palette.Muted, 12);
        var (sourceTitle, sourceHelp) = source switch
        {
            "manual" => ("Manual", "Auto follows the coordinates you entered."),
            "timezone" => ("Time zone", "Auto estimates your location from the Windows time zone."),
            "auto" when Truth(status, "deviceLocationCached") =>
                ("Last known", "Auto uses the location saved from a previous Windows reading."),
            _ => ("Automatic", "Auto uses your Windows location."),
        };
        var current = EmberControls.Label(sourceTitle, palette.Text, 12);
        current.HorizontalAlignment = HorizontalAlignment.Right;
        var sourceRow = new Grid { MinHeight = 15 };
        ToolTipService.SetToolTip(sourceRow, sourceHelp);
        sourceRow.Children.Add(sourceLabel);
        sourceRow.Children.Add(current);
        panel.Children.Add(sourceRow);

        var segments = new SettingsSegments(palette, "LocationSource",
            [("Automatic", "Automatic"), ("Coordinates", "Coordinates")], selected, 24);
        panel.Children.Add(segments);

        var coordinates = new Grid
        {
            ColumnSpacing = 6,
            Visibility = selected == 1 ? Visibility.Visible : Visibility.Collapsed,
        };
        coordinates.ColumnDefinitions.Add(new ColumnDefinition());
        coordinates.ColumnDefinitions.Add(new ColumnDefinition());
        coordinates.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        TextBox CoordinateInput(string label, string id, string key)
        {
            var input = Input(label, id, CoordinateText(key), id);
            input.Header = null;
            input.MinWidth = 0;
            input.MinHeight = 24;
            input.Padding = new Thickness(6, 2, 6, 2);
            input.FontSize = 13;
            input.Background = palette.Strong;
            input.BorderBrush = palette.Line;
            input.CornerRadius = new CornerRadius(7);
            return input;
        }

        var latitude = CoordinateInput("Latitude (−90 to 90)", "Latitude", "latitude");
        var longitude = CoordinateInput("Longitude (−180 to 180)", "Longitude", "longitude");
        var validation = Body("");
        validation.FontSize = 11;
        validation.Visibility = Visibility.Collapsed;
        validation.Foreground = palette.Warning;
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
        var validationKey = DraftKey("LocationError");
        void ShowValidation(string text)
        {
            SaveDraft(validationKey, text, "");
            var changed = EmberControls.SetLiveText(validation, text);
            validation.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            EmberControls.RaiseLiveRegion(validation, changed && text.Length > 0);
        }
        if (drafts.TryGetValue(validationKey, out var priorError) && priorError is string text)
            ShowValidation(text);

        object? SetCoordinates()
        {
            if (!ReadCoordinate(latitude.Text, 90, out var lat))
            {
                ShowValidation("Latitude must be a number from −90 to 90.");
                return null;
            }
            if (!ReadCoordinate(longitude.Text, 180, out var lon))
            {
                ShowValidation("Longitude must be a number from −180 to 180.");
                return null;
            }
            ShowValidation("");
            return new { command = "location", value = "manual", latitude = lat, longitude = lon };
        }

        var set = CommandButton("Set", "SetCoordinates", SetCoordinates, "Set manual location", LocationFields);
        MakeChip(set, prominent: true);
        EmberControls.Column(coordinates, latitude, 0);
        EmberControls.Column(coordinates, longitude, 1);
        EmberControls.Column(coordinates, set, 2);

        BindEnter(latitude, SetCoordinates, LocationFields);
        BindEnter(longitude, SetCoordinates, LocationFields);
        panel.Children.Add(coordinates);
        panel.Children.Add(validation);
        segments.Selected += async index =>
        {
            ShowValidation("");
            Report(null);
            if (index == 1)
            {
                SaveDraft(DraftKey("LocationSource"), index, manual ? 1 : 0);
                segments.Select(1);
                coordinates.Visibility = Visibility.Visible;
                return;
            }

            if (manual)
            {
                segments.SetEnabled(false);
                try
                {
                    if (!await Execute(new { command = "location", value = "automatic" }, LocationFields))
                        return;
                }
                finally { segments.SetEnabled(true); }
            }
            else
            {
                latitude.Text = CoordinateText("latitude");
                longitude.Text = CoordinateText("longitude");
                foreach (var field in LocationFields)
                    drafts.Remove(DraftKey(field));
            }
            segments.Select(0);
            coordinates.Visibility = Visibility.Collapsed;
        };
        latitude.TextChanged += (_, _) => { if (validation.Visibility == Visibility.Visible) ShowValidation(""); };
        longitude.TextChanged += (_, _) => { if (validation.Visibility == Visibility.Visible) ShowValidation(""); };
        parent.Children.Add(panel);
    }

    private void BuildLocation()
    {
        if (!Connected)
        {
            Children.Add(Body("Connect to the Redlight engine to change location settings."));
            return;
        }
        AddLocation(Card("Location for Auto", compact: true, verticalPadding: 10));
        var windows = Card("Windows location services");
        windows.Children.Add(Body(Value(status, "locationSource")?.ToLowerInvariant() switch
        {
            "manual" => "Auto uses your saved coordinates.",
            "auto" when Truth(status, "deviceLocationCached") =>
                "Auto uses the location saved from a previous Windows reading.",
            "auto" => "Auto uses your Windows location.",
            _ => "Auto estimates your location from the Windows time zone.",
        }));
        if (Truth(status, "deviceLocationEnabled"))
            windows.Children.Add(CommandButton("Use the time-zone estimate", "SetAutomaticLocation",
                () => new { command = "location", value = "timezone" }, savedFields: LocationFields));
        var device = EmberControls.Button(palette, "Use Windows location", "UseWindowsLocation");
        device.Click += async (_, _) =>
        {
            var locationRevision = Value(status, "locationRevision");
            if (locationRevision is null)
            {
                Report("Reconnect to Redlight before using Windows location.");
                return;
            }
            device.IsEnabled = false;
            Report(null);
            try
            {
                await RunExternalDialog(async () =>
                {
                    var result = await DeviceLocation.ReadAsync();
                    if (result is { Latitude: double lat, Longitude: double lon, AcquiredAt: DateTimeOffset acquiredAt })
                        await Execute(new { command = "location", value = "device", latitude = lat, longitude = lon,
                            locationRevision, acquiredAt }, LocationFields);
                    else
                        Report(result.Error ?? "Windows could not determine your location.");
                });
            }
            finally { device.IsEnabled = true; }
        };
        windows.Children.Add(device);
        windows.Children.Add(Link("Open Windows location permissions", "WindowsLocationPrivacy", "ms-settings:privacy-location"));
    }

    private string CoordinateText(string field) =>
        (Number(status, field) ?? Number(Field(status, "effectiveLocation"), field))?.ToString("0.####", CultureInfo.CurrentCulture) ?? "";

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
