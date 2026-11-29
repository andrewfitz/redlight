using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Input;
using Windows.System;
using Windows.UI.Core;
using Redlight.Services;

namespace RedlightShell;

internal sealed partial class SettingsPage
{
    private static readonly (string Id, string Label)[] ShortcutActions =
    [
        ("Toggle", "Turn Redlight on or off"),
        ("TogglePause", "Pause or resume Redlight"),
        ("Warmer", "Warmer"),
        ("Cooler", "Cooler"),
        ("Dimmer", "Dimmer white point"),
        ("Brighter", "Brighter white point"),
        ("ToggleAppearance", "Toggle light and dark appearance"),
        ("ToggleAdaptive", "Toggle Auto and Manual"),
        ("PresetDay", "Day preset"),
        ("PresetWarm", "Warm preset"),
        ("PresetSunset", "Sunset preset"),
        ("PresetNight", "Night preset"),
        ("PresetLate", "Late preset"),
    ];

    private static readonly (string Name, int Code)[] ShortcutKeys =
        Enumerable.Range('A', 26).Select(code => (((char)code).ToString(), code))
            .Concat(Enumerable.Range('0', 10).Select(code => (((char)code).ToString(), code)))
            .Concat(Enumerable.Range(1, 24).Where(number => number != 12).Select(number => ($"F{number}", 111 + number)))
            .Concat(new (string, int)[]
            {
                ("Left", 0x25), ("Up", 0x26), ("Right", 0x27), ("Down", 0x28),
                ("Home", 0x24), ("End", 0x23), ("Page Up", 0x21), ("Page Down", 0x22),
                ("Left bracket", 0xDB), ("Right bracket", 0xDD), ("Minus", 0xBD), ("Equals", 0xBB),
                ("Comma", 0xBC), ("Period", 0xBE), ("Space", 0x20),
            }).ToArray();

    private static readonly (string Name, int Flag)[] ShortcutModifiers =
        [("Ctrl", 2), ("Alt", 1), ("Shift", 4), ("Windows", 8)];

    private bool shortcutRecording;
    private bool cancelRecording;
    private Func<Task>? finishRecording;

    public async void CancelShortcutRecording()
    {
        cancelRecording = true;
        if (finishRecording is { } finish)
            await finish();
    }

    private void BuildShortcuts()
    {
        var panel = Card("Global shortcuts");
        if (Field(status, "hotkeys").ValueKind != JsonValueKind.Array)
        {
            panel.Children.Add(Body("The engine did not report Windows shortcut registration."));
            return;
        }

        panel.Children.Add(Body("Tap Pause to pause or resume. Hold it to temporarily remove the tint."));
        var allFields = ShortcutActions.SelectMany(action => ShortcutFieldIds(action.Id)).ToArray();
        panel.Children.Add(CommandButton("Use suggested shortcuts", "HotkeysSuggested",
            () => new { command = "useSuggestedHotkeys" }, savedFields: allFields));
        if (Value(status, "hotkeyError") is { } errorMessage)
            panel.Children.Add(Body(errorMessage));
        var bindings = Items(status, "hotkeys").ToArray();
        if (bindings.Length != 0)
            panel.Children.Add(CommandButton("Clear all shortcuts", "HotkeysClearAll",
                () => new { command = "setHotkeys", bindings = Array.Empty<object>() }, savedFields: allFields));
        var failures = Items(status, "hotkeyFailures").ToArray();
        foreach (var (id, label) in ShortcutActions)
        {
            var binding = bindings.FirstOrDefault(item => Value(item, "action")?.Equals(id, StringComparison.OrdinalIgnoreCase) == true);
            var modifiers = (int)(Number(binding, "modifiers") ?? 0);
            var key = (int)(Number(binding, "virtualKey") ?? 0);
            var failure = failures.FirstOrDefault(item =>
                Value(Field(item, "binding"), "action")?.Equals(id, StringComparison.OrdinalIgnoreCase) == true);
            var reason = Value(failure, "reason");
            var detail = key == 0 ? "Unassigned" : DescribeShortcut(modifiers, key);
            var caption = reason is null ? $"{label} · {detail}" : $"{label} · {detail} (registration failed)";
            var options = new StackPanel { Spacing = 8 };
            var editor = new Expander
            {
                Header = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap },
                Content = options,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(editor, $"Hotkey-{id}");
            expanders[id] = editor;
            if (!string.IsNullOrWhiteSpace(reason))
                options.Children.Add(Body(reason));

            var savedFields = ShortcutFieldIds(id);
            var checkboxes = ShortcutModifiers.Select((modifier, index) =>
                DraftCheckBox(modifier.Name, savedFields[index + 1], (modifiers & modifier.Flag) != 0)).ToArray();
            var modifierRow = new Grid { ColumnSpacing = 4 };
            modifierRow.ColumnDefinitions.Add(new ColumnDefinition());
            modifierRow.ColumnDefinitions.Add(new ColumnDefinition());
            for (var index = 0; index < checkboxes.Length; index++)
            {
                if (index % 2 == 0)
                    modifierRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var check = checkboxes[index];
                check.MinWidth = 0;
                Grid.SetRow(check, index / 2);
                EmberControls.Column(modifierRow, check, index % 2);
            }
            options.Children.Add(modifierRow);

            var keyIndex = Array.FindIndex(ShortcutKeys, choice => choice.Code == key);
            var keyNames = ShortcutKeys.Select(choice => HotkeyBinding.LocalizedKeyName((uint)choice.Code) ?? choice.Name).ToArray();
            var keyChoice = Choice("Key", savedFields[0], keyNames, keyIndex, draft: true);
            options.Children.Add(keyChoice);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var assign = EmberControls.Button(palette, "Assign", $"Hotkey-{id}-assign", $"Assign shortcut for {label}");
            assign.Click += async (_, _) =>
            {
                var flags = 0;
                for (var index = 0; index < checkboxes.Length; index++)
                {
                    if (checkboxes[index].IsChecked == true)
                        flags |= ShortcutModifiers[index].Flag;
                }

                int keyCode = keyChoice.SelectedIndex < 0 ? 0 : ShortcutKeys[keyChoice.SelectedIndex].Code;
                assign.IsEnabled = false;
                try { await AssignShortcut(id, flags, keyCode, savedFields); }
                finally { assign.IsEnabled = true; }
            };
            actions.Children.Add(assign);
            if (key != 0)
                actions.Children.Add(CommandButton("Clear", $"Hotkey-{id}-clear",
                    () => new { command = "setHotkey", action = id }, $"Clear shortcut for {label}", savedFields));
            var record = EmberControls.Button(palette, "Record", $"Hotkey-{id}-record", $"Record shortcut for {label}");
            record.Click += async (_, _) =>
            {
                if (finishRecording is { } finish)
                    await finish();
                else if (!shortcutRecording)
                    await RecordShortcut(record, id, savedFields);
            };
            actions.Children.Insert(0, record);
            options.Children.Add(actions);
            panel.Children.Add(editor);
        }
    }

    private static string[] ShortcutFieldIds(string id) =>
        [$"Hotkey-{id}-key", .. ShortcutModifiers.Select(modifier => $"Hotkey-{id}-{modifier.Name}")];

    private async Task RecordShortcut(Button record, string action, string[] savedFields)
    {
        shortcutRecording = true;
        cancelRecording = false;
        try
        {
            if (!await Execute(new { command = "setHotkeyRecording", value = true }))
                return;
            if (cancelRecording || !record.IsLoaded || !record.Focus(FocusState.Programmatic))
            {
                await send(new { command = "setHotkeyRecording", value = false }, null);
                return;
            }

            string originalName = AutomationProperties.GetName(record);
            record.Content = "Press shortcut (Esc to cancel)";
            AutomationProperties.SetName(record, "Recording shortcut. Press keys, or press Escape to cancel.");
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(12);
            timer.IsRepeating = false;
            bool finishing = false;
            KeyEventHandler? keyHandler = null;

            async Task Finish(Func<Task>? assignment = null)
            {
                if (finishing)
                    return;
                finishing = true;
                timer.Stop();
                if (keyHandler is not null)
                    record.RemoveHandler(KeyDownEvent, keyHandler);
                record.Unloaded -= OnUnloaded;
                record.LostFocus -= OnUnloaded;
                record.Content = "Record";
                AutomationProperties.SetName(record, originalName);
                try
                {
                    if (assignment is not null)
                        await assignment();
                }
                finally
                {
                    await send(new { command = "setHotkeyRecording", value = false }, null);
                    finishRecording = null;
                    shortcutRecording = false;
                }
            }

            async void OnUnloaded(object sender, RoutedEventArgs args) => await Finish();

            async void OnKey(object sender, KeyRoutedEventArgs args)
            {
                args.Handled = true;
                var key = args.Key;
                if (args.KeyStatus.WasKeyDown || key is VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu
                    or VirtualKey.LeftWindows or VirtualKey.RightWindows or VirtualKey.LeftControl or VirtualKey.RightControl
                    or VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.LeftShift or VirtualKey.RightShift)
                    return;

                int flags = (Down(VirtualKey.Menu) ? 1 : 0) | (Down(VirtualKey.Control) ? 2 : 0)
                    | (Down(VirtualKey.Shift) ? 4 : 0)
                    | (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows) ? 8 : 0);
                if (flags == 0 && key == VirtualKey.Escape)
                {
                    await Finish();
                    return;
                }
                if (flags is 0 or 4 && key == VirtualKey.Tab)
                {
                    args.Handled = false;
                    await Finish();
                    return;
                }
                if (flags == 0 && key is VirtualKey.Delete or VirtualKey.Back)
                {
                    await Finish(() => Execute(new { command = "setHotkey", action }, savedFields));
                    return;
                }
                if (ValidateShortcut(action, flags, (int)key))
                    await Finish(() => AssignShortcut(action, flags, (int)key, savedFields));
            }

            finishRecording = () => Finish();
            keyHandler = OnKey;
            record.AddHandler(KeyDownEvent, keyHandler, true);
            record.Unloaded += OnUnloaded;
            record.LostFocus += OnUnloaded;
            timer.Tick += async (_, _) => await Finish();
            timer.Start();
        }
        finally
        {
            if (finishRecording is null)
                shortcutRecording = false;
        }
    }

    private static bool Down(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private bool ValidateShortcut(string action, int modifiers, int key)
    {
        var binding = new HotkeyBinding(Enum.Parse<DesktopAction>(action), (HotkeyModifiers)modifiers, (uint)key);
        if (binding.ValidationError() is { } error)
        {
            Report(error);
            return false;
        }
        return true;
    }

    private async Task AssignShortcut(string action, int modifiers, int key, string[] savedFields)
    {
        if (!ValidateShortcut(action, modifiers, key))
            return;

        var previous = Items(status, "hotkeys").FirstOrDefault(binding =>
            !string.Equals(Value(binding, "action"), action, StringComparison.OrdinalIgnoreCase)
            && Number(binding, "modifiers") == modifiers && Number(binding, "virtualKey") == key);
        var previousAction = Value(previous, "action");
        if (await Execute(new { command = "setHotkey", action, modifiers, virtualKey = key }, savedFields)
            && previousAction is not null && section == "shortcuts")
        {
            var label = ShortcutActions.FirstOrDefault(option =>
                option.Id.Equals(previousAction, StringComparison.OrdinalIgnoreCase)).Label ?? previousAction;
            Report($"Shortcut moved from {label}.", InfoBarSeverity.Informational);
        }
    }

    private static string DescribeShortcut(int modifiers, int key)
    {
        var pieces = ShortcutModifiers.Where(modifier => (modifiers & modifier.Flag) != 0)
            .Select(modifier => modifier.Name).ToList();
        var name = HotkeyBinding.LocalizedKeyName((uint)key) ?? ShortcutKeys.FirstOrDefault(choice => choice.Code == key).Name;
        pieces.Add(name ?? $"Key 0x{key.ToString("X", CultureInfo.InvariantCulture)}");
        return string.Join(" + ", pieces);
    }
}
