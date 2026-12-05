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
    private readonly Action<bool, Action> navigate;
    private readonly Action? settleNavigation;
    private readonly Action? closeShell;
    private readonly Func<IDisposable>? beginExternalDialog;
    private bool externalDialogOpen;
    private JsonElement status;
    private string section = "";
    private bool openedFromControls;
    private string? lastView;
    private string? renderedSection;
    private string? returnFocusId;
    private readonly Dictionary<string, TextBox> inputs = [];
    private readonly Dictionary<string, ComboBox> choices = [];
    private readonly Dictionary<string, CheckBox> checks = [];
    private readonly Dictionary<string, Expander> expanders = [];
    private bool restoringChoices;
    private string? message;
    private InfoBarSeverity messageSeverity;
    private InfoBar? error;
    private TextBlock? foregroundLabel;
    private Button? useForeground;

    public SettingsPage(EmberPalette palette, Func<object, Func<bool>?, Task<string?>> send, Action back,
        Func<Task> reconnect, Dictionary<SettingsDraftKey, object> drafts, string? displayKey = null,
        Microsoft.UI.WindowId? owner = null, Action<bool, Action>? navigate = null, Action? settleNavigation = null,
        Action? closeShell = null, Func<IDisposable>? beginExternalDialog = null)
    {
        this.palette = palette;
        this.send = send;
        this.back = back;
        this.reconnect = reconnect;
        this.drafts = drafts;
        this.displayKey = displayKey;
        this.owner = owner;
        this.navigate = navigate ?? ((_, change) => change());
        this.settleNavigation = settleNavigation;
        this.closeShell = closeShell;
        this.beginExternalDialog = beginExternalDialog;
        if (displayKey is null && ShellPreferences.LoadScheduleDrafts() is { IsCompletedSuccessfully: false } loadDrafts)
        {
            async void OnLoaded(object sender, RoutedEventArgs args)
            {
                Loaded -= OnLoaded;
                await loadDrafts;
                if (IsLoaded && section.Length == 0)
                {
                    InvalidateDrafts();
                    Render();
                }
            }
            Loaded += OnLoaded;
        }
        Spacing = 12;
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
        if (externalDialogOpen || section == key)
            return;

        var goingBack = key.Length == 0;
        void Change()
        {
            if (!goingBack)
                returnFocusId = $"Settings-{key}";

            section = key;
            openedFromControls = direct;
            message = null;
            Render(moveFocus: true, navigation: goingBack ? -1 : 1);
            if (goingBack)
                returnFocusId = null;
        }

        if (IsLoaded)
            navigate(!goingBack, Change);
        else
            Change();
    }

    private void Render(bool moveFocus = false, int navigation = 0)
    {
        if (externalDialogOpen)
            return;


        var display = displayKey is null ? default
            : Items(status, "displays").FirstOrDefault(item => Value(item, "key") == displayKey);
        var view = displayKey is not null
            ? Fingerprint(display, "key", "name", "enabled", "inverted", "colorOverride", "whitepointOverride", "saturationOverride")
                + Fingerprint(DisplayReport(displayKey), "displayMode", "profileState", "state", "backend", "detail",
                    "supportsColor", "supportsWhitepoint", "supportsInvert", "supportsSaturation")
                + Fingerprint(status, "capabilities")
            : section switch
            {
                "location" => Fingerprint(status, "latitude", "longitude", "effectiveLocation", "locationSource",
                    "deviceLocationEnabled", "deviceLocationCached"),
                "rules" => string.Join("\n", Items(status, "appRules").Select(item => Fingerprint(item, "bundleID", "name", "rule")))
                    + Fingerprint(status, "capabilities"),
                "presets" => Fingerprint(status, "presets", "activePreset"),
                "shortcuts" => Fingerprint(status, "hotkeys", "hotkeyFailures", "hotkeyError"),
                "diagnostics" => Fingerprint(status, "outputError", "autoError", "settingsError", "capabilities", "displays",
                    "outputPreferences", "outputReports", "outputPreferenceError", "hotkeyError", "trayError", "saturationEnabled")
                    + Fingerprint(Field(status, "saturation"), "set"),
                "about" => Fingerprint(status, "version", "canUpdate"),
                _ => Fingerprint(status, "bedtime", "wake", "effectiveWake", "learning", "login", "latitude", "longitude",
                    "effectiveLocation", "locationSource", "deviceLocationEnabled", "deviceLocationCached", "updates", "kelvinSource"),
            };
        var key = $"{section}:{status.ValueKind}:{palette.IsDark}:{palette.HighContrast}:{view}";
        if (lastView == key)
            return;

        var sameSection = renderedSection == section;
        var focusedId = sameSection ? FocusedControlId() : navigation < 0 ? returnFocusId : null;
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
                "about" => "About",
                _ => "Settings",
            };
        var headingRow = new Grid { MinHeight = 20 };
        var backButton = ActionButton("‹ Back", "SettingsBack", NavigateBack, "Back");
        backButton.Background = Transparent;
        backButton.Foreground = palette.Muted;
        backButton.MinHeight = 24;
        backButton.MinWidth = 24;
        backButton.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetHelpText(backButton,
            section == "" || openedFromControls ? "Back to controls" : "Back to settings");
        var heading = EmberControls.Label(title, palette.Text, 14, true);
        heading.HorizontalAlignment = HorizontalAlignment.Center;
        heading.TextAlignment = TextAlignment.Center;
        heading.TextWrapping = TextWrapping.Wrap;
        ToolTipService.SetToolTip(heading, title);
        heading.Margin = new Thickness(50, 0, 50, 0);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        headingRow.Children.Add(heading);
        headingRow.Children.Add(backButton);
        Children.Add(headingRow);

        error = new InfoBar
        {
            Severity = messageSeverity,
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

        if (navigation != 0 && IsLoaded)
        {
            if (navigation < 0 && focusedId is not null)
                FindControl(this, focusedId)?.StartBringIntoView();
            else
                headingRow.StartBringIntoView();
        }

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

    private async Task RunExternalDialog(Func<Task> show)
    {
        externalDialogOpen = true;
        try
        {
            using var dialog = beginExternalDialog?.Invoke();
            await show();
        }
        finally
        {
            externalDialogOpen = false;
            Render();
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
        if (externalDialogOpen)
            return;

        settleNavigation?.Invoke();
        if (section == "" || openedFromControls)
            back();
        else
            ShowSection("");
    }

    private bool Connected => status.ValueKind == JsonValueKind.Object;

    private static SolidColorBrush Transparent { get; } = new(Microsoft.UI.Colors.Transparent);

    private void BuildSettings()
    {
        if (Connected)
        {
            var schedule = Card("Auto", compact: true);
            AddSchedule(schedule, "Deepest by", "bedtime", "22:30");
            AddSchedule(schedule, "Clear by", "wake", "07:00");
            AddLearning(schedule);
            AddLocation(Card("Location for Auto", compact: true, verticalPadding: 10));
        }
        else
            Children.Add(Body("Connect to the Redlight engine to change display and schedule settings."));

        var units = Card("Units", compact: true);
        var calibrated = Body(Value(status, "kelvinSource") switch
        {
            "icc" => "Requested color estimated from your display profile",
            "dxgi" => "Requested color estimated from your display's reported primaries",
            _ => "Kelvin is unavailable for the current display",
        });
        calibrated.FontSize = 11;
        calibrated.Margin = new Thickness(0, 0, 0, 6);
        calibrated.Visibility = ShellPreferences.UseKelvin ? Visibility.Visible : Visibility.Collapsed;
        var unitsSegments = new SettingsSegments(palette, "TemperatureUnits", [("%", "Percent"), ("K", "Kelvin")],
            ShellPreferences.UseKelvin ? 1 : 0, compact: true) { MinWidth = 64 };
        ToolTipService.SetToolTip(unitsSegments, "Show requested color as a percentage or a Kelvin estimate.");
        unitsSegments.Selected += index =>
        {
            try
            {
                ShellPreferences.SetUseKelvin(index == 1);
                unitsSegments.Select(index);
                calibrated.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
                Report(null);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
            {
                Report("Windows could not save the color temperature units.");
            }
        };
        units.Children.Add(LabeledRow("Show color temp as", unitsSegments));
        units.Children.Add(calibrated);

        if (Connected)
        {
            var general = Card("General", compact: true);
            var login = Field(status, "login");
            if (Redlight.Client.ProductProfile.IsDefault && login.ValueKind == JsonValueKind.Object)
            {
                general.Children.Add(Switch("Launch at login", "LaunchAtLogin", Truth(login, "enabled"),
                    on => new { command = "login", value = on }));
                if (Truth(login, "pathMismatch"))
                    general.Children.Add(Body("Startup points to another copy of Redlight."));
                if (Truth(login, "requiresApproval"))
                    AddDividedRow(general, Link("Approval needed · Open Startup Apps", "StartupApps", "ms-settings:startupapps"));
            }
            AddAutomaticUpdates(general);
            ActionLink(general, "Keyboard shortcuts", "shortcuts");
        }

        AddUpdateControls();

        // These editors expose Windows settings and commands that also remain available from the CLI.
        var windows = Card("More settings", compact: true);
        if (Connected)
        {
            ActionLink(windows, "App rules", "rules");
            ActionLink(windows, "Presets", "presets");
            ActionLink(windows, "Windows location services", "location");
        }
        ActionLink(windows, "Troubleshooting", "diagnostics");
    }

    private void ActionLink(StackPanel parent, string label, string key)
    {
        var button = ActionButton("", $"Settings-{key}", () => ShowSection(key), label);
        button.Background = Transparent;
        // Extend the highlight into the card gutter so labels still align with adjacent rows.
        button.Margin = new Thickness(-8, 0, -8, 0);
        button.Padding = new Thickness(8, 5, 8, 5);
        button.MinHeight = 38;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Content = LabeledRow(label, EmberControls.Label("›", palette.Muted, 16));
        AddDividedRow(parent, button);
    }

    private StackPanel Card(string title, bool compact = false, double verticalPadding = 2)
    {
        var label = EmberControls.Label(title, palette.Tertiary, 11, true);
        AutomationProperties.SetHeadingLevel(label, AutomationHeadingLevel.Level2);
        var panel = new StackPanel { Spacing = compact ? 0 : 6 };
        var group = new StackPanel { Spacing = 6 };
        group.Children.Add(label);
        group.Children.Add(new Border
        {
            Background = palette.Surface,
            BorderBrush = palette.ControlOutline,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, compact ? verticalPadding : 8, 12, compact ? verticalPadding : 8),
            Child = panel,
        });
        Children.Add(group);
        return panel;
    }

    private void AddDividedRow(StackPanel panel, FrameworkElement row)
    {
        if (panel.Children.Count > 0)
        {
            var divided = new Grid();
            divided.Children.Add(row);
            divided.Children.Add(new Border
            {
                Background = palette.Line,
                Height = 1,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            });
            panel.Children.Add(divided);
        }
        else
            panel.Children.Add(row);
    }

    private Grid LabeledRow(string label, FrameworkElement control)
    {
        var row = new Grid { MinHeight = 32, ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = EmberControls.Label(label, palette.Text);
        text.TextWrapping = TextWrapping.Wrap;
        EmberControls.Column(row, text, 0);
        EmberControls.Column(row, control, 1);
        return row;
    }

    private TextBlock Body(string text)
    {
        var label = EmberControls.Label(text, palette.Muted);
        label.TextWrapping = TextWrapping.Wrap;
        return label;
    }

    private void MakePill(Button button)
    {
        button.MinHeight = 34;
        button.Padding = new Thickness(12, 5, 12, 5);
        button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        button.CornerRadius = new CornerRadius(17);
    }

    private void MakeChip(Button button, bool prominent = false)
    {
        button.MinHeight = 30;
        button.Padding = new Thickness(9, 4, 9, 4);
        button.CornerRadius = new CornerRadius(7);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (prominent)
        {
            button.Background = palette.ActionFill;
            button.Foreground = palette.ActionInk;
        }
        else
            button.Background = palette.Raised;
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

    private Grid Switch(string label, string id, bool initial, Func<bool, object?> command) =>
        LabeledRow(label, SwitchControl(label, id, initial, command));

    private EmberToggle SwitchControl(string label, string id, bool initial, Func<bool, object?> command,
        params string[] savedFields)
    {
        var toggle = new EmberToggle(palette, id, label)
        {
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var input = toggle.Input;
        input.IsChecked = initial;
        var restoring = false;
        void Restore(bool previous)
        {
            restoring = true;
            input.IsChecked = previous;
            restoring = false;
        }

        async void Changed(object sender, RoutedEventArgs args)
        {
            if (restoring)
                return;

            var on = input.IsChecked == true;
            var request = command(on);
            if (request is null)
            {
                Restore(!on);
                return;
            }

            input.IsEnabled = false;
            try
            {
                if (!await Execute(request, on ? savedFields : []))
                    Restore(!on);
            }
            finally { input.IsEnabled = true; }
        }
        input.Checked += Changed;
        input.Unchecked += Changed;
        return toggle;
    }

    private TextBox Input(string label, string id, string value = "", string placeholder = "")
    {
        var input = new TextBox
        {
            Header = label,
            Text = value,
            PlaceholderText = placeholder,
            Background = palette.Trough,
            Foreground = palette.Text,
            BorderBrush = palette.Line,
            CornerRadius = new CornerRadius(6),
        };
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
            Background = palette.Trough,
            Foreground = palette.Text,
            BorderBrush = palette.Line,
            CornerRadius = new CornerRadius(6),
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

    private SettingsDraftKey DraftKey(string id) =>
        new(displayKey, id is "LocationSource" or "Latitude" or "Longitude" or "LocationError" ? "location" : section, id);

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

    private void Report(string? text, InfoBarSeverity severity = InfoBarSeverity.Warning)
    {
        message = text;
        messageSeverity = severity;
        if (error is null)
            return;
        bool alreadyOpen = error.IsOpen;
        error.Severity = severity;
        error.Message = text ?? "";
        error.IsOpen = text is not null;
        if (text is not null)
        {
            error.StartBringIntoView();
            // InfoBar announces itself on opening. A repeated or updated warning
            // in an already-open bar needs its own notification.
            if (alreadyOpen)
                FrameworkElementAutomationPeer.CreatePeerForElement(error)?.RaiseNotificationEvent(
                    AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent, text, "SettingsMessage");
        }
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
