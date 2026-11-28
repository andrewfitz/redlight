using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace RedlightShell;

internal sealed class EmberLevel : StackPanel
{
    private readonly EmberPalette palette;
    private readonly string channel;
    private readonly string title;
    private readonly TextBlock readout;
    private readonly Button reset;
    private readonly Slider slider;
    private readonly Grid track;
    private readonly Border fill;
    private readonly Border handle;
    private readonly Canvas flags;
    private readonly Flag lowFlag;
    private readonly Flag highFlag;
    private readonly SolidColorBrush paint = new();
    private readonly Action<string, double> changing;
    private readonly Action<string, bool, double> limitChanging;
    private double low;
    private double high = 100;
    private double dragFrom;
    private double dragDistance;
    private bool updating;
    private bool hasLimits;
    private bool colorEnabled;
    private string? alternateReadout;

    public EmberToggle? Toggle { get; }
    public bool EditingLimit { get; private set; }

    public EmberLevel(EmberPalette palette, string channel, string title,
                      Action<string, double> changing, Action<string, bool, double> limitChanging,
                      Action<string> resetLevel)
    {
        this.palette = palette;
        this.channel = channel;
        this.title = title;
        this.changing = changing;
        this.limitChanging = limitChanging;
        Spacing = 4;

        var header = new Grid { Height = 21, ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        EmberControls.Column(header, EmberControls.Label(title, palette.Muted, 12), 0);
        reset = EmberControls.Button(palette, "↺", $"Reset-{channel}", $"Reset {title}");
        reset.Width = 23;
        reset.MinWidth = 23;
        reset.Height = 22;
        reset.MinHeight = 20;
        reset.Padding = new Thickness(0);
        reset.Click += (_, _) => resetLevel(channel);
        if (channel == "saturation")
        {
            Toggle = new EmberToggle(palette, "SaturationEnabled", "Saturation filter");
            Toggle.MinHeight = 20;
            Toggle.Padding = new Thickness(1, 1, 1, 1);
            EmberControls.Column(header, Toggle, 1);
        }
        else
        {
            EmberControls.Column(header, reset, 1);
        }
        readout = EmberControls.Label("", palette.Text, 12, true);
        EmberControls.Column(header, readout, 2);
        Children.Add(header);

        track = new Grid { Height = 25, Background = palette.Surface, CornerRadius = new CornerRadius(8) };
        var art = new Grid { IsHitTestVisible = false };
        fill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(8),
            Background = paint,
        };
        handle = new Border
        {
            Width = 4, Height = 15, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left,
            Background = palette.AccentInk,
        };
        art.Children.Add(fill);
        art.Children.Add(handle);
        track.Children.Add(art);

        slider = PercentSlider(title, $"Slider-{channel}");
        slider.Margin = new Thickness(0, -5, 0, -5);
        slider.MinHeight = 0;
        slider.Height = 35;
        slider.HorizontalAlignment = HorizontalAlignment.Stretch;
        slider.IsThumbToolTipEnabled = false;
        slider.Opacity = 0.01;
        slider.GotFocus += (_, _) =>
        {
            track.BorderBrush = palette.Line;
            track.BorderThickness = new Thickness(2);
        };
        slider.LostFocus += (_, _) => track.BorderThickness = new Thickness(0);
        slider.ValueChanged += (_, args) =>
        {
            if (!updating)
            {
                alternateReadout = null;
                changing(channel, args.NewValue);
            }
            Repaint();
        };
        track.Children.Add(slider);
        Children.Add(track);

        flags = new Canvas { Height = 23, Visibility = Visibility.Collapsed };
        lowFlag = CreateFlag(false);
        highFlag = CreateFlag(true);
        flags.Children.Add(lowFlag.Body);
        flags.Children.Add(highFlag.Body);
        Children.Add(flags);
        track.SizeChanged += (_, _) => Repaint();
        flags.SizeChanged += (_, _) => Repaint();
    }

    public void Update(double value, bool enabled, bool vivid, bool canReset, double? min,
                       double? max, string? formattedValue, bool keepLocal)
    {
        updating = true;
        slider.IsEnabled = enabled;
        colorEnabled = vivid;
        reset.IsEnabled = enabled;
        reset.Visibility = canReset ? Visibility.Visible : Visibility.Collapsed;
        if (!keepLocal)
        {
            alternateReadout = formattedValue;
            slider.Value = Percent(value);
        }
        hasLimits = min.HasValue && max.HasValue;
        flags.Visibility = hasLimits ? Visibility.Visible : Visibility.Collapsed;
        if (!EditingLimit && !keepLocal)
        {
            low = Percent(min ?? 0);
            high = Percent(max ?? 100);
        }
        lowFlag.Thumb.IsEnabled = enabled;
        highFlag.Thumb.IsEnabled = enabled;
        track.Opacity = enabled ? 1 : 0.65;
        updating = false;
        Repaint();
    }

    public void Repaint()
    {
        var value = slider.Value;
        readout.Text = alternateReadout ?? $"{value:0}%";
        readout.Foreground = colorEnabled ? palette.Text : palette.Muted;
        var width = track.ActualWidth;
        if (width >= 16)
        {
            const double handleGutter = 7;
            var x = handleGutter + (width - 2 * handleGutter) * value / 100;
            fill.Width = Math.Min(width, x + handleGutter);
            handle.Margin = new Thickness(x - 2, 0, 0, 0);
        }
        paint.Color = palette.HighContrast ? palette.Accent.Color : colorEnabled
            ? channel == "whitepoint"
                ? EmberPalette.Blend(palette.Surface.Color, palette.Accent.Color, 0.36 + 0.64 * value / 100)
                : palette.Accent.Color
            : palette.Muted.Color;
        if (hasLimits && flags.ActualWidth >= 52)
        {
            lowFlag.Text.Text = $"{low:0}%";
            highFlag.Text.Text = $"{high:0}%";
            PlaceFlag(lowFlag, low);
            PlaceFlag(highFlag, high);
            if (Math.Abs(Position(low) - Position(high)) < 40)
            {
                var middle = Math.Clamp((Position(low) + Position(high)) / 2, 20, flags.ActualWidth - 60);
                Canvas.SetLeft(lowFlag.Body, middle - 20);
                Canvas.SetLeft(highFlag.Body, middle + 20);
            }
            AutomationProperties.SetHelpText(lowFlag.Thumb, $"Low limit {low:0}%. Drag or press Enter to edit.");
            AutomationProperties.SetHelpText(highFlag.Thumb, $"High limit {high:0}%. Drag or press Enter to edit.");
        }
    }

    private void PlaceFlag(Flag flag, double value) => Canvas.SetLeft(flag.Body, Position(value));
    private double Position(double value) => Math.Clamp(
        7 + (flags.ActualWidth - 14) * value / 100 - 20, 0, flags.ActualWidth - 40);

    private Flag CreateFlag(bool upper)
    {
        var bound = upper ? "high" : "low";
        var name = $"{title} {bound} limit";
        var text = EmberControls.Label("", palette.Text, 11, true);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        var body = new Grid { Width = 40, Height = 23 };
        var plate = new Border
        {
            Margin = new Thickness(0, 5, 0, 0), Background = palette.Raised,
            CornerRadius = new CornerRadius(6), Child = text, IsHitTestVisible = false,
        };
        var tip = new Polygon
        {
            Points = new PointCollection
            {
                new global::Windows.Foundation.Point(16, 6),
                new global::Windows.Foundation.Point(20, 0),
                new global::Windows.Foundation.Point(24, 6),
            },
            Fill = palette.Raised,
            IsHitTestVisible = false,
        };
        var thumb = new Thumb
        {
            IsTabStop = true, Opacity = 0.01,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        thumb.GotFocus += (_, _) =>
        {
            plate.BorderBrush = palette.Line;
            plate.BorderThickness = new Thickness(1);
        };
        thumb.LostFocus += (_, _) => plate.BorderThickness = new Thickness(0);
        body.Children.Add(tip);
        body.Children.Add(plate);
        body.Children.Add(thumb);
        AutomationProperties.SetAutomationId(thumb, $"Limit-{channel}-{bound}");
        AutomationProperties.SetName(thumb, name);
        thumb.DragStarted += (_, _) =>
        {
            EditingLimit = true;
            dragFrom = upper ? high : low;
            dragDistance = 0;
        };
        thumb.DragDelta += (_, args) =>
        {
            dragDistance += args.HorizontalChange;
            var next = ClampLimit(upper, dragFrom + 100 * dragDistance / Math.Max(1, flags.ActualWidth - 14));
            SetLocalLimit(upper, next);
        };
        thumb.DragCompleted += (_, args) =>
        {
            EditingLimit = false;
            var next = upper ? high : low;
            if (args.Canceled)
                SetLocalLimit(upper, dragFrom);
            else if (Math.Abs(dragDistance) < 2)
                EditLimit(thumb, upper);
            else if (next != dragFrom)
                limitChanging(channel, upper, next);
        };
        thumb.KeyDown += (_, args) =>
        {
            if (args.Key is global::Windows.System.VirtualKey.Enter or global::Windows.System.VirtualKey.Space)
            {
                args.Handled = true;
                EditLimit(thumb, upper);
            }
            else if (args.Key is global::Windows.System.VirtualKey.Left or global::Windows.System.VirtualKey.Right)
            {
                args.Handled = true;
                var change = args.Key == global::Windows.System.VirtualKey.Left ? -1 : 1;
                var next = ClampLimit(upper, (upper ? high : low) + change);
                SetLocalLimit(upper, next);
                limitChanging(channel, upper, next);
            }
        };
        return new Flag(body, thumb, text);
    }

    private void EditLimit(Thumb anchor, bool upper)
    {
        var direction = upper ? "high" : "low";
        var name = $"{title} {direction} limit";
        var editor = PercentSlider(name, $"EditLimit-{channel}-{direction}");
        editor.Width = 170;
        editor.Minimum = upper ? low : 0;
        editor.Maximum = upper ? 100 : high;
        editor.Value = upper ? high : low;
        var read = EmberControls.Label($"{editor.Value:0}%", palette.Text, 12, true);
        editor.ValueChanged += (_, args) => read.Text = $"{args.NewValue:0}%";
        var apply = EmberControls.Button(palette, "Apply", $"ApplyLimit-{channel}-{direction}");
        var flyout = new Flyout
        {
            Content = new StackPanel
            {
                Spacing = 5,
                Children = { EmberControls.Label(name, palette.Text, 13, true), read, editor, apply },
            },
        };
        apply.Click += (_, _) =>
        {
            var value = ClampLimit(upper, editor.Value);
            SetLocalLimit(upper, value);
            limitChanging(channel, upper, value);
            flyout.Hide();
        };
        flyout.Opened += (_, _) => editor.Focus(FocusState.Programmatic);
        flyout.ShowAt(anchor);
    }

    private void SetLocalLimit(bool upper, double value)
    {
        if (upper)
            high = value;
        else
            low = value;
        Repaint();
    }

    private double ClampLimit(bool upper, double value) =>
        Math.Clamp(Percent(value), upper ? low : 0, upper ? 100 : high);

    private static double Percent(double value) => Math.Round(Math.Clamp(value, 0, 100));

    private sealed record Flag(Grid Body, Thumb Thumb, TextBlock Text);

    private static Slider PercentSlider(string label, string id)
    {
        var control = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 1, SmallChange = 1, LargeChange = 10 };
        AutomationProperties.SetName(control, label);
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
