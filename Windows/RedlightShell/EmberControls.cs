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
    public SolidColorBrush Text { get; } = new();
    public SolidColorBrush Muted { get; } = new();
    public SolidColorBrush Line { get; } = new();
    public SolidColorBrush Warning { get; } = new();
    public SolidColorBrush Accent { get; } = new();
    public SolidColorBrush AccentInk { get; } = EmberPalette.Brush(20, 12, 10);

    public EmberPalette() => Update(true, 70);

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
            return;
        }
        Background.Color = dark ? Rgb(30, 27, 25) : Rgb(252, 250, 247);
        Surface.Color = dark ? Rgb(43, 39, 37) : Rgb(239, 235, 231);
        Raised.Color = dark ? Rgb(76, 69, 64) : Rgb(255, 255, 255);
        Text.Color = dark ? Rgb(248, 242, 236) : Rgb(35, 31, 28);
        Muted.Color = dark ? Rgb(191, 182, 174) : Rgb(76, 65, 54);
        Line.Color = dark ? Rgb(100, 91, 83) : Rgb(173, 161, 151);
        Warning.Color = dark ? Rgb(255, 179, 125) : Rgb(126, 53, 21);
        Accent.Color = Tint(color);
        AccentInk.Color = Rgb(20, 12, 10);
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
    public static TextBlock Label(string text, Brush brush, double size = 13, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = brush,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center,
    };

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
        button.FontSize = 13;
        button.MinHeight = 28;
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, name);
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

    public ToggleButton Input { get; }

    public EmberToggle(EmberPalette palette, string id, string name)
    {
        this.palette = palette;
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Input = new ToggleButton
        {
            Opacity = 0.01, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
        };
        EmberControls.Style(Input, palette, id, name, transparent);
        Input.Padding = new Thickness(0);
        Input.MinWidth = 36;
        knob = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Margin = new Thickness(2) };
        pill = new Border
        {
            Width = 30, Height = 16, CornerRadius = new CornerRadius(8), Child = knob,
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
        pill.Background = on ? palette.Accent : palette.Raised;
        knob.Background = on ? palette.AccentInk : palette.Text;
        pill.BorderBrush = palette.Line;
        pill.BorderThickness = new Thickness(Input.FocusState == FocusState.Keyboard ? 2 : palette.HighContrast ? 1 : 0);
        knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        pill.Opacity = Input.IsEnabled ? 1 : 0.5;
    }
}
