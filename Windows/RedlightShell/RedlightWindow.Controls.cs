using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using VirtualKey = global::Windows.System.VirtualKey;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace RedlightShell;

internal sealed partial class RedlightWindow
{
    private readonly List<DisplayRow> displayRows = [];
    private readonly List<PresetButton> presetButtons = [];
    private bool paintingPresets;

    private (Button, Border, Border) BuildSettingsLink()
    {
        var button = EmberControls.Button(palette, "", "OpenSettings", "Settings");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(12, 0, 12, 0);
        button.MinHeight = 34;
        button.CornerRadius = new CornerRadius(12);
        var row = Row(6, GridLength.Auto, GridLength.Auto);
        EmberControls.Column(row, EmberControls.PopoverLabel("Settings", palette.Text), 0);
        var dot = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4) };
        var chip = new Border
        {
            Height = 18, Padding = new Thickness(7, 0, 7, 0), CornerRadius = new CornerRadius(9),
            Background = palette.ActionFill, Child = EmberControls.PopoverLabel("Update available", palette.ActionInk, 11, true),
        };
        AutomationProperties.SetAccessibilityView(chip, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(chip.Child, AccessibilityView.Raw);
        EmberControls.Column(row, dot, 1);
        EmberControls.Column(row, chip, 1);
        EmberControls.Column(row, EmberControls.Symbol("\uE76C", palette.Muted, 10), 2);
        button.Content = row;
        return (button, dot, chip);
    }

    private void UpdateSettingsNotice()
    {
        bool approval = connected && Redlight.Client.ProductProfile.IsDefault && Bool(Get(status, "login"), "requiresApproval");
        bool update = SettingsPage.HasUpdate(connected ? status : default);
        loginNotice.Visibility = approval && !update ? Visibility.Visible : Visibility.Collapsed;
        loginNotice.Background = palette.IsDark || palette.HighContrast ? palette.Accent : palette.Text;
        updateNotice.Visibility = update ? Visibility.Visible : Visibility.Collapsed;
        string notice = (update, approval) switch
        {
            (true, true) => "Update available, login item needs approval",
            (true, false) => "Update available",
            (false, true) => "Login item needs approval",
            _ => "",
        };
        AutomationProperties.SetItemStatus(settingsLink, notice);
        ToolTipService.SetToolTip(settingsLink, notice == "" ? "Settings" : $"Settings, {notice}");
    }

    private StackPanel BuildLocationNotice()
    {
        var title = EmberControls.PopoverLabel("Auto needs your location", palette.Text, 22, true);
        title.TextWrapping = TextWrapping.Wrap;
        EmberControls.Heading(title, AutomationHeadingLevel.Level2);
        var detail = EmberControls.PopoverLabel("It stays on this PC. Holding the current setting until then.", palette.Muted, 12);
        detail.TextWrapping = TextWrapping.Wrap;
        var open = EmberControls.Button(palette, "Open Settings", "OpenLocationPermissions", "Open Windows location permissions");
        open.Background = palette.ActionFill;
        open.Foreground = palette.ActionInk;
        ToolTipService.SetToolTip(open, "Open Windows location permissions");
        open.Click += async (_, _) =>
        {
            try
            {
                if (!await Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-location")))
                    ShowError("Windows could not open location permissions.");
            }
            catch (COMException) { ShowError("Windows could not open location permissions."); }
        };
        var enter = EmberControls.Button(palette, "Enter coordinates", "OpenLocation");
        enter.Click += (_, _) =>
        {
            settingsDrafts[new SettingsDraftKey(null, "location", "LocationSource")] = 1;
            OpenSettings(returnFocus: enter);
        };
        foreach (var button in new[] { open, enter })
        {
            button.MinHeight = 26;
            button.Padding = new Thickness(10, 2, 10, 2);
            button.CornerRadius = new CornerRadius(13);
        }
        return new StackPanel { Spacing = 10, Children =
        {
            new StackPanel { Spacing = 3, Children = { title, detail } },
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { open, enter } },
        }};
    }

    private void ShowDisplays(JsonElement capabilities)
    {
        var list = Get(status, "displays");
        bool canFilter = Bool(capabilities, "perDisplayFilter");
        bool canInvert = Bool(capabilities, "perDisplayInvert");
        var reports = Get(status, "outputReports");
        var signature = $"{connected}:{canFilter}:{canInvert}:{palette.IsDark}:{palette.HighContrast}:{Raw(list)}";
        var invertible = reports.ValueKind == JsonValueKind.Array
            ? reports.EnumerateArray().Where(report => Text(report, "key") is not null)
                .GroupBy(report => Text(report, "key")!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Any(report => Bool(report, "supportsInvert")), StringComparer.Ordinal)
            : [];
        signature += string.Join(",", invertible);
        if (signature == displaySignature)
            return;
        displaySignature = signature;
        var items = connected && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [];
        var identities = items.Select((item, i) => new DisplayIdentity(Text(item, "key") ?? "",
            Text(item, "name") ?? "Display", (int)(Number(item, "number") ?? i + 1))).ToArray();
        if (items.Length == 0 || !displayRows.Select(row => row.Identity).SequenceEqual(identities))
        {
            displays.Children.Clear();
            displayRows.Clear();
            if (items.Length == 0)
            {
                var note = EmberControls.PopoverLabel(connected ? "No displays detected" : "Displays unavailable", palette.Muted);
                note.MinHeight = 30;
                displays.Children.Add(note);
            }
            foreach (var identity in identities)
                displayRows.Add(BuildDisplayRow(identity));
        }

        for (var i = 0; i < items.Length; i++)
        {
            var row = displayRows[i];
            var enabled = Bool(items[i], "enabled");
            var inverted = Bool(items[i], "inverted");
            bool supported = canInvert && (!invertible.TryGetValue(row.Identity.Key, out var invert) || invert);
            row.Glyph.Glyph = Bool(items[i], "internalPanel") ? "\uE7F8" : "\uE7F4";
            row.Glyph.Foreground = row.Name.Foreground = enabled ? palette.Text : palette.Tertiary;
            row.Invert.IsEnabled = supported;
            row.Invert.IsChecked = inverted;
            row.Invert.Background = inverted ? palette.ActionFill : palette.Band;
            row.Invert.Foreground = inverted ? palette.ActionInk : palette.Muted;
            ToolTipService.SetToolTip(row.InvertHost, supported ? $"Invert colors on {row.Identity.Name}" :
                "Inversion is unavailable with the current display output");
            row.Toggle.Input.IsChecked = enabled;
            row.Toggle.Input.IsEnabled = canFilter;
            row.Toggle.Repaint();
        }
    }

    private DisplayRow BuildDisplayRow(DisplayIdentity display)
    {
        var row = Row(6, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto);
        row.ColumnDefinitions[0].Width = new GridLength(17);
        row.MinHeight = 30;
        var glyph = EmberControls.Symbol("\uE7F4", palette.Text, 14);
        EmberControls.Column(row, glyph, 0);

        var detail = EmberControls.Button(palette, "", $"DisplayDetails-{display.Number}", $"Settings for {display.Name}");
        detail.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        detail.Padding = new Thickness(0);
        detail.MinWidth = 0;
        detail.HorizontalAlignment = HorizontalAlignment.Stretch;
        detail.HorizontalContentAlignment = HorizontalAlignment.Left;
        var name = EmberControls.PopoverLabel(display.Name, palette.Text);
        name.TextWrapping = TextWrapping.Wrap;
        detail.Content = name;
        ToolTipService.SetToolTip(detail, display.Name);
        detail.Click += (_, _) => OpenSettings(displayKey: display.Key, returnFocus: detail);
        EmberControls.Column(row, detail, 1);

        var invert = new ToggleButton { Content = "Invert" };
        EmberControls.Style(invert, palette, $"DisplayInvert-{display.Number}", $"Invert colors on {display.Name}");
        invert.FontSize = 11.5;
        invert.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
        invert.Padding = new Thickness(7, 0, 7, 0);
        invert.MinHeight = 24;
        invert.MinWidth = 24;
        invert.CornerRadius = new CornerRadius(10);
        foreach (var state in new[] { "", "PointerOver", "Pressed", "Disabled" })
        {
            EmberControls.SetButtonBrush(invert, $"ToggleButtonBackgroundChecked{state}",
                state == "Disabled" ? palette.Band : palette.ActionFill);
            EmberControls.SetButtonBrush(invert, $"ToggleButtonForegroundChecked{state}",
                state == "Disabled" ? palette.Disabled : palette.ActionInk);
            EmberControls.SetButtonBrush(invert, $"ToggleButtonBackground{state}", palette.Band);
        }
        bool Saved(string field)
        {
            var list = Get(status, "displays");
            return list.ValueKind == JsonValueKind.Array && list.EnumerateArray()
                .Any(item => Text(item, "key") == display.Key && Bool(item, field));
        }
        WireToggle(invert, value => new { command = "invert", selector = display.Key, value }, () => Saved("inverted"));
        var invertHost = new Grid
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { invert },
        };
        EmberControls.Column(row, invertHost, 2);
        var toggle = new EmberToggle(palette, $"DisplayEnabled-{display.Number}", $"Enable Redlight on {display.Name}");
        WireToggle(toggle.Input, value => new { command = "display", selector = display.Key, value }, () => Saved("enabled"));
        EmberControls.Column(row, toggle, 3);
        if (displays.Children.Count > 0)
        {
            row.BorderBrush = palette.Line;
            row.BorderThickness = new Thickness(0, 1, 0, 0);
            row.Padding = new Thickness(0, 0, 0, 1);
        }
        displays.Children.Add(row);
        return new(display, name, glyph, invert, invertHost, toggle);
    }

    private void ShowPresets()
    {
        var list = Get(status, "presets");
        var active = Text(status, "activePreset");
        var signature = $"{connected}:{savingPreset}:{palette.IsDark}:{palette.HighContrast}:{active}:{Raw(list)}";
        if (signature == presetSignature)
            return;
        presetSignature = signature;
        save.Content = savingPreset ? "Cancel" : "Save to a preset…";
        saveHint.Text = savingPreset ? "Pick a preset to overwrite" : "";
        saveHint.Visibility = savingPreset ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(save, savingPreset ? "Cancel saving to a preset" : "Save to a preset");
        var items = connected && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [];
        save.IsEnabled = items.Length > 0;
        var ids = items.Select(item => Text(item, "id") ?? "").ToArray();
        if (!presetButtons.Select(preset => preset.Id).SequenceEqual(ids))
        {
            presets.Children.Clear();
            presets.ColumnDefinitions.Clear();
            presetButtons.Clear();
            foreach (var id in ids)
                presetButtons.Add(BuildPresetButton(id));
        }
        paintingPresets = true;
        try
        {
            for (var i = 0; i < items.Length; i++)
                PaintPreset(presetButtons[i], items[i], active, i == 0 && !ids.Contains(active));
        }
        finally { paintingPresets = false; }
    }

    private void PaintPreset(PresetButton preset, JsonElement item, string? active, bool first)
    {
        var name = Text(item, "name") ?? preset.Id;
        bool selected = !savingPreset && preset.Id == active;
        preset.Choice.Overwriting = savingPreset;
        preset.Choice.IsChecked = selected;
        preset.Choice.IsTabStop = savingPreset || selected || first;
        var swatch = palette.Swatch(Number(item, "color") ?? 100);
        preset.Swatch.Background = new SolidColorBrush(swatch);
        preset.Swatch.BorderThickness = new Thickness(!palette.IsDark && !palette.HighContrast &&
            EmberPalette.Contrast(swatch, palette.Background.Color) < 1.3 ? 1 : 0);
        preset.Mark.Glyph = savingPreset ? "\uE896" : "\uE73E";
        preset.Mark.Foreground = new SolidColorBrush(palette.PresetMark(swatch));
        preset.Mark.Visibility = savingPreset || selected ? Visibility.Visible : Visibility.Collapsed;
        preset.Label.Text = name;
        preset.Label.Foreground = selected ? palette.Text : palette.Muted;
        preset.Label.FontWeight = selected ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Medium;
        var action = savingPreset ? $"Overwrite {name} preset" : name;
        AutomationProperties.SetName(preset.Choice, selected ? $"{name}, selected preset" : action);
        ToolTipService.SetToolTip(preset.Host, action);
    }

    private PresetButton BuildPresetButton(string id)
    {
        var choice = new PresetChoice(() => _ = ApplyPreset(true, id)) { GroupName = "Presets" };
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        EmberControls.Style(choice, palette, $"Preset-{id}", id, clear);
        choice.HorizontalAlignment = HorizontalAlignment.Stretch;
        choice.VerticalAlignment = VerticalAlignment.Stretch;
        choice.Padding = new Thickness(0);
        choice.MinWidth = 0;
        choice.Opacity = 0.01;
        var mark = EmberControls.Symbol("\uE73E", palette.Text, 12);
        var swatch = new Border
        {
            Height = 34, CornerRadius = new CornerRadius(12), BorderBrush = palette.Band, Child = mark,
        };
        var text = EmberControls.PopoverLabel("", palette.Muted, 10.5);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.TextWrapping = TextWrapping.Wrap;
        text.TextAlignment = TextAlignment.Center;
        var visual = new StackPanel { Spacing = 5, IsHitTestVisible = false, Children = { swatch, text } };
        var host = new Grid { Background = clear, Children = { visual, choice } };
        AutomationProperties.SetAccessibilityView(visual, AccessibilityView.Raw);
        choice.GotFocus += (_, _) =>
        {
            if (choice.FocusState is FocusState.Keyboard or FocusState.Programmatic)
            {
                host.BorderBrush = palette.Text;
                host.BorderThickness = new Thickness(1);
            }
        };
        choice.LostFocus += (_, _) => host.BorderThickness = new Thickness(0);

        async Task ApplyPreset(bool overwriting, string presetId)
        {
            int session = popupSession;
            if (await WritePendingInputs() &&
                await Send(new { command = overwriting ? "savePreset" : "preset", value = presetId }) &&
                session == popupSession)
            {
                savingPreset = false;
                ShowPresets();
            }
            else if (session == popupSession)
            {
                presetSignature = "";
                ShowPresets();
            }
        }

        choice.Checked += async (_, _) =>
        {
            if (!paintingPresets && !savingPreset)
                await ApplyPreset(false, id);
        };
        choice.Click += async (_, _) =>
        {
            if (savingPreset)
                await ApplyPreset(true, id);
        };
        choice.PreviewKeyDown += (_, args) =>
        {
            int direction = args.Key switch
            {
                VirtualKey.Left or VirtualKey.Up => -1,
                VirtualKey.Right or VirtualKey.Down => 1,
                _ => 0,
            };
            if (savingPreset || direction == 0 || presetButtons.Count < 2)
                return;
            args.Handled = true;
            int index = presetButtons.FindIndex(preset => preset.Choice == choice);
            var next = presetButtons[(index + direction + presetButtons.Count) % presetButtons.Count];
            next.Choice.Focus(FocusState.Keyboard);
            next.Choice.IsChecked = true;
        };
        presets.ColumnDefinitions.Add(new ColumnDefinition());
        EmberControls.Column(presets, host, presets.ColumnDefinitions.Count - 1);
        return new(id, host, choice, swatch, mark, text);
    }

    private sealed record DisplayIdentity(string Key, string Name, int Number);
    private sealed record DisplayRow(DisplayIdentity Identity, TextBlock Name, FontIcon Glyph, ToggleButton Invert, Grid InvertHost, EmberToggle Toggle);
    private sealed record PresetButton(string Id, Grid Host, PresetChoice Choice,
        Border Swatch, FontIcon Mark, TextBlock Label);

    private sealed class PresetChoice(Action overwrite) : RadioButton
    {
        public bool Overwriting { get; set; }

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this, overwrite);

        private sealed class Peer(PresetChoice choice, Action overwrite)
            : RadioButtonAutomationPeer(choice), IInvokeProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore() =>
                choice.Overwriting ? AutomationControlType.Button : base.GetAutomationControlTypeCore();

            protected override object GetPatternCore(PatternInterface pattern)
            {
                if (pattern == PatternInterface.Invoke)
                    return this;
                if (choice.Overwriting && pattern == PatternInterface.SelectionItem)
                    return null!;
                return base.GetPatternCore(pattern);
            }

            public void Invoke()
            {
                if (!choice.IsEnabled)
                    return;
                if (choice.Overwriting)
                    overwrite();
                else
                    choice.IsChecked = true;
            }
        }
    }
}
