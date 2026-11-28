using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace RedlightShell;

internal sealed class PeekEyes : Canvas
{
    private const double EyeWidth = 6;
    private const double EyeHeight = 9;
    private const double Spacing = 1.5;
    private const double PupilRadius = 1.7;
    private readonly EllipseGeometry[] pupils = new EllipseGeometry[2];
    private readonly UISettings system = new();
    private long started;
    private bool animating;

    public PeekEyes(EmberPalette palette)
    {
        Width = 2 * EyeWidth + Spacing;
        Height = EyeHeight;
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        for (int index = 0; index < pupils.Length; index++)
        {
            var pupil = pupils[index] = new EllipseGeometry { RadiusX = PupilRadius, RadiusY = PupilRadius };
            var eye = new EllipseGeometry
            {
                Center = new Point(EyeWidth / 2, EyeHeight / 2),
                RadiusX = EyeWidth / 2, RadiusY = EyeHeight / 2,
            };
            var shape = new ShapePath
            {
                Fill = palette.Text, Width = EyeWidth, Height = EyeHeight,
                Data = new GeometryGroup { FillRule = FillRule.EvenOdd, Children = { eye, pupil } },
            };
            SetLeft(shape, index * (EyeWidth + Spacing));
            Children.Add(shape);
        }
        PlacePupils(0);
    }

    public void SetLooking(bool visible)
    {
        bool animate = visible && system.AnimationsEnabled;
        if (animating == animate)
            return;
        animating = animate;
        if (animate)
        {
            started = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += Draw;
        }
        else
        {
            CompositionTarget.Rendering -= Draw;
            PlacePupils(0);
        }
    }

    private void Draw(object? sender, object args)
    {
        var phase = Stopwatch.GetElapsedTime(started).TotalSeconds * 2 * Math.PI / 1.8;
        PlacePupils(Math.Tanh(2.4 * Math.Sin(phase)) / Math.Tanh(2.4));
    }

    private void PlacePupils(double gaze)
    {
        var x = EyeWidth / 2 + (EyeWidth / 2 - PupilRadius - 0.6) * gaze;
        foreach (var pupil in pupils)
            pupil.Center = new Point(x, EyeHeight / 2 + 0.6);
    }
}
