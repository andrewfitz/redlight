using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;
using Windows.UI;

namespace RedlightShell;

internal sealed class EmberPalette
{
    private Color? lastTint;
    public bool IsDark { get; private set; }
    public bool HighContrast { get; private set; }
    public SolidColorBrush Background { get; } = new();
    public SolidColorBrush Surface { get; } = new();
    public SolidColorBrush Raised { get; } = new();
    public SolidColorBrush Strong { get; } = new();
    public SolidColorBrush Band { get; } = new();
    public SolidColorBrush Trough { get; } = new();
    public SolidColorBrush Tertiary { get; } = new();
    public SolidColorBrush SwitchInk { get; } = new();
    public SolidColorBrush QuietSlider { get; } = new();
    public SolidColorBrush Text { get; } = new();
    public SolidColorBrush Disabled { get; } = new();
    public SolidColorBrush ControlOutline { get; } = new();
    public SolidColorBrush Muted { get; } = new();
    public SolidColorBrush Line { get; } = new();
    public SolidColorBrush Warning { get; } = new();
    public SolidColorBrush Accent { get; } = new();
    public SolidColorBrush AccentInk { get; } = EmberPalette.Brush(20, 12, 10);

    public SolidColorBrush ActionFill { get; } = new();
    public SolidColorBrush ActionInk { get; } = new();

    public EmberPalette() => Update(true, 70);

    public bool SetAccent(double level)
    {
        if (HighContrast)
            return false;
        var tint = Tint(level);
        if (lastTint == tint)
            return false;
        lastTint = tint;
        Accent.Color = tint;
        ActionFill.Color = IsDark ? Lift(tint, Rgb(255, 226, 180),
            fill => ContrastScore(Microsoft.UI.Colors.Black, fill) >= 4.6) : Rgb(35, 31, 28);
        ActionInk.Color = IsDark ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        return true;
    }

    public Color PresetMark(Color swatch)
    {
        if (HighContrast)
            return AccentInk.Color;
        var ink = BestInk(swatch);
        return Lift(Blend(swatch, ink, 0.6), ink, color => ContrastScore(color, swatch) >= 4.5);
    }

    public void Update(bool dark, double color, bool highContrast = false)
    {
        bool themeChanged = IsDark != dark || HighContrast != highContrast;
        IsDark = dark;
        HighContrast = highContrast;
        if (themeChanged)
            lastTint = null;
        if (highContrast)
        {
            Background.Color = SystemColor(5); // COLOR_WINDOW
            Surface.Color = SystemColor(15); // COLOR_BTNFACE
            Raised.Color = Background.Color;
            Text.Color = SystemColor(8); // COLOR_WINDOWTEXT
            Muted.Color = Text.Color;
            Disabled.Color = SystemColor(17); // COLOR_GRAYTEXT
            ControlOutline.Color = Text.Color;
            Line.Color = Text.Color;
            Warning.Color = Text.Color;
            Accent.Color = SystemColor(13); // COLOR_HIGHLIGHT
            AccentInk.Color = SystemColor(14); // COLOR_HIGHLIGHTTEXT
            ActionFill.Color = Accent.Color;
            ActionInk.Color = AccentInk.Color;
            Strong.Color = Raised.Color;
            Band.Color = Raised.Color;
            Trough.Color = Surface.Color;
            Tertiary.Color = Text.Color;
            SwitchInk.Color = Text.Color;
            QuietSlider.Color = Text.Color;
            return;
        }
        if (!themeChanged)
        {
            SetAccent(color);
            return;
        }

        Background.Color = dark ? Rgb(30, 27, 25) : Rgb(252, 250, 247);
        var wash = dark ? Rgb(255, 238, 224) : Rgb(70, 45, 20);
        Surface.Color = Blend(Background.Color, wash, dark ? 0.06 : 0.07);
        Strong.Color = Blend(Background.Color, wash, dark ? 0.12 : 0.13);
        Band.Color = Blend(Surface.Color, wash, dark ? 0.12 : 0.13);
        Trough.Color = Blend(Background.Color, wash, dark ? 0.06 : 0.10);
        Raised.Color = dark ? Blend(Background.Color, wash, 0.17) : Rgb(255, 255, 255);
        Text.Color = dark ? Rgb(248, 242, 236) : Rgb(35, 31, 28);
        Muted.Color = Blend(Background.Color, Text.Color, dark ? 0.68 : 0.78);
        Tertiary.Color = Blend(Background.Color, Text.Color, dark ? 0.56 : 0.68);
        Disabled.Color = Tertiary.Color;
        ControlOutline.Color = Microsoft.UI.Colors.Transparent;
        Line.Color = Blend(Surface.Color, wash, dark ? 0.06 : 0.07);
        Warning.Color = dark ? Rgb(248, 190, 82) : Rgb(150, 86, 18);
        SetAccent(color);
        AccentInk.Color = Rgb(20, 12, 10);
        SwitchInk.Color = dark ? Rgb(255, 255, 255) : Rgb(45, 45, 45);
        QuietSlider.Color = Grey(Blend(Surface.Color, Text.Color, dark ? 0.68 : 0.78));
    }

    public static Color Tint(double percent)
    {
        var value = Math.Clamp(percent, 0, 100);
        var red = Rgb(204, 44, 26);
        var ember = Rgb(232, 84, 46);
        var peach = Rgb(248, 156, 86);
        var white = Rgb(255, 249, 236);
        return value switch
        {
            <= 34 => Blend(red, ember, value / 34),
            <= 70 => Blend(ember, peach, (value - 34) / 36),
            _ => Blend(peach, white, (value - 70) / 30),
        };
    }

    public Color Swatch(double percent) => HighContrast ? Accent.Color : Tint(percent);

    public Color WhitepointFill(double value)
    {
        var accent = Accent.Color;
        var muted = Blend(accent, Grey(accent), 0.35);
        var dim = Blend(Microsoft.UI.Colors.Black, muted, 0.60);
        var ink = BestInk(accent);
        // Keep the same white-point tint in both themes. Its outer track and
        // outline provide the contrast against each theme's surrounding surface.
        var referenceBand = Blend(Blend(Rgb(252, 250, 247), Rgb(70, 45, 20), 0.07), Rgb(70, 45, 20), 0.13);
        var bottom = Lift(dim, muted, fill => ContrastScore(ink, fill) >= 3.1 &&
            Contrast(fill, referenceBand) >= 1.45);
        return Blend(bottom, accent, value / 100);
    }

    public Color Grabber(Color fill, bool quiet = false)
    {
        if (HighContrast)
            return AccentInk.Color;
        if (quiet && IsDark)
            return Rgb(27, 27, 27);
        var ink = quiet ? Microsoft.UI.Colors.Black : BestInk(fill);
        return Lift(Blend(fill, ink, IsDark ? 0.50 : 0.88), ink, color => ContrastScore(color, fill) >= 4.5);
    }

    public static Color BestInk(Color fill)
    {
        var black = Microsoft.UI.Colors.Black;
        var white = Microsoft.UI.Colors.White;
        return ContrastScore(black, fill) >= ContrastScore(white, fill) ? black : white;
    }

    private static Color Lift(Color start, Color end, Func<Color, bool> reachesTarget)
    {
        if (reachesTarget(start))
            return start;
        if (!reachesTarget(end))
            return end;
        var low = 0.0;
        var high = 1.0;
        for (var i = 0; i < 14; i++)
        {
            var mix = (low + high) / 2;
            if (reachesTarget(Blend(start, end, mix)))
                high = mix;
            else
                low = mix;
        }
        return Blend(start, end, high);
    }

    public static double Contrast(Color first, Color second) => Ratio(Luminance(first), Luminance(second));

    private static double ContrastScore(Color first, Color second) =>
        Math.Min(Contrast(first, second), LateContrast(first, second));

    private static double LateContrast(Color first, Color second) =>
        Ratio(LateLuminance(first), LateLuminance(second));

    private static double Ratio(double a, double b) => (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);

    private static double Luminance(Color color) => PaletteLuminance.Srgb(color.R, color.G, color.B);

    private static double LateLuminance(Color color) => PaletteLuminance.Late(color.R);

    private static Color Grey(Color color)
    {
        var light = Luminance(color);
        var encoded = light <= 0.0031308 ? light * 12.92 : 1.055 * Math.Pow(light, 1.0 / 2.4) - 0.055;
        var channel = (byte)Math.Round(encoded * 255);
        return Rgb(channel, channel, channel);
    }

    private static Color SystemColor(int index)
    {
        var color = GetSysColor(index);
        return Rgb((byte)color, (byte)(color >> 8), (byte)(color >> 16));
    }

    public static bool IsHighContrastEnabled()
    {
        const uint getHighContrast = 0x0042;
        var settings = new HighContrastSettings { Size = (uint)Marshal.SizeOf<HighContrastSettings>() };
        return SystemParametersInfoW(getHighContrast, settings.Size, ref settings, 0) && (settings.Flags & 1) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastSettings
    {
        public uint Size;
        public uint Flags;
        public nint Scheme;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint parameter, ref HighContrastSettings result, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int index);

    public static SolidColorBrush Brush(byte red, byte green, byte blue) => new(Rgb(red, green, blue));
    public static Color Rgb(byte red, byte green, byte blue) => Color.FromArgb(255, red, green, blue);

    public static Color Blend(Color a, Color b, double amount) => Rgb(
        (byte)Math.Round(a.R + (b.R - a.R) * amount),
        (byte)Math.Round(a.G + (b.G - a.G) * amount),
        (byte)Math.Round(a.B + (b.B - a.B) * amount));
}

internal static class EmberControls
{
    internal static FontFamily Rounded => (FontFamily)Application.Current.Resources["ContentControlThemeFontFamily"];

    public static TextBlock Label(string text, Brush brush, double size = 13, bool bold = false) => new()
    {
        Text = text,
        FontFamily = Rounded,
        FontSize = size,
        Foreground = brush,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static TextBlock PopoverLabel(string text, Brush brush, double size = 13, bool bold = false)
    {
        var label = Label(text, brush, size);
        label.FontWeight = bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Medium;
        return label;
    }

    public static Button Button(EmberPalette palette, string visual, string id, string? name = null)
    {
        var control = new Button { Content = visual };
        Style(control, palette, id, name ?? visual);
        if (visual.Length > 0)
        {
            control.Padding = new Thickness(12, 5, 12, 5);
            control.MinHeight = 32;
        }
        return control;
    }

    internal sealed record ToggleStateBrushes(Brush CheckedBackground, Brush CheckedForeground,
        Brush? Background = null, Brush? DisabledCheckedBackground = null);

    public static void Style(ButtonBase button, EmberPalette palette, string id, string name, Brush? background = null,
        ToggleStateBrushes? toggleBrushes = null)
    {
        button.Background = background ?? palette.Surface;
        button.Foreground = palette.Text;
        button.BorderThickness = new Thickness(1);
        button.BorderBrush = palette.ControlOutline;
        button.CornerRadius = new CornerRadius(10);
        button.Padding = new Thickness(9, 3, 9, 3);
        button.FontFamily = Rounded;
        button.FontSize = 13;
        button.MinHeight = 28;
        bool toggle = button is ToggleButton and not RadioButton;
        var prefix = toggle ? "ToggleButton" :
            button is RadioButton ? "RadioButton" : "Button";
        if (toggle && toggleBrushes is not null)
        {
            if (toggleBrushes.Background is { } uncheckedBackground)
                button.Resources["ToggleButtonBackground"] = uncheckedBackground;
            button.Resources["ToggleButtonBackgroundChecked"] = toggleBrushes.CheckedBackground;
            button.Resources["ToggleButtonForegroundChecked"] = toggleBrushes.CheckedForeground;
        }
        foreach (var state in new[] { "PointerOver", "Pressed", "Disabled" })
        {
            bool disabled = state == "Disabled";
            button.Resources[$"{prefix}Background{state}"] = (toggle ? toggleBrushes?.Background : null) ??
                (disabled ? button.Background : state == "Pressed" ? palette.Strong : palette.Raised);
            button.Resources[$"{prefix}Foreground{state}"] = disabled ? palette.Disabled : palette.Text;
            button.Resources[$"{prefix}BorderBrush{state}"] = palette.ControlOutline;
            if (toggle)
            {
                button.Resources[$"{prefix}BackgroundChecked{state}"] = disabled
                    ? toggleBrushes?.DisabledCheckedBackground ?? palette.Surface
                    : toggleBrushes?.CheckedBackground ?? palette.ActionFill;
                button.Resources[$"{prefix}ForegroundChecked{state}"] = disabled ? palette.Disabled :
                    toggleBrushes?.CheckedForeground ?? palette.ActionInk;
                button.Resources[$"{prefix}BorderBrushChecked{state}"] = palette.ControlOutline;
            }
        }
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, name);
    }

    public static bool SetLiveText(TextBlock label, string text)
    {
        if (label.Text == text)
            return false;
        label.Text = text;
        return true;
    }

    public static void RaiseLiveRegion(TextBlock label, bool changed = true)
    {
        if (changed && label.IsLoaded)
            FrameworkElementAutomationPeer.CreatePeerForElement(label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    public static void SetDisclosureVisibility(FrameworkElement content, bool animate, bool expand)
    {
        bool wasVisible = content.Visibility == Visibility.Visible;
        content.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        if (!animate || !expand || wasVisible || !content.IsLoaded || !new UISettings().AnimationsEnabled)
            return;

        var visual = ElementCompositionPreview.GetElementVisual(content);
        var compositor = visual.Compositor;
        var previous = visual.Clip;
        // A second expansion can start before the first reveal finishes.
        if (previous is InsetClip)
            return;
        var clip = compositor.CreateInsetClip();
        var progress = compositor.CreatePropertySet();
        progress.InsertScalar("Fraction", 0);
        var inset = compositor.CreateExpressionAnimation("element.Size.Y * (1 - state.Fraction)");
        inset.SetReferenceParameter("element", visual);
        inset.SetReferenceParameter("state", progress);
        clip.StartAnimation("BottomInset", inset);
        visual.Clip = clip;
        var reveal = compositor.CreateScalarKeyFrameAnimation();
        reveal.Duration = TimeSpan.FromMilliseconds(280);
        reveal.InsertKeyFrame(1, 1, compositor.CreateCubicBezierEasingFunction(new Vector2(.2f, .9f), new Vector2(.25f, 1)));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            if (visual.Clip == clip)
                visual.Clip = previous;
            clip.StopAnimation("BottomInset");
        };
        progress.StartAnimation("Fraction", reveal);
        batch.End();
    }

    public static FontIcon Symbol(string glyph, Brush brush, double size)
    {
        var icon = new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = size, Foreground = brush };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        return icon;
    }

    public static void Column(Grid grid, FrameworkElement item, int column)
    {
        Grid.SetColumn(item, column);
        grid.Children.Add(item);
    }

    public static void Heading(TextBlock text, AutomationHeadingLevel level) =>
        AutomationProperties.SetHeadingLevel(text, level);
}

internal sealed class EmberDisclosureButton(Action<bool> change) : Button
{
    private bool expanded;

    internal void SetExpanded(bool value)
    {
        if (expanded == value)
            return;
        var previous = State;
        expanded = value;
        FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
            ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, previous, State);
    }

    private ExpandCollapseState State => expanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this, change);

    private sealed class Peer(EmberDisclosureButton button, Action<bool> change)
        : ButtonAutomationPeer(button), IExpandCollapseProvider
    {
        public ExpandCollapseState ExpandCollapseState => button.State;
        public void Expand() { if (button.IsEnabled && !button.expanded) change(true); }
        public void Collapse() { if (button.IsEnabled && button.expanded) change(false); }
        protected override object GetPatternCore(PatternInterface pattern) =>
            pattern == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(pattern);
    }
}

internal sealed class EmberToggle : Grid
{
    private readonly Border pill;
    private readonly Border knob;
    private readonly EmberPalette palette;
    private readonly SolidColorBrush onKnob = new();

    public ToggleButton Input { get; }

    public EmberToggle(EmberPalette palette, string id, string name, double height = 18)
    {
        this.palette = palette;
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Input = new ToggleButton
        {
            Opacity = 0.01, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
        };
        EmberControls.Style(Input, palette, id, name, transparent);
        Input.Padding = new Thickness(0);
        var pillWidth = Math.Round(height * 5 / 3);
        Input.MinWidth = Math.Max(24, pillWidth);
        var knobSize = height - 4;
        knob = new Border
        {
            Width = knobSize, Height = knobSize, CornerRadius = new CornerRadius(knobSize / 2),
            Margin = new Thickness(2),
        };
        pill = new Border
        {
            Width = pillWidth, Height = height, CornerRadius = new CornerRadius(height / 2), Child = knob,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        Children.Add(pill);
        Children.Add(Input);
        Input.Checked += (_, _) => Repaint();
        Input.Unchecked += (_, _) => Repaint();
        Input.IsEnabledChanged += (_, _) => Repaint();
        Input.GotFocus += (_, _) => Repaint();
        Input.LostFocus += (_, _) => Repaint();
        Repaint();
    }

    public void Repaint()
    {
        var on = Input.IsChecked == true;
        pill.Background = on ? palette.Accent : palette.Strong;
        onKnob.Color = palette.HighContrast ? palette.AccentInk.Color : EmberPalette.BestInk(palette.Accent.Color);
        knob.Background = on ? onKnob : palette.SwitchInk;
        var focused = Input.FocusState is FocusState.Keyboard or FocusState.Programmatic;
        var needsEdge = on && EmberPalette.Contrast(palette.Accent.Color, palette.Strong.Color) < 3;
        pill.BorderBrush = !Input.IsEnabled && palette.HighContrast ? palette.Disabled : palette.Text;
        if (!Input.IsEnabled && palette.HighContrast)
            knob.Background = palette.Disabled;
        pill.BorderThickness = new Thickness(focused ? 2 : palette.HighContrast || needsEdge ? 1 : 0);
        knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        pill.Opacity = Input.IsEnabled || palette.HighContrast ? 1 : 0.5;
    }
}
