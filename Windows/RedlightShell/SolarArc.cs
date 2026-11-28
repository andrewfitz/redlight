using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace RedlightShell;

internal sealed class SolarArc : StackPanel
{
    private readonly EmberPalette palette;
    private readonly Canvas plot = new() { Height = 60 };
    private readonly Canvas times = new() { Height = 15 };
    private readonly TextBlock rise;
    private readonly TextBlock set;
    private readonly TextBlock notice;
    private Sample[] samples = [];
    private DateTimeOffset? sunrise;
    private DateTimeOffset? sunset;
    private bool connected;
    private string sampleSource = "";
    private string? renderedTheme;
    private double lastWidth;
    private long renderedMinute;

    public SolarArc(EmberPalette palette)
    {
        this.palette = palette;
        Spacing = 4;
        AutomationProperties.SetAutomationId(this, "SolarArc");
        AutomationProperties.SetAccessibilityView(plot, AccessibilityView.Raw);
        Children.Add(plot);

        rise = EmberControls.Label("", palette.Muted, 11);
        set = EmberControls.Label("", palette.Muted, 11);
        times.Children.Add(rise);
        times.Children.Add(set);
        Children.Add(times);
        notice = EmberControls.Label("", palette.Muted, 12);
        notice.TextWrapping = TextWrapping.Wrap;
        Children.Add(notice);
        SizeChanged += (_, _) => Redraw();
    }

    public void Update(JsonElement status, bool connected)
    {
        this.connected = connected;
        var array = RedlightWindow.Get(status, "solarTimeline");
        bool hasSamples = array.ValueKind == JsonValueKind.Array;
        var source = hasSamples ? array.GetRawText() : "";
        bool changed = source != sampleSource;
        if (changed)
        {
            sampleSource = source;
            samples = hasSamples
                ? array.EnumerateArray()
                    .Select(item => (Time: RedlightWindow.Timestamp(item, "at"),
                        Elevation: RedlightWindow.Number(item, "elevation"), Color: RedlightWindow.Number(item, "color")))
                    .Where(item => item.Time.HasValue && item.Elevation.HasValue)
                    .Select(item => new Sample(item.Time!.Value, item.Elevation!.Value, item.Color))
                    .OrderBy(item => item.Time)
                    .ToArray()
                : [];
        }
        sunrise = DaylightCrossing(true) ?? EventWithinPlot(RedlightWindow.Timestamp(status, "nextSunrise"));
        sunset = DaylightCrossing(false) ?? EventWithinPlot(RedlightWindow.Timestamp(status, "nextSunset"));
        rise.Text = sunrise?.ToLocalTime().ToString("t") ?? "";
        set.Text = sunset?.ToLocalTime().ToString("t") ?? "";
        AutomationProperties.SetName(rise, $"Sunrise {rise.Text}");
        AutomationProperties.SetName(set, $"Sunset {set.Text}");
        rise.Visibility = sunrise is null ? Visibility.Collapsed : Visibility.Visible;
        set.Visibility = sunset is null ? Visibility.Collapsed : Visibility.Visible;
        var available = samples.Length >= 2 && connected;
        times.Visibility = available && (sunrise.HasValue || sunset.HasValue) ? Visibility.Visible : Visibility.Collapsed;
        plot.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        var elevation = RedlightWindow.Number(status, "elevation");
        notice.Text = elevation.HasValue ? $"Sun elevation {elevation.Value:0.0}°" :
            RedlightWindow.Number(status, "latitude") is null ? "" : "Solar schedule is unavailable.";
        notice.Visibility = available || !connected || string.IsNullOrEmpty(notice.Text) ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(this, elevation.HasValue ? $"Solar arc. Sun elevation {elevation.Value:0.0} degrees." : "Solar arc");
        Redraw(changed);
    }

    private void Redraw(bool force = false)
    {
        var width = plot.ActualWidth;
        const double height = 60;
        var theme = palette.HighContrast ? "high contrast" : palette.IsDark ? "dark" : "light";
        var minute = DateTimeOffset.Now.ToUnixTimeSeconds() / 60;
        if (!force && width == lastWidth && theme == renderedTheme && minute == renderedMinute)
            return;
        if (!connected || width <= 8 || samples.Length < 2)
            return;
        lastWidth = width;
        renderedTheme = theme;
        renderedMinute = minute;
        plot.Children.Clear();

        var first = samples[0].Time;
        var duration = (samples[^1].Time - first).TotalMinutes;
        if (duration < 1)
            return;
        var minimum = Math.Min(-2, samples.Min(point => point.Elevation));
        var maximum = Math.Max(2, samples.Max(point => point.Elevation));
        double X(DateTimeOffset moment) => 3 + (width - 6) * (moment - first).TotalMinutes / duration;
        double Y(double altitude) => 3 + (height - 6) * (maximum - altitude) / (maximum - minimum);

        var baseline = Y(0);
        plot.Children.Add(new Rectangle
        {
            Width = width, Height = height - baseline, Fill = palette.Text, Opacity = 0.035,
            RenderTransform = new TranslateTransform { Y = baseline },
        });
        plot.Children.Add(new Rectangle
        {
            Width = width, Height = 1, Fill = palette.Line, RenderTransform = new TranslateTransform { Y = baseline },
        });
        if (sunrise is { } rising)
            PlaceTime(rise, X(rising), width);
        if (sunset is { } setting)
            PlaceTime(set, X(setting), width);

        var points = new PointCollection();
        foreach (var point in samples)
            points.Add(new Point(X(point.Time), Y(point.Elevation)));
        var area = new PointCollection();
        foreach (var point in points)
            area.Add(new Point(point.X, Math.Min(point.Y, baseline)));
        area.Add(new Point(points[^1].X, baseline));
        area.Add(new Point(points[0].X, baseline));
        plot.Children.Add(new Polygon
        {
            Points = area, Fill = new SolidColorBrush(palette.Swatch(65)), Opacity = palette.IsDark ? 0.14 : 0.20,
        });

        var tintStops = new GradientStopCollection();
        foreach (var point in samples)
        {
            var temperature = point.Color ?? (point.Elevation >= 0 ? 85 : 42);
            var tint = palette.Swatch(temperature);
            if (!palette.IsDark && !palette.HighContrast)
                tint = EmberPalette.Blend(tint, palette.Text.Color, 0.28);
            tintStops.Add(new GradientStop { Color = tint, Offset = (point.Time - first).TotalMinutes / duration });
        }
        plot.Children.Add(new Polyline
        {
            Points = points, StrokeThickness = 2.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Stroke = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0), GradientStops = tintStops },
        });

        var now = DateTimeOffset.Now;
        var index = Array.FindIndex(samples, point => point.Time >= now);
        if (index > 0)
        {
            var left = samples[index - 1];
            var right = samples[index];
            var interval = (right.Time - left.Time).TotalSeconds;
            var fraction = interval > 0 ? (now - left.Time).TotalSeconds / interval : 0;
            var y = Y(left.Elevation + (right.Elevation - left.Elevation) * fraction);
            PlotMarker(X(now), y, 16, 0.32);
            PlotMarker(X(now), y, 8, 1);
        }
    }

    private DateTimeOffset? EventWithinPlot(DateTimeOffset? moment) =>
        samples.Length >= 2 && moment >= samples[0].Time && moment <= samples[^1].Time ? moment : null;

    private DateTimeOffset? DaylightCrossing(bool rising)
    {
        const double horizon = -.833;
        if (samples.Length < 2)
            return null;
        for (var index = 1; index < samples.Length; index++)
        {
            var before = samples[index - 1];
            var after = samples[index];
            if (rising ? before.Elevation < horizon && after.Elevation >= horizon
                       : before.Elevation >= horizon && after.Elevation < horizon)
            {
                var fraction = (horizon - before.Elevation) / (after.Elevation - before.Elevation);
                return before.Time.AddSeconds((after.Time - before.Time).TotalSeconds * fraction);
            }
        }
        return null;
    }

    private static void PlaceTime(TextBlock label, double position, double width)
    {
        label.Measure(new Size(width, 15));
        var span = label.DesiredSize.Width;
        Canvas.SetLeft(label, Math.Clamp(position - span / 2, 0, Math.Max(0, width - span)));
    }

    private void PlotMarker(double x, double y, double size, double opacity)
    {
        var marker = new Ellipse { Width = size, Height = size, Fill = palette.Accent, Opacity = opacity };
        Canvas.SetLeft(marker, x - size / 2);
        Canvas.SetTop(marker, y - size / 2);
        plot.Children.Add(marker);
    }

    private sealed record Sample(DateTimeOffset Time, double Elevation, double? Color);
}
