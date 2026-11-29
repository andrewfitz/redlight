using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI.ViewManagement;

namespace RedlightShell;

internal sealed class PopupPager : Grid
{
    internal static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(320);

    private readonly UISettings systemSettings = new();
    private readonly Canvas overlay = new() { IsHitTestVisible = false };
    private Func<bool>? pendingSwap;
    private int generation;
    private Visual? incoming;
    private Visual? movingFooter;
    private Visual? viewport;
    private CompositionClip? previousClip;
    private CompositionScopedBatch? motionBatch;

    internal StackPanel Body { get; } = new();
    internal bool IsCapturing => pendingSwap is not null;
    internal bool IsSliding => incoming is not null;
    internal event Action? MotionEnded;

    internal PopupPager()
    {
        AutomationProperties.SetAccessibilityView(overlay, AccessibilityView.Raw);
        Children.Add(Body);
        Children.Add(overlay);
        Unloaded += (_, _) => Finish();
    }

    internal async Task Navigate(bool forward, Func<bool> swap, Func<bool> canSlide,
        FrameworkElement? footer = null, Action<double>? glideHeight = null)
    {
        Finish();
        if (!systemSettings.AnimationsEnabled || !canSlide() || !IsLoaded || ActualWidth <= 0 || ActualHeight <= 0)
        {
            TrySwap(swap);
            return;
        }

        int request = generation;
        double width = ActualWidth;
        double oldHeight = ActualHeight;
        pendingSwap = swap;
        try
        {
            var outgoingBitmap = new RenderTargetBitmap();
            await outgoingBitmap.RenderAsync(Body);
            if (generation != request)
                return;

            pendingSwap = null;
            if (!TrySwap(swap) || outgoingBitmap.PixelWidth == 0 || outgoingBitmap.PixelHeight == 0 || !canSlide())
                return;

            UpdateLayout();
            if (canSlide() && Math.Abs(width - ActualWidth) <= 0.5 && ActualHeight > 0)
                Slide(forward, request, width, oldHeight, outgoingBitmap, footer, glideHeight);
        }
        catch (Exception error)
        {
            RedlightApp.LogFailure(error);
            if (generation == request)
                Finish();
        }
    }

    private void Slide(bool forward, int request, double width, double oldHeight, RenderTargetBitmap outgoingBitmap,
        FrameworkElement? footer, Action<double>? glideHeight)
    {
        double height = ActualHeight;
        float travel = PagerCurve.Travel(width, forward);
        var outgoing = new Image
        {
            Source = outgoingBitmap, Width = width, Height = oldHeight, Stretch = Stretch.Fill,
            IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(outgoing, AccessibilityView.Raw);
        overlay.Children.Add(outgoing);

        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(PagerCurve.X1, PagerCurve.Y1), new Vector2(PagerCurve.X2, 1));
        viewport = ElementCompositionPreview.GetElementVisual(this);
        previousClip = viewport.Clip;
        var bounds = compositor.CreateRectangleGeometry();
        bounds.Size = new Vector2((float)width, (float)height);
        viewport.Clip = compositor.CreateGeometricClip(bounds);
        var viewportHeight = compositor.CreateVector2KeyFrameAnimation();
        viewportHeight.Duration = Duration;
        viewportHeight.InsertKeyFrame(0, new Vector2((float)width, (float)oldHeight));
        viewportHeight.InsertKeyFrame(1, bounds.Size, easing);

        var batch = motionBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (generation == request)
                Finish();
        });
        try
        {
            bounds.StartAnimation("Size", viewportHeight);
            incoming = Translate(Body, compositor, new Vector3(travel, 0, 0), Vector3.Zero, easing);
            Translate(outgoing, compositor, Vector3.Zero, new Vector3(-travel, 0, 0), easing);
            if (footer is not null && oldHeight != height)
                movingFooter = Translate(footer, compositor, new Vector3(0, (float)(oldHeight - height), 0), Vector3.Zero, easing);
        }
        finally { batch.End(); }
        glideHeight?.Invoke(oldHeight - height);
    }

    internal void Finish()
    {
        bool wasSliding = IsSliding;
        generation++;
        var swap = pendingSwap;
        pendingSwap = null;
        motionBatch = null;
        try
        {
            overlay.Children.Clear();
            if (viewport is not null)
                viewport.Clip = previousClip;
            incoming?.StopAnimation("Translation");
            movingFooter?.StopAnimation("Translation");
        }
        catch (Exception error) { RedlightApp.LogFailure(error); }
        finally
        {
            viewport = null;
            previousClip = null;
            incoming = null;
            movingFooter = null;
        }
        try
        {
            if (wasSliding)
                MotionEnded?.Invoke();
        }
        catch (Exception error) { RedlightApp.LogFailure(error); }
        finally
        {
            if (swap is not null)
                TrySwap(swap);
        }
    }

    private static bool TrySwap(Func<bool> swap)
    {
        try { return swap(); }
        catch (Exception error)
        {
            RedlightApp.LogFailure(error);
            return false;
        }
    }

    private static Visual Translate(UIElement element, Compositor compositor, Vector3 from, Vector3 to,
        CompositionEasingFunction easing)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.Duration = Duration;
        animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        animation.InsertKeyFrame(0, from);
        animation.InsertKeyFrame(1, to, easing);
        visual.StartAnimation("Translation", animation);
        return visual;
    }
}
