using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace RedlightShell;

internal sealed class PausePill : Grid
{
    private const double IdleWidth = 48;
    private readonly Button main;
    private readonly Button options;
    private readonly UIElement bars;
    private readonly FontIcon play;
    private readonly TextBlock count;
    private readonly TextBlock previousCount;
    private readonly Grid countViewport;
    private readonly TranslateTransform countOffset = new();
    private readonly TranslateTransform previousCountOffset = new();
    private Storyboard? rolling;
    private readonly UISettings system = new();
    private readonly DispatcherTimer clock = new();
    private Storyboard? resizing;
    private DateTimeOffset? end;
    private long shownMinutes;
    private bool looking;
    private bool visible;
    private bool started;
    private double targetWidth = IdleWidth;

    public bool Paused => end.HasValue;

    public PausePill(EmberPalette palette, Button main, Button options, UIElement bars)
    {
        this.main = main;
        this.options = options;
        this.bars = bars;
        Width = IdleWidth;
        MinHeight = 26;
        Background = palette.Surface;
        CornerRadius = new CornerRadius(13);
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        play = EmberControls.Symbol("\uE768", palette.Accent, 9);
        play.Opacity = 0;
        var glyph = new Grid { Width = 13.5, Children = { bars, play } };
        AutomationProperties.SetAccessibilityView(glyph, AccessibilityView.Raw);
        count = EmberControls.PopoverLabel("", palette.Text, 11.5, true);
        count.RenderTransform = countOffset;
        previousCount = EmberControls.PopoverLabel("", palette.Text, 11.5, true);
        previousCount.RenderTransform = previousCountOffset;
        previousCount.Opacity = 0;
        Typography.SetNumeralAlignment(count, FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(previousCount, FontNumeralAlignment.Tabular);
        // The outgoing text must not contribute to the pill's desired width.
        var overlay = new Canvas { IsHitTestVisible = false, Children = { previousCount } };
        var clip = new RectangleGeometry();
        countViewport = new Grid { Opacity = 0, Clip = clip, Children = { count, overlay } };
        countViewport.SizeChanged += (_, args) => clip.Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height);
        AutomationProperties.SetAccessibilityView(countViewport, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(count, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(previousCount, AccessibilityView.Raw);
        main.Height = double.NaN;
        main.MinHeight = 26;
        main.MinWidth = 24;
        main.HorizontalAlignment = HorizontalAlignment.Stretch;
        main.HorizontalContentAlignment = HorizontalAlignment.Left;
        main.Padding = new Thickness(9, 0, 0, 0);
        main.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { glyph, countViewport } };
        EmberControls.Column(this, main, 0);
        EmberControls.Column(this, options, 1);
        clock.Tick += (_, _) => UpdateClock();
        Unloaded += (_, _) => SetActive(false);
    }

    public void SetActive(bool active)
    {
        if (visible == active)
            return;
        visible = active;
        if (active && Paused)
            UpdateClock();
        if (!active)
        {
            clock.Stop();
            StopRoll();
            resizing?.Stop();
            resizing = null;
        }
    }

    public void Update(DateTimeOffset? pausedUntil, bool peeking)
    {
        bool wasPaused = Paused;
        bool wasLooking = looking;
        bool endChanged = end != pausedUntil;
        end = pausedUntil;
        looking = peeking && !Paused;
        if (started && !endChanged && wasLooking == looking)
            return;

        bool motion = started && visible && IsLoaded && system.AnimationsEnabled;
        started = true;
        ScalarTransition? Fade() => motion ? new() { Duration = TimeSpan.FromMilliseconds(220) } : null;
        bars.OpacityTransition = Fade();
        play.OpacityTransition = Fade();
        countViewport.OpacityTransition = Fade();
        bars.Opacity = Paused ? 0 : 1;
        play.Opacity = Paused ? 1 : 0;
        countViewport.Opacity = Paused ? 1 : 0;
        options.Visibility = Paused ? Visibility.Collapsed : Visibility.Visible;
        main.CornerRadius = Paused ? new CornerRadius(13) : new CornerRadius(13, 0, 0, 13);
        AutomationProperties.SetName(main, Paused ? "Resume Redlight" : "Pause Redlight for 30 minutes");
        if (Paused)
        {
            UpdateClock(animateWidth: motion && !wasPaused);
        }
        else
        {
            shownMinutes = 0;
            clock.Stop();
            StopRoll();
            Resize(IdleWidth, motion && wasPaused);
            AutomationProperties.SetItemStatus(main, looking ? "Peeking" : "");
            ToolTipService.SetToolTip(main, "Pause Redlight for 30 minutes");
        }
    }

    private void UpdateClock(bool animateWidth = false)
    {
        clock.Stop();
        if (end is not { } until)
            return;
        var countdown = PauseCountdown.From(until - DateTimeOffset.Now);
        if (countdown.Minutes != shownMinutes)
        {
            bool roll = shownMinutes > countdown.Minutes && visible && IsLoaded && system.AnimationsEnabled;
            shownMinutes = countdown.Minutes;
            AutomationProperties.SetItemStatus(main, $"Paused, {countdown.Spoken} left");
            ToolTipService.SetToolTip(main, $"Resume Redlight ({countdown.Long} left)");
            StopRoll();
            if (roll && count.Text != countdown.Compact)
                RollCount();
            count.Text = countdown.Compact;
            count.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // Leading inset + glyph + label gap + measured countdown + trailing inset.
            Resize(9 + 13.5 + 5 + Math.Ceiling(count.DesiredSize.Width) + 10, animateWidth);
        }

        if (visible && countdown.NextTick is { } delay)
        {
            clock.Interval = delay + TimeSpan.FromMilliseconds(10);
            clock.Start();
        }
    }

    private void RollCount()
    {
        previousCount.Text = count.Text;
        double travel = Math.Max(1, count.ActualHeight);
        var duration = TimeSpan.FromMilliseconds(500);
        DoubleAnimation Animate(DependencyObject target, string property, double from, double to)
        {
            var animation = new DoubleAnimation
            {
                From = from, To = to, Duration = duration,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                FillBehavior = FillBehavior.Stop,
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            return animation;
        }

        rolling = new Storyboard
        {
            Children =
            {
                Animate(countOffset, "Y", travel, 0),
                Animate(previousCountOffset, "Y", 0, -travel),
                Animate(count, "Opacity", 0, 1),
                Animate(previousCount, "Opacity", 1, 0),
            },
        };
        rolling.Begin();
    }

    private void StopRoll()
    {
        rolling?.Stop();
        rolling = null;
    }

    private void Resize(double width, bool animate)
    {
        if (Math.Abs(width - targetWidth) < .01)
            return;
        double current = Width;
        resizing?.Stop();
        resizing = null;
        Width = targetWidth = width;
        if (!animate)
            return;
        var change = new DoubleAnimation
        {
            From = current, To = width, Duration = TimeSpan.FromMilliseconds(400),
            EnableDependentAnimation = true, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        Storyboard.SetTarget(change, this);
        Storyboard.SetTargetProperty(change, "Width");
        resizing = new Storyboard { Children = { change } };
        resizing.Begin();
    }
}
