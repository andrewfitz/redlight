using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace RedlightShell;

internal sealed class ModePane : Grid
{
    private readonly RectangleGeometry viewport = new();
    private readonly UISettings systemSettings = new();
    private bool? previousMode;
    private Vector3KeyFrameAnimation? slide;

    public StackPanel Content { get; } = new() { Spacing = 12 };

    public ModePane()
    {
        Children.Add(Content);
        Clip = viewport;
        SizeChanged += (_, args) => viewport.Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height);
    }

    public void Select(bool automatic, bool connected, bool visible)
    {
        bool changed = previousMode.HasValue && previousMode.Value != automatic;
        previousMode = connected ? automatic : null;
        if (!visible || !connected || !systemSettings.AnimationsEnabled)
        {
            FinishSlide();
            return;
        }

        if (!changed || !IsLoaded || ActualWidth <= 0)
            return;

        FinishSlide();
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        slide = compositor.CreateVector3KeyFrameAnimation();
        slide.Target = "Translation";
        slide.Duration = TimeSpan.FromMilliseconds(180);
        slide.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        // Translation is a render transform. The live controls provide the new layout immediately.
        float distance = (float)Math.Min(ActualWidth, 56);
        slide.InsertKeyFrame(0, new Vector3(automatic ? -distance : distance, 0, 0));
        slide.InsertKeyFrame(1, Vector3.Zero,
            compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.8f), new Vector2(0.2f, 1)));
        Content.StartAnimation(slide);
    }

    public void FinishSlide()
    {
        if (slide is null)
            return;

        Content.StopAnimation(slide);
        slide.Dispose();
        slide = null;
    }
}
