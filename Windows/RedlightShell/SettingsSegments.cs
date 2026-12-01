using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace RedlightShell;

internal sealed class SettingsSegments : Grid
{
    private readonly EmberPalette palette;
    private readonly ToggleButton[] buttons;
    private readonly SolidColorBrush checkedBackground = new();
    private readonly SolidColorBrush checkedForeground = new();
    private int selectedIndex;
    private bool updating;

    public event Action<int>? Selected;

    public SettingsSegments(EmberPalette palette, string id, (string Label, string Name)[] options,
        int selected, bool compact = false)
    {
        this.palette = palette;
        Background = palette.Strong;
        var radius = compact ? 8 : 10;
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
            EmberControls.Style(button, palette, $"{id}-{index}", option.Name,
                toggleBrushes: new(checkedBackground, checkedForeground));
            button.Padding = compact ? new Thickness(4, 2, 4, 2) : new Thickness(8, 4, 8, 4);
            button.MinHeight = compact ? 24 : 30;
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
        checkedBackground.Color = (palette.HighContrast ? palette.Accent : palette.Raised).Color;
        checkedForeground.Color = (palette.HighContrast ? palette.AccentInk : palette.Text).Color;
        updating = true;
        try
        {
            for (var position = 0; position < buttons.Length; position++)
            {
                var button = buttons[position];
                var selected = index == position;
                button.IsChecked = selected;
                button.Background = selected ? checkedBackground : palette.Strong;
                button.Foreground = selected ? checkedForeground : palette.Muted;
            }
        }
        finally { updating = false; }
    }

    public void SetEnabled(bool enabled)
    {
        foreach (var button in buttons)
            button.IsEnabled = enabled;
    }
}
