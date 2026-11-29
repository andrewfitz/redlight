using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using CurvePath = Microsoft.UI.Xaml.Shapes.Path;

namespace RedlightShell;

internal sealed class SolarArc : StackPanel
{
    private readonly EmberPalette palette;
    private const double ChartHeight = 66;
    private const double Bleed = 10;
    private const double ApparentHorizon = -.833;
    private readonly Canvas plot = new() { Height = ChartHeight, Margin = new Thickness(-Bleed, 0, -Bleed, 0) };
    private readonly Canvas times = new() { Height = 12 };
    private readonly TextBlock rise;
    private readonly TextBlock set;
    private readonly TextBlock notice;
    private readonly Ellipse halo = new() { Width = 18, Height = 18, Opacity = .30 };
    private readonly Ellipse sun = new() { Width = 9, Height = 9 };
    private Sample[] samples = [];
    private Sample[] plottedSamples = [];
    private DateTimeOffset? plottedBedtime;
    private readonly LinearGradientBrush strokeGradient = HorizontalGradient();
    private readonly LinearGradientBrush areaGradient = HorizontalGradient();
    private DateTimeOffset? sunrise;
    private DateTimeOffset? sunset;
    private Crossing[] solarCrossings = [];
    private DateTimeOffset? bedtime;
    private double? currentElevation;
    private bool connected;
    private JsonElement sampleSource;
    private string? renderedTheme;
    private double lastWidth;

    public SolarArc(EmberPalette palette)
    {
        this.palette = palette;
        Spacing = 2;
        IsHitTestVisible = false;
        AutomationProperties.SetAutomationId(this, "SolarArc");
        AutomationProperties.SetAccessibilityView(plot, AccessibilityView.Raw);
        Children.Add(plot);

        rise = EmberControls.Label("", palette.Muted, 10);
        set = EmberControls.Label("", palette.Muted, 10);
        AutomationProperties.SetAccessibilityView(times, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(rise, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(set, AccessibilityView.Raw);
        times.Children.Add(rise);
        times.Children.Add(set);
        Children.Add(times);
        notice = EmberControls.Label("", palette.Muted, 12);
        notice.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAccessibilityView(notice, AccessibilityView.Raw);
        Children.Add(notice);
        plot.SizeChanged += (_, _) => Redraw();
    }

    public void Update(JsonElement status, bool connected)
    {
        this.connected = connected;
        var array = RedlightWindow.Get(status, "solarTimeline");
        bool hasSamples = array.ValueKind == JsonValueKind.Array;
        var hadSamples = sampleSource.ValueKind == JsonValueKind.Array;
        if (hasSamples != hadSamples || hasSamples && !JsonMarshal.GetRawUtf8Value(array)
            .SequenceEqual(JsonMarshal.GetRawUtf8Value(sampleSource)))
        {
            var nextSamples = hasSamples
                ? array.EnumerateArray()
                    .Select(item => (Time: RedlightWindow.Timestamp(item, "at"),
                        Elevation: RedlightWindow.Number(item, "elevation"), Color: RedlightWindow.Number(item, "color"),
                        Whitepoint: RedlightWindow.Number(item, "whitepoint")))
                    .Where(item => item.Time.HasValue && item.Elevation is double value && double.IsFinite(value))
                    .Select(item => new Sample(item.Time!.Value, item.Elevation!.Value, item.Color, item.Whitepoint))
                    .DistinctBy(item => item.Time)
                    .OrderBy(item => item.Time)
                    .ToArray()
                : [];
            bool newSolarPath = !SameSolarPath(samples, nextSamples);
            samples = nextSamples;
            if (newSolarPath)
            {
                var daylight = DaylightCrossings(ApparentHorizon).ToArray();
                sunrise = daylight.FirstOrDefault(crossing => crossing.Rising)?.Time;
                sunset = daylight.LastOrDefault(crossing => !crossing.Rising)?.Time;
                solarCrossings = daylight.Concat(DaylightCrossings(-6))
                    .Concat(DaylightCrossings(-12)).Concat(DaylightCrossings(-18)).ToArray();
            }
        }
        sampleSource = hasSamples ? array : default;
        rise.Text = sunrise is { } rising ? ClockText(rising) : "";
        set.Text = sunset is { } setting ? ClockText(setting) : "";
        rise.Visibility = sunrise is null ? Visibility.Collapsed : Visibility.Visible;
        set.Visibility = sunset is null ? Visibility.Collapsed : Visibility.Visible;
        var available = samples.Length >= 2 && connected;
        times.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        plot.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        var nextBedtime = available && RedlightWindow.Get(status, "effectiveBedtime").ValueKind != JsonValueKind.False
            ? BedtimeOnChart(RedlightWindow.Text(status, "bedtime")) : null;
        bedtime = nextBedtime;
        currentElevation = RedlightWindow.Number(status, "elevation");
        notice.Text = currentElevation.HasValue ? $"Sun elevation {currentElevation.Value:0.0}°" :
            RedlightWindow.Number(status, "latitude") is null ? "" : "Solar schedule is unavailable.";
        notice.Visibility = available || !connected || string.IsNullOrEmpty(notice.Text) ? Visibility.Collapsed : Visibility.Visible;
        Visibility = available || notice.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(this, available ? Description(status) : notice.Text);
        Redraw();
    }

    private void Redraw()
    {
        var width = plot.ActualWidth;
        var theme = palette.HighContrast ? "high contrast" : palette.IsDark ? "dark" : "light";
        if (!connected || width <= 2 * Bleed || samples.Length < 2)
            return;

        var first = samples[0].Time;
        var duration = (samples[^1].Time - first).TotalMinutes;
        if (duration < 1)
            return;
        var minimum = Math.Min(-18, samples.Min(point => point.Elevation)) - 3;
        var maximum = Math.Max(5, samples.Max(point => point.Elevation)) + 3;
        double Fraction(DateTimeOffset moment) => (moment - first).TotalMinutes / duration;
        double X(DateTimeOffset moment) => Bleed + (width - 2 * Bleed) * Fraction(moment);
        double Y(double altitude) => 8 + (ChartHeight - 10) * (maximum - altitude) / (maximum - minimum);

        bool newSamples = !ReferenceEquals(plottedSamples, samples);
        bool newGeometry = newSamples && !SameSolarPath(plottedSamples, samples);
        bool newTheme = theme != renderedTheme;
        if (newSamples || newTheme)
            UpdateGradients(Fraction, newGeometry, newTheme);
        if (newGeometry || width != lastWidth || newTheme || plottedBedtime != bedtime)
            DrawPlot(width, X, Y);
        plottedSamples = samples;
        plottedBedtime = bedtime;
        lastWidth = width;
        renderedTheme = theme;
        var now = DateTimeOffset.Now;
        var visible = now >= first && now <= samples[^1].Time;
        halo.Visibility = sun.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            var y = Y(currentElevation ?? Interpolate(now));
            halo.Fill = palette.Accent;
            sun.Fill = palette.IsDark || palette.HighContrast ? palette.Accent : palette.Text;
            PlaceMarker(halo, X(now), y);
            PlaceMarker(sun, X(now), y);
        }
    }

    // Dragging an Auto control changes the tint at each sample. The sun's path and
    // the positions of its labels stay the same until the times or elevations change.
    private static bool SameSolarPath(Sample[] previous, Sample[] next)
    {
        if (previous.Length != next.Length) return false;
        for (int i = 0; i < next.Length; i++)
        {
            if (previous[i].Time != next[i].Time || previous[i].Elevation != next[i].Elevation)
                return false;
        }
        return true;
    }

    private Color NightFill() => palette.HighContrast ? palette.Background.Color : EmberPalette.Blend(palette.Background.Color,
        palette.IsDark ? EmberPalette.Rgb(255, 238, 224) : EmberPalette.Rgb(70, 45, 20), palette.IsDark ? .045 : .06);

    private void UpdateGradients(Func<DateTimeOffset, double> dayFraction, bool newGeometry, bool newTheme)
    {
        var strokeStops = strokeGradient.GradientStops;
        var areaStops = areaGradient.GradientStops;
        if (newGeometry)
        {
            strokeStops.Clear();
            areaStops.Clear();
        }
        var night = NightFill();
        for (int i = 0; i < samples.Length; i++)
        {
            var point = samples[i];
            if (newGeometry)
            {
                var offset = dayFraction(point.Time);
                strokeStops.Add(new GradientStop { Offset = offset });
                areaStops.Add(new GradientStop { Offset = offset });
            }
            else if (!newTheme && point.Color == plottedSamples[i].Color &&
                     point.Whitepoint == plottedSamples[i].Whitepoint)
                continue;

            var tint = palette.Swatch(point.Color ?? 100);
            var fill = EmberPalette.Blend(EmberPalette.Rgb(0, 0, 0), tint,
                .60 + .40 * Math.Clamp((point.Whitepoint ?? 100) / 100, 0, 1));
            strokeStops[i].Color = palette.HighContrast ? palette.Text.Color : ContrastStroke(fill, tint, night);
            areaStops[i].Color = Color.FromArgb(palette.IsDark ? (byte)51 : (byte)77, fill.R, fill.G, fill.B);
        }
    }

    private void DrawPlot(double width, Func<DateTimeOffset, double> timeX, Func<double, double> elevationY)
    {
        plot.Children.Clear();
        var baseline = Math.Round(elevationY(0) * 2) / 2;
        PlaceTimes(sunrise is { } rising ? timeX(rising) - Bleed : null,
            sunset is { } setting ? timeX(setting) - Bleed : null, width - 2 * Bleed);
        var points = samples.Select(point => new Point(timeX(point.Time), elevationY(point.Elevation))).ToArray();
        plot.Children.Add(FilledArea(Curve(points, baseline), new SolidColorBrush(NightFill()),
            new Rect(0, baseline, width, ChartHeight - baseline)));
        plot.Children.Add(FilledArea(Curve(points, baseline), areaGradient, new Rect(0, 0, width, baseline)));
        plot.Children.Add(new Line { X1 = Bleed, X2 = width - Bleed, Y1 = baseline, Y2 = baseline,
            Stroke = palette.Line, StrokeThickness = 1 });
        Point? bedtimePoint = null;
        if (bedtime is { } nightTime)
        {
            var mark = new Point(Math.Round(timeX(nightTime) * 2) / 2, elevationY(Interpolate(nightTime)));
            bedtimePoint = mark;
            plot.Children.Add(new Line { X1 = mark.X, X2 = mark.X, Y1 = mark.Y, Y2 = baseline,
                Stroke = palette.Muted, StrokeThickness = 1 });
        }
        plot.Children.Add(new CurvePath
        {
            Data = Curve(points), Stroke = strokeGradient, StrokeThickness = 2.75,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
        });
        if (bedtimePoint is { } bedtimeMark)
            PlotBedtime(bedtimeMark, baseline);

        plot.Children.Add(halo);
        plot.Children.Add(sun);
    }

    private IEnumerable<Crossing> DaylightCrossings(double level)
    {
        var previous = -1;
        for (var index = 0; index < samples.Length; index++)
        {
            var after = samples[index];
            if (after.Elevation == level)
                continue;
            if (previous >= 0 && (samples[previous].Elevation > level) != (after.Elevation > level))
            {
                var before = samples[previous];
                var time = index == previous + 1
                    ? before.Time.AddSeconds((after.Time - before.Time).TotalSeconds *
                        (level - before.Elevation) / (after.Elevation - before.Elevation))
                    : samples[previous + 1].Time.AddSeconds((samples[index - 1].Time - samples[previous + 1].Time).TotalSeconds / 2);
                yield return new Crossing(time, after.Elevation > level, level);
            }
            previous = index;
        }
    }

    private DateTimeOffset? BedtimeOnChart(string? value)
    {
        if (!TimeOnly.TryParseExact(value, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return null;
        var date = samples[0].Time.ToLocalTime().Date + time.ToTimeSpan();
        var zone = TimeZoneInfo.Local;
        while (zone.IsInvalidTime(date))
            date = date.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(date) ? zone.GetAmbiguousTimeOffsets(date).Max() : zone.GetUtcOffset(date);
        var instant = new DateTimeOffset(date, offset);
        return instant >= samples[0].Time && instant < samples[^1].Time ? instant : null;
    }

    private double Interpolate(DateTimeOffset time)
    {
        var index = Array.FindIndex(samples, sample => sample.Time >= time);
        if (index < 0)
            return samples[^1].Elevation;
        if (index == 0)
            return samples[0].Elevation;
        var before = samples[index - 1];
        var after = samples[index];
        var fraction = (time - before.Time).TotalSeconds / (after.Time - before.Time).TotalSeconds;
        return before.Elevation + fraction * (after.Elevation - before.Elevation);
    }

    private string Description(JsonElement status)
    {
        var now = DateTimeOffset.Now;
        var parts = new List<string> { "Solar arc." };
        IEnumerable<Crossing> candidates = solarCrossings;
        if (RedlightWindow.Timestamp(status, "nextSunrise") is { } nextDawn)
            candidates = candidates.Append(new Crossing(nextDawn, true, ApparentHorizon));
        if (RedlightWindow.Timestamp(status, "nextSunset") is { } nextDusk)
            candidates = candidates.Append(new Crossing(nextDusk, false, ApparentHorizon));
        if (candidates.Where(crossing => crossing.Time > now).MinBy(crossing => crossing.Time) is { } next)
        {
            var minutes = (int)Math.Ceiling((next.Time - now).TotalMinutes);
            parts.Add($"{next.Name} in {SpokenTime(minutes)}.");
        }
        var degrees = Math.Round(currentElevation ?? Interpolate(now), MidpointRounding.AwayFromZero);
        parts.Add($"Solar elevation {degrees:0} degrees.");
        if (sunrise.HasValue)
            parts.Add($"Sunrise {rise.Text}.");
        if (sunset.HasValue)
            parts.Add($"Sunset {set.Text}.");
        if (sunrise is { } dawn && sunset is { } dusk && dusk > dawn)
            parts.Add($"Daylight {SpokenTime((int)Math.Round((dusk - dawn).TotalMinutes))}.");
        if (bedtime is { } night)
            parts.Add($"Bedtime {ClockText(night)}.");
        return string.Join(" ", parts);
    }

    private static string SpokenTime(int totalMinutes)
    {
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        var clockHours = hours == 0 ? "" : $"{hours} {(hours == 1 ? "hour" : "hours")}";
        var clockMinutes = minutes == 0 && hours > 0 ? "" : $"{minutes} {(minutes == 1 ? "minute" : "minutes")}";
        return $"{clockHours} {clockMinutes}".Trim();
    }

    private static string ClockText(DateTimeOffset time) =>
        time.AddSeconds(30).ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    private void PlaceTimes(double? sunriseX, double? sunsetX, double width)
    {
        var labels = new[] { (Anchor: sunriseX, Label: rise), (Anchor: sunsetX, Label: set) }
            .Where(item => item.Anchor.HasValue).OrderBy(item => item.Anchor)
            .Select(item =>
            {
                item.Label.Measure(new Size(width, 12));
                var span = item.Label.DesiredSize.Width;
                var left = Math.Clamp(item.Anchor!.Value - span / 2, 0, Math.Max(0, width - span));
                return (item.Label, Span: span, Left: left);
            }).ToArray();
        if (labels.Length == 2)
        {
            const double gap = 6;
            var first = labels[0];
            var second = labels[1];
            var overlap = first.Left + first.Span + gap - second.Left;
            if (overlap > 0)
            {
                var left = Math.Clamp(first.Left - overlap / 2, 0, Math.Max(0, width - first.Span - gap - second.Span));
                labels[0] = (first.Label, first.Span, left);
                labels[1] = (second.Label, second.Span, left + first.Span + gap);
            }
        }
        foreach (var item in labels)
            Canvas.SetLeft(item.Label, item.Left);
    }

    private static LinearGradientBrush HorizontalGradient() =>
        new() { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0), GradientStops = new GradientStopCollection() };

    private Color ContrastStroke(Color fill, Color tint, Color night)
    {
        bool Visible(Color color) => EmberPalette.Contrast(color, palette.Background.Color) >= 3 && EmberPalette.Contrast(color, night) >= 3;
        Color Lift(Color from, Color toward)
        {
            if (Visible(from))
                return from;
            if (!Visible(toward))
                return toward;
            double lo = 0, hi = 1;
            for (var count = 0; count < 8; count++)
            {
                var middle = (lo + hi) / 2;
                if (Visible(EmberPalette.Blend(from, toward, middle)))
                    hi = middle;
                else
                    lo = middle;
            }
            return EmberPalette.Blend(from, toward, hi);
        }

        var result = Lift(fill, tint);
        return !palette.IsDark && !Visible(result) ? Lift(result, palette.Text.Color) : result;
    }

    private static PathGeometry Curve(Point[] points, double? horizon = null)
    {
        var figure = new PathFigure { StartPoint = points[0], IsClosed = horizon.HasValue };
        for (var i = 0; i < points.Length - 1; i++)
        {
            var p0 = points[Math.Max(0, i - 1)];
            var p1 = points[i];
            var p2 = points[i + 1];
            var p3 = points[Math.Min(points.Length - 1, i + 2)];
            figure.Segments.Add(new BezierSegment
            {
                Point1 = new Point(p1.X + (p2.X - p0.X) / 6, p1.Y + (p2.Y - p0.Y) / 6),
                Point2 = new Point(p2.X - (p3.X - p1.X) / 6, p2.Y - (p3.Y - p1.Y) / 6),
                Point3 = p2,
            });
        }
        if (horizon is { } y)
        {
            figure.Segments.Add(new LineSegment { Point = new Point(points[^1].X, y) });
            figure.Segments.Add(new LineSegment { Point = new Point(points[0].X, y) });
        }
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static Canvas FilledArea(PathGeometry area, Brush fill, Rect clip)
    {
        var layer = new Canvas { Width = clip.Width, Height = ChartHeight, Clip = new RectangleGeometry { Rect = clip } };
        layer.Children.Add(new CurvePath { Data = area, Fill = fill });
        return layer;
    }

    private void PlotBedtime(Point point, double horizon)
    {
        var dot = new Ellipse { Width = 5, Height = 5, Fill = palette.Muted };
        PlaceMarker(dot, point.X, point.Y);
        plot.Children.Add(dot);
        var outline = new PathFigure { StartPoint = new Point(7.8, 6.9), IsClosed = true };
        outline.Segments.Add(new ArcSegment { Point = new Point(4.1, .8), Size = new Size(3.9, 3.9),
            IsLargeArc = true, SweepDirection = SweepDirection.Clockwise });
        outline.Segments.Add(new ArcSegment { Point = new Point(7.8, 6.9), Size = new Size(4, 4),
            SweepDirection = SweepDirection.Counterclockwise });
        var geometry = new PathGeometry();
        geometry.Figures.Add(outline);
        var moon = new CurvePath { Fill = palette.Muted, Data = geometry };
        var top = Math.Min(horizon, point.Y) - 13;
        Canvas.SetLeft(moon, point.X - 4);
        Canvas.SetTop(moon, top >= 0 ? top : horizon + 4);
        plot.Children.Add(moon);
    }

    private static void PlaceMarker(FrameworkElement marker, double x, double y)
    {
        Canvas.SetLeft(marker, x - marker.Width / 2);
        Canvas.SetTop(marker, y - marker.Height / 2);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ChartPeer(this);

    private sealed class ChartPeer(SolarArc owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(SolarArc);
    }

    private sealed record Sample(DateTimeOffset Time, double Elevation, double? Color, double? Whitepoint);
    private sealed record Crossing(DateTimeOffset Time, bool Rising, double Level)
    {
        public string Name => Level switch
        {
            -18 => Rising ? "First light" : "Fully dark",
            -12 => Rising ? "Nautical dawn" : "Nautical dusk",
            -6 => Rising ? "Civil dawn" : "Civil dusk",
            _ => Rising ? "Sunrise" : "Sunset",
        };
    }
}
