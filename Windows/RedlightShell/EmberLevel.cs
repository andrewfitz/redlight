using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI.Core;
using Microsoft.UI.Input;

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
    private EmberLimitThumb? draggedFlag;
    private uint? flagPointer;
    private double? limitPreviewValue;
    private double low;
    private double high = 100;
    private double dragFrom;
    private double originalLow, originalHigh;
    private bool dragUpper, flagMoved;
    private double pointerStart, grabOffset, startLow, startHigh;
    private bool tookGrabber, pointerLive, hovered, keyFocus;
    private readonly Grid pointerSurface;
    private double flagStartX;
    private bool updating;
    private bool hasLimits;
    private bool colorEnabled;
    private string? alternateReadout;
    private FlagPaint? lastFlagPaint;

    public EmberToggle? Toggle { get; }
    public double Value => slider.Value;
    public bool DraggingValue => pointerId.HasValue;
    private bool followsPin, localPinValue;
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

        var header = new Grid { MinHeight = 24, ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        EmberControls.Column(header, EmberControls.PopoverLabel(title, palette.Muted, 12), 0);
        reset = EmberControls.Button(palette, "↺", $"Reset-{channel}", $"Reset {title}");
        reset.MinWidth = 24;
        reset.MinHeight = 24;
        ToolTipService.SetToolTip(reset, $"Reset {title}");
        reset.FontSize = 11;
        reset.Padding = new Thickness(0);
        reset.Click += (_, _) => resetLevel(channel);
        if (channel == "saturation")
        {
            Toggle = new EmberToggle(palette, "SaturationEnabled", "Saturation filter", height: 16);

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
            Background = palette.Band, BorderBrush = palette.Text,
        };
        art.Children.Add(band);
        fill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(8),
            Background = paint, BorderBrush = palette.Text,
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
            keyFocus = slider.FocusState == FocusState.Keyboard;
            Repaint();
        };
        slider.LostFocus += (_, _) => { keyFocus = false; Repaint(); };
        slider.PreviewKeyDown += (_, args) =>
        {
            if (KeyValue(args.Key, slider.Value) is not { } next) return;
            args.Handled = true;
            keyFocus = true;
            Repaint();
            slider.Value = Math.Clamp(EmberSliderMath.Percent(next), slider.Minimum, slider.Maximum);
        };
        slider.ValueChanged += (_, args) =>
        {
            if (updating)
                return;
            alternateReadout = null;
            localPinValue = followsPin;
            changing(channel, args.NewValue);
            Repaint();
        };
        track.Children.Add(slider);
        pointerSurface = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Margin = new Thickness(0, -4, 0, -4), ManipulationMode = ManipulationModes.None };
        track.Children.Add(pointerSurface);
        pointerSurface.PointerEntered += (_, _) => { hovered = true; Repaint(); };
        pointerSurface.PointerExited += (_, _) => { hovered = false; Repaint(); };
        pointerSurface.PointerPressed += (_, args) =>
        {
            var point = args.GetCurrentPoint(track);
            if (!slider.IsEnabled || pointerId.HasValue || !point.Properties.IsLeftButtonPressed ||
                !pointerSurface.CapturePointer(args.Pointer)) return;
            pointerId = args.Pointer.PointerId;
            pointerStart = point.Position.X;
            grabOffset = LimitX(slider.Value, track.ActualWidth) - pointerStart;
            tookGrabber = Math.Abs(grabOffset) <= 5;
            pointerLive = !tookGrabber;
            startLow = low;
            startHigh = high;
            keyFocus = false;
            slider.Focus(FocusState.Pointer);
            Repaint();
            SliderInteractionStarted?.Invoke();
            MovePointer(pointerStart);
            args.Handled = true;
        };
        pointerSurface.PointerMoved += (_, args) =>
        {
            if (args.Pointer.PointerId == pointerId)
                MovePointer(args.GetCurrentPoint(track).Position.X);
        };
        pointerSurface.PointerReleased += (_, args) =>
        {
            if (args.Pointer.PointerId != pointerId) return;
            MovePointer(args.GetCurrentPoint(track).Position.X);
            FinishSlider();
            args.Handled = true;
        };
        pointerSurface.PointerCaptureLost += (_, args) => { if (args.Pointer.PointerId == pointerId) FinishSlider(); };
        pointerSurface.PointerCanceled += (_, args) => { if (args.Pointer.PointerId == pointerId) FinishSlider(); };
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
                       double? max, string? formattedValue, bool keepLocal, double? shiftBaseline = null)
    {
        if (!enabled || !min.HasValue || !max.HasValue)
            FinishFlag(canceled: true);
        if (!enabled)
            FinishSlider();
        updating = true;
        slider.IsEnabled = enabled;
        colorEnabled = vivid;
        reset.IsEnabled = enabled;
        reset.Visibility = canReset ? Visibility.Visible : Visibility.Collapsed;
        var range = EmberSliderMath.InputRange(min, max, shiftBaseline);
        // Grow first so a disjoint change of context never assigns an inverted range.
        slider.Maximum = Math.Max(slider.Maximum, range.Max);
        slider.Minimum = range.Min;
        slider.Maximum = range.Max;
        followsPin = shiftBaseline is null && min.HasValue && min == max;
        if (!keepLocal && !DraggingValue)
        {
            localPinValue = false;
            alternateReadout = formattedValue;
            slider.Value = Math.Clamp(Percent(value), range.Min, range.Max);
        }
        hasLimits = min.HasValue && max.HasValue;
        flags.Visibility = hasLimits ? Visibility.Visible : Visibility.Collapsed;
        if (!EditingLimit && !keepLocal)
        {
            low = Percent(min ?? 0);
            high = Percent(max ?? 100);
        }
        lowFlag.Host.IsEnabled = enabled;
        highFlag.Host.IsEnabled = enabled;
        track.Opacity = enabled || palette.HighContrast ? 1 : 0.65;
        updating = false;
        Repaint();
    }

    public void Repaint()
    {
        var value = limitPreviewValue ?? slider.Value;
        readout.Text = valueFormatter?.Invoke(slider.Value) ?? alternateReadout ?? $"{slider.Value:0}%";
        var spoken = readout.Text.EndsWith('%') ? $"{readout.Text.TrimEnd('%')} percent" :
            readout.Text.EndsWith(" K", StringComparison.Ordinal) ? $"{readout.Text[..^2]} kelvin" : readout.Text;
        AutomationProperties.SetItemStatus(slider, spoken.StartsWith('≈')
            ? $"Approximately {spoken[1..]}" : spoken.StartsWith("< ", StringComparison.Ordinal)
                ? $"Less than {spoken[2..]}" : spoken);
        readout.Foreground = colorEnabled ? palette.Text : palette.Muted;
        var pressed = pointerId.HasValue;
        var over = hovered && slider.IsEnabled;
        handle.Width = keyFocus ? 6 : pressed || over ? 5 : 4;
        handle.Height = keyFocus ? 20 : pressed ? 18 : over ? 16 : 14;
        handle.CornerRadius = new CornerRadius(handle.Width / 2);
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
            handle.Margin = new Thickness(x - handle.Width / 2, 0, 0, 0);
        }
        RepaintTint(value);
        RepaintFlags();
    }

    public void RepaintTint() => RepaintTint(limitPreviewValue ?? slider.Value);

    private void RepaintTint(double value)
    {
        var pressed = pointerId.HasValue;
        var tint = palette.HighContrast ? palette.Accent.Color : colorEnabled
            ? channel == "whitepoint" ? palette.WhitepointFill(value) : palette.Accent.Color
            : palette.QuietSlider.Color;
        paint.Color = palette.HighContrast && !slider.IsEnabled ? palette.Disabled.Color : tint;
        track.BorderThickness = new Thickness(palette.HighContrast ? 1 : 0);
        track.BorderBrush = slider.IsEnabled ? palette.Text : palette.Disabled;
        band.BorderThickness = new Thickness(palette.HighContrast ? 1 : 0);
        band.BorderBrush = track.BorderBrush;
        mark.Color = palette.HighContrast && !slider.IsEnabled ? palette.Background.Color :
            (keyFocus || pressed) && !palette.HighContrast ? EmberPalette.BestInk(tint)
            : palette.Grabber(tint, quiet: !colorEnabled);
        fill.BorderThickness = new Thickness(!palette.HighContrast &&
            Math.Min(EmberPalette.Contrast(tint, palette.Surface.Color),
                EmberPalette.Contrast(tint, palette.Band.Color)) < 3 ? 1 : 0);
    }

    private void RepaintFlags()
    {
        var width = flags.ActualWidth;
        if (hasLimits && width >= 96)
        {
            var pinned = low == high;
            // Preserve the capturing or focused chip through a merge. The other chip
            // leaves both the tab order and the automation tree until the band reopens.
            var showUpper = pinned && (draggedFlag == highFlag.Host ||
                draggedFlag is null && highFlag.Host.FocusState == FocusState.Keyboard);
            var drawPinAtValue = followsPin && localPinValue && pinned && !EditingLimit;
            var drawnLow = drawPinAtValue ? slider.Value : low;
            var drawnHigh = drawPinAtValue ? slider.Value : high;
            var lowText = valueFormatter?.Invoke(drawnLow);
            var highText = valueFormatter?.Invoke(drawnHigh);
            var next = new FlagPaint(width, low, high, drawnLow, drawnHigh, showUpper,
                valueFormatter is not null, lowText, highText, draggedFlag, palette.HighContrast, slider.IsEnabled);
            // Mutating the polygon points invalidates its geometry even when the tip has not moved.
            if (lastFlagPaint == next)
                return;
            lastFlagPaint = next;

            lowFlag.Body.Visibility = pinned && showUpper ? Visibility.Collapsed : Visibility.Visible;
            highFlag.Body.Visibility = pinned && !showUpper ? Visibility.Collapsed : Visibility.Visible;
            lowFlag.Text.Text = (pinned ? "Fixed " : "") + (lowText ?? $"{drawnLow:0}%");
            highFlag.Text.Text = (pinned ? "Fixed " : "") + (highText ?? $"{drawnHigh:0}%");
            var maxFlagWidth = pinned ? width : (width - 6) / 2;
            SizeFlag(lowFlag, maxFlagWidth);
            SizeFlag(highFlag, maxFlagWidth);
            PaintFlag(lowFlag);
            PaintFlag(highFlag);
            flags.Height = Math.Max(lowFlag.Body.Height, highFlag.Body.Height);
            var left = Position(drawnLow, lowFlag.Body.Width);
            var right = Position(drawnHigh, highFlag.Body.Width);
            var gap = Math.Max(6, 46 - (lowFlag.Body.Width + highFlag.Body.Width) / 2);
            if (!pinned && left + lowFlag.Body.Width + gap > right)
            {
                var widthNeeded = lowFlag.Body.Width + highFlag.Body.Width + gap;
                left = Math.Clamp((left + right + highFlag.Body.Width - widthNeeded) / 2,
                    0, Math.Max(0, flags.ActualWidth - widthNeeded));
                right = left + lowFlag.Body.Width + gap;
            }
            AutomationProperties.SetItemStatus(lowFlag.Host, lowFlag.Text.Text);
            AutomationProperties.SetItemStatus(highFlag.Host, highFlag.Text.Text);
            PlaceFlag(lowFlag, drawnLow, left);
            PlaceFlag(highFlag, drawnHigh, right);
            AutomationProperties.SetHelpText(lowFlag.Host, $"Low limit {lowFlag.Text.Text}. Drag or press Enter to edit.");
            AutomationProperties.SetHelpText(highFlag.Host, $"High limit {highFlag.Text.Text}. Drag or press Enter to edit.");
        }
    }

    public void SetAppRuleContext(string? name, bool hasSaturation)
    {
        var label = name is null ? title : $"{title} for {name}";
        AutomationProperties.SetName(slider, label);
        AutomationProperties.SetName(lowFlag.Host, $"{label} minimum");
        AutomationProperties.SetName(highFlag.Host, $"{label} maximum");
        if (Toggle is null || globalSaturation is null)
            return;

        Toggle.Visibility = name is null ? Visibility.Visible : Visibility.Collapsed;
        globalSaturation.Visibility = name is not null && !hasSaturation ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(reset, name is null ? $"Reset {title}" : $"Use global saturation for {name}");
    }

    public void SetValueFormatter(Func<double, string?>? formatter) => valueFormatter = formatter;

    public void CancelInteraction()
    {
        FinishFlag(canceled: true);
        FinishSlider();
    }

    private void FinishSlider()
    {
        if (pointerId is null)
            return;
        pointerId = null;
        pointerSurface.ReleasePointerCaptures();
        Repaint();
        SliderInteractionEnded?.Invoke();
    }

    private void Preview(double? value)
    {
        limitPreviewValue = value;
        previewLimit?.Invoke(channel, value);
        Repaint();
    }

    private string FormatValue(double value) => valueFormatter?.Invoke(value) ?? $"{value:0}%";

    private static void SizeFlag(Flag flag, double maxWidth)
    {
        flag.Text.Measure(new global::Windows.Foundation.Size(maxWidth - 12, double.PositiveInfinity));
        flag.Body.Width = Math.Clamp(Math.Ceiling(flag.Text.DesiredSize.Width) + 12, 30, maxWidth);
        flag.Body.Height = Math.Max(24, Math.Ceiling(flag.Text.DesiredSize.Height) + 9);
    }

    private void PaintFlag(Flag flag)
    {
        var active = draggedFlag == flag.Host;
        flag.Plate.Background = active ? palette.ActionFill : palette.Strong;
        flag.Tip.Fill = flag.Plate.Background;
        flag.Text.Foreground = active ? palette.ActionInk : flag.Host.IsEnabled ? palette.Muted : palette.Disabled;
        flag.Text.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Medium;
    }

    private double LimitX(double value) => LimitX(value, flags.ActualWidth);
    private static double LimitX(double value, double width) => 7 + (width - 14) * value / 100;

    private void MovePointer(double x)
    {
        if (!pointerLive && Math.Abs(x - pointerStart) < 2) return;
        pointerLive = true;
        var handleX = x + (tookGrabber ? grabOffset : 0);
        var width = track.ActualWidth;
        var next = EmberSliderMath.PointerValue(handleX, width, !tookGrabber || x < pointerStart,
            !tookGrabber || x > pointerStart);
        if (hasLimits && startLow < startHigh)
        {
            var lowerDistance = low == startLow ? Math.Abs(handleX - LimitX(low, width)) : double.PositiveInfinity;
            var upperDistance = high == startHigh ? Math.Abs(handleX - LimitX(high, width)) : double.PositiveInfinity;
            if (Math.Min(lowerDistance, upperDistance) <= 1) next = lowerDistance <= upperDistance ? low : high;
        }
        next = Math.Clamp(next, slider.Minimum, slider.Maximum);
        if (slider.Value != next)
            slider.Value = next;
    }

    private static double? KeyValue(VirtualKey key, double current)
    {
        var shifted = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        var step = shifted ? 10 : 1;
        return key switch
        {
            VirtualKey.Left or VirtualKey.Down => current - step,
            VirtualKey.Right or VirtualKey.Up => current + step,
            VirtualKey.Home => 0, VirtualKey.End => 100,
            VirtualKey.PageDown => current - 10, VirtualKey.PageUp => current + 10,
            _ => null,
        };
    }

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
        text.TextAlignment = TextAlignment.Center;
        text.TextWrapping = TextWrapping.Wrap;
        var body = new Grid { Width = 37, Height = 24 };
        var plate = new Border
        {
            Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(6, 0, 6, 0), Background = palette.Strong,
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
        var peerHost = new EmberLimitThumb
        {
            Read = () => upper ? high : low,
            Write = proposed =>
            {
                var target = low == high ? EmberSliderMath.ResolvePinned(low, proposed - low, upper) : upper;
                var value = ClampLimit(target, proposed);
                if (value == (target ? high : low)) return;
                SetLocalLimit(target, value);
                limitChanging(channel, target, value);
            },
            ManipulationMode = ManipulationModes.None,
            IsTabStop = true, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch, Padding = new Thickness(0),
            Content = new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) },
        };
        peerHost.GotFocus += (_, _) =>
        {
            plate.BorderBrush = palette.Text;
            plate.BorderThickness = new Thickness(peerHost.FocusState == FocusState.Keyboard ? 1 : 0);
            Repaint();
        };
        peerHost.LostFocus += (_, _) => plate.BorderThickness = new Thickness(0);
        body.Children.Add(tip);
        body.Children.Add(plate);
        body.Children.Add(peerHost);
        AutomationProperties.SetName(peerHost, name);
        AutomationProperties.SetAutomationId(peerHost, $"Limit-{channel}-{bound}");
        peerHost.PointerPressed += (_, args) =>
        {
            var point = args.GetCurrentPoint(flags);
            if (draggedFlag is not null || !point.Properties.IsLeftButtonPressed ||
                !peerHost.CapturePointer(args.Pointer)) return;
            draggedFlag = peerHost;
            flagPointer = args.Pointer.PointerId;
            flagStartX = point.Position.X;
            dragFrom = upper ? high : low;
            originalLow = low;
            originalHigh = high;
            dragUpper = upper;
            flagMoved = false;
            peerHost.Focus(FocusState.Pointer);
            Preview(dragFrom);
            args.Handled = true;
        };
        peerHost.PointerMoved += (_, args) =>
        {
            if (args.Pointer.PointerId == flagPointer) MoveFlag(args.GetCurrentPoint(flags).Position.X);
        };
        peerHost.PointerReleased += (_, args) =>
        {
            if (args.Pointer.PointerId != flagPointer) return;
            MoveFlag(args.GetCurrentPoint(flags).Position.X);
            var openEditor = !flagMoved;
            FinishFlag(canceled: false);
            if (openEditor && body.Visibility == Visibility.Visible) EditLimit(peerHost, upper);
            args.Handled = true;
        };
        peerHost.PointerCanceled += (_, args) => { if (args.Pointer.PointerId == flagPointer) FinishFlag(true); };
        peerHost.PointerCaptureLost += (_, args) => { if (args.Pointer.PointerId == flagPointer) FinishFlag(true); };
        peerHost.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is VirtualKey.Enter or VirtualKey.Space)
            {
                args.Handled = true;
                EditLimit(peerHost, upper);
                return;
            }
            var current = upper ? high : low;
            if (KeyValue(args.Key, current) is not { } proposal) return;
            args.Handled = true;
            var target = low == high ? EmberSliderMath.ResolvePinned(low, proposal - current, upper) : upper;
            var next = EmberSliderMath.Limit(target, proposal, low, high, step: true);
            if (next == current) return;
            SetLocalLimit(target, next);
            limitChanging(channel, target, next);
            if (target != upper) (target ? highFlag : lowFlag).Host.Focus(FocusState.Keyboard);
        };
        return new Flag(body, text, plate, tip, peerHost);
    }

    private void MoveFlag(double x)
    {
        var distance = x - flagStartX;
        if (!flagMoved && Math.Abs(distance) < 2) return;
        flagMoved = true;
        var handleX = LimitX(dragFrom) + distance;
        var proposed = EmberSliderMath.PointerValue(handleX, flags.ActualWidth, distance < 0, distance > 0);
        var next = EmberSliderMath.DragLimit(low, high, dragUpper, proposed);
        dragUpper = next.Upper;
        if (next.Low == low && next.High == high) return;
        low = next.Low;
        high = next.High;
        Preview(dragUpper ? high : low);
    }

    private void FinishFlag(bool canceled)
    {
        if (draggedFlag is not { } owner) return;
        draggedFlag = null;
        flagPointer = null;
        owner.ReleasePointerCaptures();
        if (canceled)
        {
            low = originalLow;
            high = originalHigh;
        }
        else
        {
            if (low != originalLow)
            {
                lowFlag.Host.RaiseValueChanged(originalLow, low);
                limitChanging(channel, false, low);
            }
            if (high != originalHigh)
            {
                highFlag.Host.RaiseValueChanged(originalHigh, high);
                limitChanging(channel, true, high);
            }
        }
        Preview(null);
    }

    private void EditLimit(FrameworkElement anchor, bool upper)
    {
        var direction = upper ? "high" : "low";
        var name = $"{title} {direction} limit";
        var editor = PercentSlider(name, $"EditLimit-{channel}-{direction}", FormatValue);
        editor.Width = 170;
        var pinned = low == high;
        editor.Minimum = !pinned && upper ? low : 0;
        editor.Maximum = !pinned && !upper ? high : 100;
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
            var target = low == high ? EmberSliderMath.ResolvePinned(low, editor.Value - low, upper) : upper;
            var value = ClampLimit(target, editor.Value);
            SetLocalLimit(target, value);
            limitChanging(channel, target, value);
            flyout.Hide();
        };
        flyout.Opened += (_, _) => editor.Focus(FocusState.Programmatic);
        flyout.ShowAt(anchor);
    }

    private void SetLocalLimit(bool upper, double value)
    {
        var previous = upper ? high : low;
        if (upper)
            high = value;
        else
            low = value;
        Repaint();
        (upper ? highFlag : lowFlag).Host.RaiseValueChanged(previous, value);
    }

    private double ClampLimit(bool upper, double value) =>
        EmberSliderMath.Limit(upper, value, low, high);

    private static double Percent(double value) => EmberSliderMath.Percent(value);

    private readonly record struct FlagPaint(double Width, double Low, double High, double DrawnLow, double DrawnHigh,
        bool ShowUpper, bool UsesFormatter, string? LowText, string? HighText, EmberLimitThumb? Dragged,
        bool HighContrast, bool Enabled);

    private sealed record Flag(Grid Body, TextBlock Text, Border Plate, Polygon Tip, EmberLimitThumb Host);

    private static Slider PercentSlider(string label, string id, Func<double, string>? valueText = null)
    {
        Slider control = valueText is null ? new Slider() : new LimitEditorSlider(valueText);
        control.Minimum = 0;
        control.Maximum = 100;
        control.StepFrequency = control.SmallChange = 1;
        control.LargeChange = 10;
        AutomationProperties.SetName(control, label);
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
