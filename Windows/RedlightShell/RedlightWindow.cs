using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace RedlightShell;

internal sealed class RedlightWindow : Window
{
    public RedlightWindow()
    {
        Title = "Redlight";
        AppWindow.Resize(new SizeInt32(620, 530));
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                MaxWidth = 520,
                Padding = new Thickness(28),
                Spacing = 20,
                Children =
                {
                    Heading("Redlight", 32, AutomationHeadingLevel.Level1),
                    new InfoBar
                    {
                        Title = "Engine disconnected",
                        Message = "Display controls require a connection to the Redlight engine.",
                        Severity = InfoBarSeverity.Warning,
                        IsClosable = false,
                        IsOpen = true,
                    },
                    Section("Displays", "Display status is unavailable."),
                    Section("Mode", "Auto and Manual are unavailable."),
                    new Expander
                    {
                        Header = "Settings",
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = new StackPanel
                        {
                            Spacing = 12,
                            Children =
                            {
                                Body("Display settings require an engine connection."),
                                new Expander
                                {
                                    Header = "About Redlight",
                                    HorizontalAlignment = HorizontalAlignment.Stretch,
                                    Content = Body(
                                        $"Windows shell probe\nProcess architecture: {RuntimeInformation.ProcessArchitecture}"),
                                },
                            },
                        },
                    },
                },
            },
        };
    }

    private static StackPanel Section(string title, string description) => new()
    {
        Spacing = 4,
        Children = { Heading(title, 18, AutomationHeadingLevel.Level2), Body(description) },
    };

    private static TextBlock Heading(string value, double size, AutomationHeadingLevel level)
    {
        var heading = Body(value);
        heading.FontSize = size;
        heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, level);
        return heading;
    }

    private static TextBlock Body(string value) => new()
    {
        Text = value,
        TextWrapping = TextWrapping.Wrap,
    };
}
