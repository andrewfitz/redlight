using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace RedlightShell;

internal sealed partial class SettingsPage
{
    private static readonly string[] RuleKinds = ["pause", "hold", "shift", "colored"];

    private void BuildRules()
    {
        var saved = Card("Saved rules");
        var rules = Items(status, "appRules").ToArray();
        if (rules.Length == 0)
            saved.Children.Add(Body("No app rules saved."));

        var editor = Card("Add or edit a rule");
        var identity = Input("App identity", "RuleAppId", placeholder: "Executable path, name or package ID");
        var displayName = Input("Display name (optional)", "RuleAppName");
        var kind = Choice("When the app is active", "RuleKind", ["Pause Redlight", "Hold levels", "Shift levels", "Full color (no Saturation)"], 0, draft: true);
        var levels = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        var color = Input("Color (%)", "RuleColor", "50");
        var whitepoint = Input("White point (%)", "RuleWhitePoint", "75");
        var saturation = Input("Saturation (%, optional)", "RuleSaturation");
        var hasSaturation = Truth(Field(status, "capabilities"), "saturation");
        var levelHelp = Body("");
        levels.Children.Add(levelHelp);
        levels.Children.Add(color);
        levels.Children.Add(whitepoint);
        if (hasSaturation)
            levels.Children.Add(saturation);

        foregroundLabel = Body("");
        useForeground = ActionButton("Use recent app", "RuleUseForeground", () =>
        {
            var app = Field(status, "currentApp");
            identity.Text = Value(app, "bundleID") ?? "";
            displayName.Text = Value(app, "name") ?? "";
            kind.Focus(FocusState.Programmatic);
        });
        editor.Children.Add(foregroundLabel);
        editor.Children.Add(useForeground);
        if (owner is { } windowId)
        {
            var browse = EmberControls.Button(palette, "Choose an executable…", "RuleBrowse");
            browse.Click += async (_, _) =>
            {
                browse.IsEnabled = false;
                try
                {
                    await RunExternalDialog(async () =>
                    {
                        var picker = new FileOpenPicker();
                        WinRT.Interop.InitializeWithWindow.Initialize(picker, Microsoft.UI.Win32Interop.GetWindowFromWindowId(windowId));
                        picker.FileTypeFilter.Add(".exe");
                        if (await picker.PickSingleFileAsync() is { } file)
                        {
                            identity.Text = string.IsNullOrWhiteSpace(file.Path) ? file.Name : file.Path;
                            displayName.Text = System.IO.Path.GetFileNameWithoutExtension(file.Name);
                            kind.Focus(FocusState.Programmatic);
                        }
                    });
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
                {
                    Report("Windows could not open the executable picker. Enter the executable name to continue.");
                }
                finally { browse.IsEnabled = true; }
            };
            editor.Children.Add(browse);
        }
        editor.Children.Add(identity);
        editor.Children.Add(displayName);
        editor.Children.Add(kind);
        editor.Children.Add(levels);

        void UpdateKind()
        {
            levels.Visibility = kind.SelectedIndex is 0 or 3 ? Visibility.Collapsed : Visibility.Visible;
            levelHelp.Text = kind.SelectedIndex == 2
                ? "Add an offset from −100 to 100 to the current levels."
                : "Use fixed levels from 0 to 100.";
        }
        kind.SelectionChanged += (_, _) => UpdateKind();

        foreach (var rule in rules)
        {
            var id = Value(rule, "bundleID");
            if (id is null)
                continue;
            var name = Value(rule, "name") ?? id;
            var ruleData = Field(rule, "rule");
            var type = Array.FindIndex(RuleKinds, candidate => Field(ruleData, candidate).ValueKind == JsonValueKind.Object);
            if (type < 0)
                continue;

            var values = Field(ruleData, RuleKinds[type]);
            var line = type switch
            {
                1 => $"Hold color {RuleLevel(values, "color", "0")}%, white point {RuleLevel(values, "whitepoint", "0")}%",
                2 => $"Shift color {RuleLevel(values, "color", "0")}%, white point {RuleLevel(values, "whitepoint", "0")}%",
                3 => "Colored: full color, no Saturation",
                _ => "Pause",
            };
            if (Number(values, "saturation") is not null)
                line += $", saturation {RuleLevel(values, "saturation", "0")}%";
            saved.Children.Add(EmberControls.Label(name, palette.Text, 14, true));
            saved.Children.Add(Body(line));
            var row = new ActionWrapPanel();
            row.Children.Add(ActionButton("Edit", $"EditRule-{id}", () =>
            {
                identity.Text = id;
                displayName.Text = name;
                color.Text = RuleLevel(values, "color", type == 2 ? "0" : "50");
                whitepoint.Text = RuleLevel(values, "whitepoint", type == 2 ? "0" : "75");
                saturation.Text = RuleLevel(values, "saturation", "");
                kind.SelectedIndex = type;
                kind.Focus(FocusState.Programmatic);
            }, $"Edit rule for {name}"));
            row.Children.Add(CommandButton("Remove", $"RemoveRule-{id}",
                () => new { command = "appsRemove", bundleID = id }, $"Remove rule for {name}"));
            saved.Children.Add(row);
        }

        object? SaveRule()
        {
            var id = identity.Text.Trim();
            if (id.Length == 0)
            {
                Report("Enter an executable path, name or package app ID.");
                identity.Focus(FocusState.Programmatic);
                return null;
            }

            var type = kind.SelectedIndex;
            var key = RuleKinds[type];
            var values = new Dictionary<string, int>();
            if (type is 1 or 2)
            {
                var minimum = type == 1 ? 0 : -100;
                if (!Percent(color.Text, minimum, 100, out var c) ||
                    !Percent(whitepoint.Text, minimum, 100, out var w))
                {
                    Report($"Enter whole-number color and white point levels from {minimum} to 100.");
                    return null;
                }
                values["color"] = c;
                values["whitepoint"] = w;

                if (hasSaturation && !string.IsNullOrWhiteSpace(saturation.Text))
                {
                    if (!Percent(saturation.Text, minimum, 100, out var s))
                    {
                        Report($"Enter a whole-number saturation level from {minimum} to 100.");
                        return null;
                    }
                    values["saturation"] = s;
                }
                else if (!hasSaturation)
                {
                    var previous = rules.FirstOrDefault(rule =>
                        string.Equals(Value(rule, "bundleID"), id, StringComparison.OrdinalIgnoreCase));
                    if (Number(Field(Field(previous, "rule"), key), "saturation") is double oldSaturation)
                        values["saturation"] = (int)oldSaturation;
                }
            }

            return new
            {
                command = "appsSet",
                bundleID = id,
                name = displayName.Text.Trim(),
                rule = new Dictionary<string, Dictionary<string, int>> { [key] = values },
            };
        }
        editor.Children.Add(CommandButton("Save rule", "SaveRule", SaveRule,
            savedFields: ["RuleAppId", "RuleAppName", "RuleKind", "RuleColor", "RuleWhitePoint", "RuleSaturation"]));
        UpdateForeground();
    }

    private void UpdateForeground()
    {
        if (foregroundLabel is null || useForeground is null)
            return;
        var app = Field(status, "currentApp");
        var id = Value(app, "bundleID");
        var name = Value(app, "name") ?? id;
        foregroundLabel.Text = name is null ? "No recent app detected." : $"Recent app: {name}";
        useForeground.IsEnabled = id is not null;
    }

    private static string RuleLevel(JsonElement rule, string channel, string fallback) =>
        Number(rule, channel)?.ToString("0", CultureInfo.InvariantCulture) ?? fallback;
}
