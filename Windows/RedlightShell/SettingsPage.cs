using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace RedlightShell;

internal sealed partial class SettingsPage : StackPanel
{
    private readonly EmberPalette palette;
    private readonly Func<object, Task<bool>> send;
    private readonly Action back;
    private readonly string? displayKey;
    private readonly Microsoft.UI.WindowId? owner;
    private JsonElement status;
    private string section = "";
    private bool openedFromControls;
    private string? lastView;
    private string? message;
    private InfoBar? error;
    private TextBlock? foregroundLabel;
    private Button? useForeground;

    public SettingsPage(EmberPalette palette, Func<object, Task<bool>> send, Action back, string? displayKey = null,
        Microsoft.UI.WindowId? owner = null)
    {
        this.palette = palette;
        this.send = send;
        this.back = back;
        this.displayKey = displayKey;
        this.owner = owner;
        Spacing = 12;
        KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Escape)
            {
                args.Handled = true;
                NavigateBack();
            }
        };
        Render();
    }

    public void Update(JsonElement snapshot)
    {
        status = snapshot.ValueKind == JsonValueKind.Object ? snapshot : default;
        Render();
        UpdateForeground();
    }

    public void ShowSection(string key, bool direct = false)
    {
        if (section == key)
            return;

        section = key;
        openedFromControls = direct;
        message = null;
        Render(moveFocus: true);
    }

    private void Render(bool moveFocus = false)
    {
        var display = displayKey is null ? default
            : Items(status, "displays").FirstOrDefault(item => Value(item, "key") == displayKey);
        var view = displayKey is not null
            ? Fingerprint(display, "key", "name", "enabled", "inverted", "colorOverride", "whitepointOverride", "saturationOverride")
                + Fingerprint(DisplayReport(displayKey), "supportsColor", "supportsWhitepoint", "supportsInvert", "supportsSaturation")
                + Fingerprint(status, "capabilities")
            : section switch
            {
                "location" => Fingerprint(status, "latitude", "longitude", "locationSource", "deviceLocationEnabled"),
                "rules" => string.Join("\n", Items(status, "appRules").Select(item => Fingerprint(item, "bundleID", "rule")))
                    + Fingerprint(status, "capabilities"),
                "presets" => Fingerprint(status, "presets", "activePreset"),
                "shortcuts" => Fingerprint(status, "hotkeys", "hotkeyFailures", "hotkeyError"),
                "diagnostics" => Fingerprint(status, "outputError", "settingsError", "capabilities", "displays",
                    "outputPreferences", "outputReports", "outputPreferenceError", "hotkeyError", "trayError", "saturationEnabled")
                    + Fingerprint(Field(status, "saturation"), "set"),
                "about" => Fingerprint(status, "version", "canUpdate"),
                _ => Fingerprint(status, "bedtime", "wake", "learning", "login"),
            };
        var key = $"{section}:{status.ValueKind}:{view}";
        if (lastView == key)
            return;

        lastView = key;
        Children.Clear();
        foregroundLabel = null;
        useForeground = null;

        var title = displayKey is not null
            ? Value(display, "name") ?? "Display"
            : section switch
            {
                "location" => "Location for Auto",
                "rules" => "App rules",
                "presets" => "Presets",
                "shortcuts" => "Keyboard shortcuts",
                "diagnostics" => "Troubleshooting",
                "about" => "About Redlight",
                _ => "Settings",
            };
        var headingRow = new Grid { ColumnSpacing = 8 };
        headingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headingRow.ColumnDefinitions.Add(new ColumnDefinition());
        var backButton = ActionButton("←", "SettingsBack", NavigateBack,
            section == "" || openedFromControls ? "Back to controls" : "Back to settings");
        var heading = EmberControls.Label(title, palette.Text, 19, true);
        heading.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        EmberControls.Column(headingRow, backButton, 0);
        EmberControls.Column(headingRow, heading, 1);
        Children.Add(headingRow);

        error = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            IsClosable = false,
            IsOpen = message is not null,
            Message = message ?? "",
        };
        AutomationProperties.SetAutomationId(error, "SettingsError");
        Children.Add(error);

        if (displayKey is not null)
            BuildDisplay(display);
        else
        {
            switch (section)
            {
                case "location": BuildLocation(); break;
                case "rules": BuildRules(); break;
                case "presets": BuildPresets(); break;
                case "shortcuts": BuildShortcuts(); break;
                case "diagnostics": BuildDiagnostics(); break;
                case "about": BuildAbout(); break;
                default: BuildSettings(); break;
            }
        }

        if (moveFocus)
            DispatcherQueue.TryEnqueue(() => backButton.Focus(FocusState.Programmatic));
    }

    private void NavigateBack()
    {
        if (section == "" || openedFromControls)
            back();
        else
            ShowSection("");
    }

    private bool Connected => status.ValueKind == JsonValueKind.Object;

    private void BuildSettings()
    {
        if (Connected)
        {
            var schedule = Card("Auto");
            AddSchedule(schedule, "Deepest by", "bedtime", "22:30");
            AddSchedule(schedule, "Clear by", "wake", "07:00");
            AddLearning(schedule);
            ActionLink("Location for Auto", "location");
        }
        else
            Children.Add(Body("Connect to the Redlight engine to change display and schedule settings."));

        var general = Card("General");
        var units = Choice("Color temperature units", "TemperatureUnits", ["Percent", "Kelvin"],
            ShellPreferences.UseKelvin ? 1 : 0);
        units.SelectionChanged += (_, _) =>
        {
            if (units.SelectedIndex < 0 || (units.SelectedIndex == 1) == ShellPreferences.UseKelvin)
                return;
            try
            {
                ShellPreferences.SetUseKelvin(units.SelectedIndex == 1);
                Report(null);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
            {
                Report("Windows could not save the color temperature units.");
                units.SelectedIndex = ShellPreferences.UseKelvin ? 1 : 0;
            }
        };
        general.Children.Add(units);
        general.Children.Add(Body("Kelvin is available for displays with a calibrated temperature scale."));
        if (Connected)
        {
            var login = Field(status, "login");
            if (Redlight.Client.ProductProfile.IsDefault && login.ValueKind == JsonValueKind.Object)
            {
                general.Children.Add(Switch("Launch at login", "LaunchAtLogin", Truth(login, "enabled"),
                    on => new { command = "login", value = on }));
                if (Truth(login, "requiresApproval"))
                    general.Children.Add(Link("Open Windows startup apps", "StartupApps", "ms-settings:startupapps"));
            }
            ActionLink("Keyboard shortcuts", "shortcuts");
            ActionLink("App rules", "rules");
            ActionLink("Presets", "presets");
        }
        ActionLink("Troubleshooting", "diagnostics");
        ActionLink("About Redlight", "about");
        AddUpdateControls(this);
        if (Connected)
            Children.Add(CommandButton("Quit Redlight", "QuitRedlight", () => new { command = "quit" }));
    }

    private void ActionLink(string label, string key) =>
        Children.Add(ActionButton(label, $"Settings-{key}", () => ShowSection(key)));

    private StackPanel Card(string title)
    {
        var label = EmberControls.Label(title, palette.Muted, 12, true);
        AutomationProperties.SetHeadingLevel(label, AutomationHeadingLevel.Level2);
        Children.Add(label);
        var panel = new StackPanel { Spacing = 10 };
        Children.Add(new Border
        {
            Background = palette.Surface,
            BorderBrush = palette.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12),
            Child = panel,
        });
        return panel;
    }

    private TextBlock Body(string text)
    {
        var label = EmberControls.Label(text, palette.Muted);
        label.TextWrapping = TextWrapping.Wrap;
        return label;
    }

    private Button ActionButton(string label, string id, Action action, string? name = null)
    {
        var button = EmberControls.Button(palette, label, id, name);
        button.Click += (_, _) => action();
        return button;
    }

    private Button CommandButton(string label, string id, Func<object?> command, string? name = null)
    {
        var button = EmberControls.Button(palette, label, id, name);
        button.Click += async (_, _) =>
        {
            var request = command();
            if (request is null)
                return;

            button.IsEnabled = false;
            try { await Execute(request); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    private ToggleSwitch Switch(string label, string id, bool initial, Func<bool, object> command)
    {
        var toggle = new ToggleSwitch { Header = label, IsOn = initial, Foreground = palette.Text };
        AutomationProperties.SetAutomationId(toggle, id);
        AutomationProperties.SetName(toggle, label);
        var restoring = false;
        toggle.Toggled += async (_, _) =>
        {
            if (restoring)
                return;

            toggle.IsEnabled = false;
            try
            {
                if (!await Execute(command(toggle.IsOn)))
                {
                    restoring = true;
                    toggle.IsOn = !toggle.IsOn;
                    restoring = false;
                }
            }
            finally { toggle.IsEnabled = true; }
        };
        return toggle;
    }

    private TextBox Input(string label, string id, string value = "", string placeholder = "")
    {
        var input = new TextBox { Header = label, Text = value, PlaceholderText = placeholder };
        AutomationProperties.SetName(input, label);
        AutomationProperties.SetAutomationId(input, id);
        return input;
    }

    private ComboBox Choice(string label, string id, IReadOnlyList<string> values, int selected)
    {
        var choice = new ComboBox
        {
            Header = label,
            ItemsSource = values,
            SelectedIndex = selected,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(choice, label);
        AutomationProperties.SetAutomationId(choice, id);
        return choice;
    }

    private async Task<bool> Execute(object command)
    {
        Report(null);
        var saved = await send(command);
        if (!saved)
            Report("Redlight could not apply this change.");
        return saved;
    }

    private void Report(string? text)
    {
        message = text;
        if (error is null)
            return;
        error.Message = text ?? "";
        error.IsOpen = text is not null;
        if (text is not null)
            error.StartBringIntoView();
    }

    private static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Value(JsonElement element, string name)
    {
        var value = Field(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static bool Truth(JsonElement element, string name) => Field(element, name).ValueKind == JsonValueKind.True;

    private static double? Number(JsonElement element, string name)
    {
        var value = Field(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;
    }

    private static IEnumerable<JsonElement> Items(JsonElement element, string name)
    {
        var value = Field(element, name);
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    }

    private static string Fingerprint(JsonElement element, params string[] keys)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
            return "";
        if (keys.Length == 0)
            return element.GetRawText();
        return string.Join("\n", keys.Select(key => Fingerprint(Field(element, key))));
    }
}
