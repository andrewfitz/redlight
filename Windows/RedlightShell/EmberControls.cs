using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace RedlightShell;

internal sealed class EmberPalette
{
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
    public SolidColorBrush Muted { get; } = new();
    public SolidColorBrush Line { get; } = new();
    public SolidColorBrush Warning { get; } = new();
    public SolidColorBrush Accent { get; } = new();
    public SolidColorBrush AccentInk { get; } = EmberPalette.Brush(20, 12, 10);

    public SolidColorBrush ActionFill { get; } = new();
    public SolidColorBrush ActionInk { get; } = new();

    public EmberPalette() => Update(true, 70);

    public void SetAccent(double level)
    {
        if (HighContrast)
            return;
        Accent.Color = Tint(level);
        ActionFill.Color = IsDark ? Lift(Accent.Color, Rgb(255, 226, 180),
            fill => ContrastScore(Microsoft.UI.Colors.Black, fill) >= 4.6) : Rgb(35, 31, 28);
        ActionInk.Color = IsDark ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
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
        IsDark = dark;
        HighContrast = highContrast;
        if (highContrast)
        {
            Background.Color = SystemColor(5); // COLOR_WINDOW
            Surface.Color = SystemColor(15); // COLOR_BTNFACE
            Raised.Color = Background.Color;
            Text.Color = SystemColor(8); // COLOR_WINDOWTEXT
            Muted.Color = Text.Color;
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
        Background.Color = dark ? Rgb(30, 27, 25) : Rgb(252, 250, 247);
        var wash = dark ? Rgb(255, 238, 224) : Rgb(70, 45, 20);
        Surface.Color = Blend(Background.Color, wash, dark ? 0.06 : 0.07);
        Strong.Color = Blend(Background.Color, wash, dark ? 0.12 : 0.13);
        Band.Color = Blend(Surface.Color, wash, dark ? 0.12 : 0.13);
        Trough.Color = Blend(Background.Color, wash, dark ? 0.06 : 0.10);
        Raised.Color = dark ? Blend(Background.Color, wash, 0.17) : Rgb(255, 255, 255);
        Text.Color = dark ? Rgb(248, 242, 236) : Rgb(35, 31, 28);
        Muted.Color = Blend(Background.Color, Text.Color, dark ? 0.68 : 0.78);
        Tertiary.Color = Blend(Background.Color, Text.Color, dark ? 0.52 : 0.64);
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

    private static double Linear(double value) =>
        value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);

    private static double Luminance(Color color) =>
        0.2126 * Linear(color.R / 255.0) + 0.7152 * Linear(color.G / 255.0) + 0.0722 * Linear(color.B / 255.0);

    private static double LateLuminance(Color color)
    {
        // Late leaves only red and applies the preset's 7% white-point curve.
        const double lateWhitepoint = 0.07;
        var red = color.R / 255.0;
        var rest = 1 - red;
        return Linear(red * (lateWhitepoint + (1 - lateWhitepoint) * rest * rest)) / Linear(lateWhitepoint);
    }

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
        return control;
    }

    public static void Style(ButtonBase button, EmberPalette palette, string id, string name, Brush? background = null)
    {
        button.Background = background ?? palette.Surface;
        button.Foreground = palette.Text;
        button.BorderThickness = new Thickness(0);
        button.CornerRadius = new CornerRadius(10);
        button.Padding = new Thickness(9, 3, 9, 3);
        button.FontFamily = Rounded;
        button.FontSize = 13;
        button.MinHeight = 28;
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, name);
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
        Input.MinWidth = Math.Round(height * 5 / 3);
        var knobSize = height - 4;
        knob = new Border
        {
            Width = knobSize, Height = knobSize, CornerRadius = new CornerRadius(knobSize / 2),
            Margin = new Thickness(2),
        };
        pill = new Border
        {
            Width = Input.MinWidth, Height = height, CornerRadius = new CornerRadius(height / 2), Child = knob,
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
        var focused = Input.FocusState == FocusState.Keyboard;
        var needsEdge = on && !palette.IsDark && EmberPalette.Contrast(palette.Accent.Color, palette.Background.Color) < 1.3;
        pill.BorderBrush = focused || palette.HighContrast ? palette.Text : palette.Band;
        pill.BorderThickness = new Thickness(focused ? 2 : palette.HighContrast || needsEdge ? 1 : 0);
        knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        pill.Opacity = Input.IsEnabled ? 1 : 0.5;
    }
}
