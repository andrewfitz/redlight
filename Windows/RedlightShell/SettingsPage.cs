using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace RedlightShell;

internal readonly record struct SettingsDraftKey(string? Display, string Section, string Field);

internal sealed partial class SettingsPage : StackPanel
{
    private readonly EmberPalette palette;
    private readonly Func<object, Func<bool>?, Task<string?>> send;
    private readonly Action back;
    private readonly Func<Task> reconnect;
    private readonly Dictionary<SettingsDraftKey, object> drafts;
    private readonly string? displayKey;
    private readonly Microsoft.UI.WindowId? owner;
    private JsonElement status;
    private string section = "";
    private bool openedFromControls;
    private string? lastView;
    private string? renderedSection;
    private readonly Dictionary<string, TextBox> inputs = [];
    private readonly Dictionary<string, ComboBox> choices = [];
    private readonly Dictionary<string, CheckBox> checks = [];
    private readonly Dictionary<string, Expander> expanders = [];
    private bool restoringChoices;
    private string? message;
    private InfoBar? error;
    private TextBlock? foregroundLabel;
    private Button? useForeground;

    public SettingsPage(EmberPalette palette, Func<object, Func<bool>?, Task<string?>> send, Action back,
        Func<Task> reconnect, Dictionary<SettingsDraftKey, object> drafts, string? displayKey = null,
        Microsoft.UI.WindowId? owner = null)
    {
        this.palette = palette;
        this.send = send;
        this.back = back;
        this.reconnect = reconnect;
        this.drafts = drafts;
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

    public void InvalidateDrafts() => lastView = null;

    public void Update(JsonElement snapshot)
    {
        if (!Connected && snapshot.ValueKind == JsonValueKind.Object)
            message = null;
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
                "rules" => string.Join("\n", Items(status, "appRules").Select(item => Fingerprint(item, "bundleID", "name", "rule")))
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

        var sameSection = renderedSection == section;
        var focusedId = sameSection ? FocusedControlId() : null;
        (int Start, int Length)? textSelection = focusedId is not null && inputs.TryGetValue(focusedId, out var focusedInput)
            ? (focusedInput.SelectionStart, focusedInput.SelectionLength) : null;
        var expanded = sameSection
            ? expanders.Where(item => item.Value.IsExpanded).Select(item => item.Key).ToArray()
            : [];
        lastView = key;
        renderedSection = section;
        Children.Clear();
        inputs.Clear();
        choices.Clear();
        checks.Clear();
        expanders.Clear();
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
        if (!Connected)
        {
            var retry = EmberControls.Button(palette, "Reconnect", "SettingsReconnect");
            retry.Click += async (_, _) => await reconnect();
            Children.Add(retry);
        }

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

        restoringChoices = true;
        try
        {
            foreach (var (id, choice) in choices)
                if (drafts.TryGetValue(DraftKey(id), out var value) && value is int index && index < choice.Items.Count)
                    choice.SelectedIndex = index;
            foreach (var (id, check) in checks)
                if (drafts.TryGetValue(DraftKey(id), out var value) && value is bool selected)
                    check.IsChecked = selected;
        }
        finally { restoringChoices = false; }
        foreach (var id in expanded)
            if (expanders.TryGetValue(id, out var expander))
                expander.IsExpanded = true;

        if (moveFocus || focusedId is not null)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (lastView != key || !IsLoaded)
                    return;
                var target = focusedId is null ? null : FindControl(this, focusedId);
                if (target?.Focus(FocusState.Programmatic) != true)
                    backButton.Focus(FocusState.Programmatic);
                else if (target is TextBox field && textSelection is { } selection &&
                    selection.Start <= field.Text.Length)
                    field.Select(selection.Start, Math.Min(selection.Length, field.Text.Length - selection.Start));
            });
        }
    }

    private string? FocusedControlId()
    {
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        string? id = null;
        for (var element = focused; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element == this)
                return id;
            if (id is null && element is Control control && AutomationProperties.GetAutomationId(control) is { Length: > 0 } automationId)
                id = automationId;
        }
        return null;
    }

    private static Control? FindControl(DependencyObject parent, string automationId)
    {
        if (parent is Control control && AutomationProperties.GetAutomationId(control) == automationId)
            return control;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (FindControl(VisualTreeHelper.GetChild(parent, index), automationId) is { } child)
                return child;
        return null;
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

    private Button CommandButton(string label, string id, Func<object?> command, string? name = null, params string[] savedFields)
    {
        var button = EmberControls.Button(palette, label, id, name);
        button.Click += async (_, _) =>
        {
            var request = command();
            if (request is null)
                return;

            button.IsEnabled = false;
            try { await Execute(request, savedFields); }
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
        var key = DraftKey(id);
        if (drafts.TryGetValue(key, out var existing) && existing is string text)
            input.Text = text;
        inputs[id] = input;
        input.TextChanged += (_, _) => SaveDraft(key, input.Text, value);
        return input;
    }

    private ComboBox Choice(string label, string id, IReadOnlyList<string> values, int selected, bool draft = false)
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
        if (draft)
        {
            var key = DraftKey(id);
            choices[id] = choice;
            choice.SelectionChanged += (_, _) =>
            {
                if (!restoringChoices && choice.SelectedIndex >= 0)
                    SaveDraft(key, choice.SelectedIndex, selected);
            };
        }
        return choice;
    }

    private CheckBox DraftCheckBox(string label, string id, bool initial)
    {
        var check = new CheckBox { Content = label, IsChecked = initial };
        AutomationProperties.SetAutomationId(check, id);
        var key = DraftKey(id);
        checks[id] = check;
        void Changed(object sender, RoutedEventArgs args)
        {
            if (!restoringChoices)
                SaveDraft(key, check.IsChecked == true, initial);
        }
        check.Checked += Changed;
        check.Unchecked += Changed;
        return check;
    }

    private SettingsDraftKey DraftKey(string id) => new(displayKey, section, id);

    private void SaveDraft(SettingsDraftKey key, object value, object initial)
    {
        if (Equals(value, initial))
            drafts.Remove(key);
        else
            drafts[key] = value;
    }

    private async Task<bool> Execute(object command, params string[] savedFields)
    {
        Report(null);
        var requestedSection = section;
        var submitted = savedFields.Select(DraftKey).Where(drafts.ContainsKey)
            .ToDictionary(key => key, key => drafts[key]);
        bool ClearSubmitted()
        {
            var changed = false;
            foreach (var (key, value) in submitted)
                if (drafts.TryGetValue(key, out var current) && Equals(current, value))
                    changed |= drafts.Remove(key);
            return changed;
        }
        var failure = await send(command, submitted.Count == 0 ? null : ClearSubmitted);
        if (requestedSection == section && failure is not null)
            Report(failure);
        return failure is null;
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
