using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Redlight.Updates;

namespace RedlightShell;

internal sealed partial class SettingsPage
{
    private static UpdateResult? lastCheck;
    private static UpdateResult? availableRelease;
    private static bool checking;
    public static bool UpdateAvailable => availableRelease is not null;
    public static event Action? UpdateAvailabilityChanged;
    private static event Action? UpdateCheckChanged;

    private void AddUpdateControls()
    {
        var resultMessage = Body("");
        resultMessage.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(resultMessage, AutomationLiveSetting.Polite);
        var check = EmberControls.Button(palette, "Check for updates", "CheckForUpdates");
        MakePill(check);
        var about = ActionButton("About", "Settings-about", () => ShowSection("about"), "About Redlight");
        MakePill(about);
        var quit = CommandButton("Quit", "QuitRedlight", () => new { command = "quit" }, "Quit Redlight");
        MakePill(quit);
        var open = EmberControls.Button(palette, "Open release page", "OpenUpdateRelease");
        open.Visibility = Visibility.Collapsed;
        void Refresh()
        {
            check.IsEnabled = !checking;
            resultMessage.Text = checking ? "Checking for updates…" : lastCheck?.Message ?? "";
            resultMessage.Visibility = resultMessage.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            open.Visibility = UpdateAvailable ? Visibility.Visible : Visibility.Collapsed;
        }
        Refresh();
        check.Loaded += (_, _) =>
        {
            UpdateCheckChanged += Refresh;
            Refresh();
        };
        check.Unloaded += (_, _) => UpdateCheckChanged -= Refresh;
        check.Click += async (_, _) =>
        {
            if (checking)
                return;
            checking = true;
            UpdateCheckChanged?.Invoke();
            try
            {
                using var checker = new ReleaseChecker();
                lastCheck = await checker.CheckAsync();
                var wasAvailable = UpdateAvailable;
                if (lastCheck.Status != UpdateStatus.Failed)
                    availableRelease = lastCheck.Status == UpdateStatus.Available ? lastCheck : null;
                if (wasAvailable != UpdateAvailable)
                    UpdateAvailabilityChanged?.Invoke();
            }
            finally
            {
                checking = false;
                UpdateCheckChanged?.Invoke();
            }
        };
        open.Click += (_, _) =>
        {
            if (availableRelease is not { } result)
                return;

            try { ReleaseChecker.OpenReleasePage(result); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                Report("Windows could not open the Redlight release page.");
            }
        };
        var bar = new Grid { ColumnSpacing = 6 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        EmberControls.Column(bar, check, 0);
        EmberControls.Column(bar, about, 1);
        if (Connected)
        {
            quit.HorizontalAlignment = HorizontalAlignment.Right;
            EmberControls.Column(bar, quit, 2);
        }

        Children.Add(bar);
        Children.Add(resultMessage);
        Children.Add(open);
    }
}
