using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;

namespace RedlightShell;

internal sealed class EmberLevel : StackPanel
{
    private readonly EmberPalette palette;
    private readonly string channel;
    private readonly string title;
    private readonly TextBlock readout;
    private readonly Button reset;
    private readonly TextBlock? globalSaturation;
    private readonly Slider slider;
    private readonly Grid track;
    private readonly Border band;
    private readonly Border fill;
    private readonly Border handle;
    private readonly Canvas flags;
    private readonly Flag lowFlag;
    private readonly Flag highFlag;
    private readonly SolidColorBrush paint = new();
    private readonly SolidColorBrush mark = new();
    private readonly Action<string, double> changing;
    private readonly Action<string, bool, double> limitChanging;
    private readonly Action<string, double?>? previewLimit;
    private Func<double, string?>? valueFormatter;
    private uint? pointerId;
    private Thumb? draggedFlag;
    private double? limitPreviewValue;
    private double low;
    private double high = 100;
    private double dragFrom;
    private double dragDistance;
    private bool updating;
    private bool hasLimits;
    private bool colorEnabled;
    private string? alternateReadout;

    public EmberToggle? Toggle { get; }
    public bool EditingLimit => draggedFlag is not null;

    public event Action? SliderInteractionStarted;
    public event Action? SliderInteractionEnded;

    public EmberLevel(EmberPalette palette, string channel, string title,
                      Action<string, double> changing, Action<string, bool, double> limitChanging,
                      Action<string> resetLevel, Action<string, double?>? previewLimit = null)
    {
        this.palette = palette;
        this.channel = channel;
        this.title = title;
        this.changing = changing;
        this.limitChanging = limitChanging;
        this.previewLimit = previewLimit;
        Spacing = 4;

        var header = new Grid { Height = 16, ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        EmberControls.Column(header, EmberControls.PopoverLabel(title, palette.Muted, 12), 0);
        reset = EmberControls.Button(palette, "↺", $"Reset-{channel}", $"Reset {title}");
        reset.Width = 18;
        reset.MinWidth = 18;
        reset.Height = 18;
        reset.MinHeight = 0;
        reset.FontSize = 11;
        reset.Padding = new Thickness(0);
        reset.Click += (_, _) => resetLevel(channel);
        if (channel == "saturation")
        {
            Toggle = new EmberToggle(palette, "SaturationEnabled", "Saturation filter", height: 16);
            Toggle.Input.MinHeight = 16;
            EmberControls.Column(header, Toggle, 1);
            globalSaturation = EmberControls.PopoverLabel("Global", palette.Muted, 11);
            globalSaturation.Visibility = Visibility.Collapsed;
            EmberControls.Column(header, globalSaturation, 1);
        }
        EmberControls.Column(header, reset, 1);
        readout = EmberControls.PopoverLabel("", palette.Text, 12, true);
        EmberControls.Column(header, readout, 2);
        Children.Add(header);

        track = new Grid { Height = 24, Background = palette.Surface, CornerRadius = new CornerRadius(8) };
        var art = new Grid { IsHitTestVisible = false };
        band = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(8),
            Background = palette.Band,
        };
        art.Children.Add(band);
        fill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(8),
            Background = paint, BorderBrush = palette.Line,
        };
        handle = new Border
        {
            Width = 4, Height = 14, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left,
            Background = mark,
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
            if (slider.FocusState != FocusState.Keyboard)
                return;
            track.BorderBrush = palette.Text;
            track.BorderThickness = new Thickness(2);
        };
        slider.LostFocus += (_, _) => track.BorderThickness = new Thickness(0);
        slider.AddHandler(PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            if (pointerId is null)
            {
                pointerId = args.Pointer.PointerId;
                SliderInteractionStarted?.Invoke();
            }
        }), true);
        var finished = new PointerEventHandler((_, args) =>
        {
            if (pointerId == args.Pointer.PointerId)
                FinishSlider();
        });
        slider.AddHandler(PointerReleasedEvent, finished, true);
        slider.AddHandler(PointerCanceledEvent, finished, true);
        slider.AddHandler(PointerCaptureLostEvent, finished, true);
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

        flags = new Canvas { Height = 22, Margin = new Thickness(0, -1, 0, 0), Visibility = Visibility.Collapsed };
        lowFlag = CreateFlag(false);
        highFlag = CreateFlag(true);
        flags.Children.Add(lowFlag.Body);
        flags.Children.Add(highFlag.Body);
        Children.Add(flags);
        Unloaded += (_, _) => CancelInteraction();
        track.SizeChanged += (_, _) => Repaint();
        flags.SizeChanged += (_, _) => Repaint();
    }

    public void Update(double value, bool enabled, bool vivid, bool canReset, double? min,
                       double? max, string? formattedValue, bool keepLocal)
    {
        if (!enabled || !min.HasValue || !max.HasValue)
            draggedFlag?.CancelDrag();
        if (!enabled)
            FinishSlider();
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
        var value = limitPreviewValue ?? slider.Value;
        readout.Text = valueFormatter?.Invoke(value) ?? alternateReadout ?? $"{value:0}%";
        readout.Foreground = colorEnabled ? palette.Text : palette.Muted;
        var width = track.ActualWidth;
        if (width >= 16)
        {
            const double handleGutter = 7;
            var x = handleGutter + (width - 2 * handleGutter) * value / 100;
            fill.Width = Math.Min(width, x + handleGutter);
            var upperEnd = 2 * handleGutter + (width - 2 * handleGutter) * high / 100;
            band.Width = Math.Min(width, upperEnd);
            band.Visibility = hasLimits && low < high && upperEnd > fill.Width
                ? Visibility.Visible : Visibility.Collapsed;
            handle.Margin = new Thickness(x - 2, 0, 0, 0);
        }
        paint.Color = palette.HighContrast ? palette.Accent.Color : colorEnabled
            ? channel == "whitepoint" ? palette.WhitepointFill(value) : palette.Accent.Color
            : palette.QuietSlider.Color;
        mark.Color = palette.Grabber(paint.Color, quiet: !colorEnabled);
        fill.BorderThickness = new Thickness(!palette.IsDark && !palette.HighContrast &&
            Math.Min(EmberPalette.Contrast(paint.Color, palette.Surface.Color),
                EmberPalette.Contrast(paint.Color, palette.Band.Color)) < 1.45 ? 1 : 0);
        if (hasLimits && flags.ActualWidth >= 96)
        {
            lowFlag.Text.Text = FormatValue(low);
            highFlag.Text.Text = FormatValue(high);
            lowFlag.Body.Width = FlagWidth(lowFlag, low);
            highFlag.Body.Width = FlagWidth(highFlag, high);
            var left = Position(low, lowFlag.Body.Width);
            var right = Position(high, highFlag.Body.Width);
            const int gap = 3;
            if (left + lowFlag.Body.Width + gap > right)
            {
                var widthNeeded = lowFlag.Body.Width + highFlag.Body.Width + gap;
                left = Math.Clamp((left + right + highFlag.Body.Width - widthNeeded) / 2,
                    0, Math.Max(0, flags.ActualWidth - widthNeeded));
                right = left + lowFlag.Body.Width + gap;
            }
            PlaceFlag(lowFlag, low, left);
            PlaceFlag(highFlag, high, right);
            AutomationProperties.SetHelpText(lowFlag.Thumb, $"Low limit {lowFlag.Text.Text}. Drag or press Enter to edit.");
            AutomationProperties.SetHelpText(highFlag.Thumb, $"High limit {highFlag.Text.Text}. Drag or press Enter to edit.");
        }
    }

    public void SetAppRuleContext(string? name, bool hasSaturation)
    {
        AutomationProperties.SetName(slider, name is null ? title : $"{title} for {name}");
        if (Toggle is null || globalSaturation is null)
            return;

        Toggle.Visibility = name is null ? Visibility.Visible : Visibility.Collapsed;
        globalSaturation.Visibility = name is not null && !hasSaturation ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(reset, name is null ? $"Reset {title}" : $"Use global saturation for {name}");
    }

    public void SetValueFormatter(Func<double, string?>? formatter) => valueFormatter = formatter;

    public void CancelInteraction()
    {
        draggedFlag?.CancelDrag();
        FinishSlider();
    }

    private void FinishSlider()
    {
        if (pointerId is null)
            return;
        pointerId = null;
        SliderInteractionEnded?.Invoke();
    }

    private void Preview(double? value)
    {
        limitPreviewValue = value;
        previewLimit?.Invoke(channel, value);
        Repaint();
    }

    private string FormatValue(double value) => valueFormatter?.Invoke(value) ?? $"{value:0}%";

    private double FlagWidth(Flag flag, double value)
    {
        if (valueFormatter is null)
            return value < 10 ? 30 : value < 100 ? 37 : 45;
        flag.Text.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return Math.Clamp(Math.Ceiling(flag.Text.DesiredSize.Width) + 12, 30, 64);
    }

    private double LimitX(double value) => 7 + (flags.ActualWidth - 14) * value / 100;

    private double Position(double value, double width) => Math.Clamp(
        LimitX(value) - width / 2, 0, flags.ActualWidth - width);

    private void PlaceFlag(Flag flag, double value, double left)
    {
        Canvas.SetLeft(flag.Body, left);
        var x = Math.Clamp(LimitX(value) - left, 2, flag.Body.Width - 2);
        var points = flag.Tip.Points;
        points[0] = new global::Windows.Foundation.Point(Math.Max(0, x - 5), 7);
        points[1] = new global::Windows.Foundation.Point(x, 0);
        points[2] = new global::Windows.Foundation.Point(Math.Min(flag.Body.Width, x + 5), 7);
    }

    private Flag CreateFlag(bool upper)
    {
        var bound = upper ? "high" : "low";
        var name = $"{title} {bound} limit";
        var text = EmberControls.PopoverLabel("", palette.Muted, 11);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        var body = new Grid { Width = 37, Height = 22 };
        var plate = new Border
        {
            Margin = new Thickness(0, 6, 0, 0), Background = palette.Strong,
            CornerRadius = new CornerRadius(7), Child = text, IsHitTestVisible = false,
        };
        var tip = new Polygon
        {
            Points = new PointCollection
            {
                new global::Windows.Foundation.Point(16, 6),
                new global::Windows.Foundation.Point(20, 0),
                new global::Windows.Foundation.Point(24, 6),
            },
            Fill = palette.Strong,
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
            plate.BorderBrush = palette.Text;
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
            draggedFlag = thumb;
            dragFrom = upper ? high : low;
            dragDistance = 0;
            Preview(dragFrom);
        };
        thumb.DragDelta += (_, args) =>
        {
            dragDistance += args.HorizontalChange;
            var next = ClampLimit(upper, dragFrom + 100 * dragDistance / Math.Max(1, flags.ActualWidth - 14));
            SetLocalLimit(upper, next);
            Preview(next);
        };
        thumb.DragCompleted += (_, args) =>
        {
            if (draggedFlag != thumb)
                return;
            draggedFlag = null;
            var next = upper ? high : low;
            var openEditor = !args.Canceled && Math.Abs(dragDistance) < 2;
            if (args.Canceled || openEditor)
                SetLocalLimit(upper, dragFrom);
            else if (next != dragFrom)
                limitChanging(channel, upper, next);
            Preview(null);
            if (openEditor)
                EditLimit(thumb, upper);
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
        return new Flag(body, thumb, text, tip);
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
        var read = EmberControls.PopoverLabel(FormatValue(editor.Value), palette.Text, 12, true);
        editor.ValueChanged += (_, args) => read.Text = FormatValue(args.NewValue);
        var apply = EmberControls.Button(palette, "Apply", $"ApplyLimit-{channel}-{direction}");
        var flyout = new Flyout
        {
            Content = new StackPanel
            {
                Spacing = 5,
                Children = { EmberControls.PopoverLabel(name, palette.Text, 13, true), read, editor, apply },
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

    private sealed record Flag(Grid Body, Thumb Thumb, TextBlock Text, Polygon Tip);

    private static Slider PercentSlider(string label, string id)
    {
        var control = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 1, SmallChange = 1, LargeChange = 10 };
        AutomationProperties.SetName(control, label);
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
