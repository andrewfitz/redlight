using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace RedlightShell;

internal sealed class SettingsSegments : Grid
{
    private readonly EmberPalette palette;
    private readonly ToggleButton[] buttons;
    private int selectedIndex;
    private bool updating;

    public event Action<int>? Selected;

    public SettingsSegments(EmberPalette palette, string id, (string Label, string Name)[] options,
        int selected, double height)
    {
        this.palette = palette;
        Background = palette.Strong;
        var radius = height == 14 ? 8 : 10;
        CornerRadius = new CornerRadius(radius);
        VerticalAlignment = VerticalAlignment.Center;
        Padding = new Thickness(2);
        AutomationProperties.SetAutomationId(this, id);

        buttons = options.Select((option, index) =>
        {
            var button = new ToggleButton
            {
                Content = option.Label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            };
            EmberControls.Style(button, palette, $"{id}-{index}", option.Name);
            button.Padding = new Thickness(0);
            button.MinHeight = height;
            button.CornerRadius = new CornerRadius(radius - 2);
            void Changed(object sender, RoutedEventArgs args)
            {
                if (updating)
                    return;

                Select(selectedIndex);
                if (index != selectedIndex)
                    Selected?.Invoke(index);
            }
            button.Checked += Changed;
            button.Unchecked += Changed;
            ColumnDefinitions.Add(new ColumnDefinition());
            EmberControls.Column(this, button, index);
            return button;
        }).ToArray();
        Select(selected);
    }

    public void Select(int index)
    {
        selectedIndex = index;
        updating = true;
        for (var position = 0; position < buttons.Length; position++)
        {
            var button = buttons[position];
            var selected = index == position;
            button.IsChecked = selected;
            button.Background = selected ? palette.HighContrast ? palette.Accent : palette.Raised : palette.Strong;
            button.Foreground = selected ? palette.HighContrast ? palette.AccentInk : palette.Text : palette.Muted;
            foreach (var state in new[] { "", "PointerOver", "Pressed" })
            {
                EmberControls.SetButtonBrush(button, $"ToggleButtonBackgroundChecked{state}", button.Background);
                EmberControls.SetButtonBrush(button, $"ToggleButtonForegroundChecked{state}", button.Foreground);
            }
        }
        updating = false;
    }

    public void SetEnabled(bool enabled)
    {
        foreach (var button in buttons)
            button.IsEnabled = enabled;
    }
}
