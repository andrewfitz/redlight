using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Redlight.Updates;

namespace RedlightShell;

internal sealed partial class SettingsPage
{
    private void AddUpdateControls(StackPanel parent)
    {
        var resultMessage = Body("");
        resultMessage.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(resultMessage, AutomationLiveSetting.Polite);
        var check = EmberControls.Button(palette, "Check for updates", "CheckForUpdates");
        var open = EmberControls.Button(palette, "Open release page", "OpenUpdateRelease");
        open.Visibility = Visibility.Collapsed;
        UpdateResult? result = null;
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            open.Visibility = Visibility.Collapsed;
            resultMessage.Text = "Checking for updates…";
            resultMessage.Visibility = Visibility.Visible;
            try
            {
                using var checker = new ReleaseChecker();
                result = await checker.CheckAsync();
                resultMessage.Text = result.Message;
                if (result.Status == UpdateStatus.Available)
                    open.Visibility = Visibility.Visible;
            }
            finally { check.IsEnabled = true; }
        };
        open.Click += (_, _) =>
        {
            if (result is null)
                return;

            try { ReleaseChecker.OpenReleasePage(result); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                Report("Windows could not open the Redlight release page.");
            }
        };
        parent.Children.Add(check);
        parent.Children.Add(resultMessage);
        parent.Children.Add(open);
    }
}
