using System.ComponentModel;
using System.Text.Json;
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
    private bool quitting;
    private JsonElement UpdateStatusSnapshot => Field(status, "updates");

    public static bool HasUpdate(JsonElement snapshot)
    {
        var updates = Field(snapshot, "updates");
        return updates.ValueKind == JsonValueKind.Object
            ? Value(updates, "availableVersion") is { Length: > 0 } || Value(updates, "stagedVersion") is { Length: > 0 }
            : availableRelease is not null;
    }
    public static event Action? UpdateAvailabilityChanged;
    private static event Action? UpdateCheckChanged;

    private void AddAutomaticUpdates(StackPanel general)
    {
        var updates = UpdateStatusSnapshot;
        if (Truth(updates, "canCheckAutomatically"))
            AddDividedRow(general, Switch("Check for updates automatically", "CheckAutomatically",
                Truth(updates, "checkAutomatically"), on => new { command = "checkAutomatically", value = on }));

        bool eligible = Truth(updates, "canInstallOnQuit");
        var toggle = SwitchControl("Update automatically", "AutomaticUpdates", eligible && Truth(updates, "automatic"),
            on => new { command = "automaticUpdates", value = on });
        toggle.Input.IsEnabled = eligible;
        var detail = eligible ? "Download verified updates in the background and install them when Redlight next quits."
            : Value(updates, "eligibilityReason") ?? "Automatic updates require a signed per-user installation. You can still check for updates.";
        ToolTipService.SetToolTip(toggle, detail);
        AutomationProperties.SetHelpText(toggle.Input, detail);
        AddDividedRow(general, LabeledRow("Update automatically", toggle));
        if (!eligible)
        {
            var explanation = Body(detail);
            explanation.FontSize = 11;
            explanation.Margin = new Thickness(0, 0, 0, 6);
            AutomationProperties.SetAutomationId(explanation, "AutomaticUpdatesUnavailable");
            general.Children.Add(explanation);
        }
    }

    private void AddUpdateControls()
    {
        var resultMessage = Body("");
        resultMessage.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(resultMessage, AutomationLiveSetting.Polite);
        var check = EmberControls.Button(palette, "Check for updates", "CheckForUpdates");
        MakePill(check);
        var about = ActionButton("About", "Settings-about", () => ShowSection("about"), "About Redlight");
        MakePill(about);
        var quit = EmberControls.Button(palette, quitting ? "Quitting…" : "Quit", "QuitRedlight",
            quitting ? "Quitting Redlight" : "Quit Redlight");
        quit.IsEnabled = !quitting;
        quit.Click += async (_, _) =>
        {
            if (!Connected)
            {
                closeShell?.Invoke();
                return;
            }

            quitting = true;
            quit.IsEnabled = false;
            quit.Content = "Quitting…";
            AutomationProperties.SetName(quit, "Quitting Redlight");
            if (await Execute(new { command = "quit" }))
                return;
            quitting = false;
            if (!Connected)
                closeShell?.Invoke();
            InvalidateDrafts();
            Render();
        };
        MakePill(quit);
        var open = EmberControls.Button(palette, "Read full release notes on GitHub", "OpenUpdateRelease");
        open.Visibility = Visibility.Collapsed;
        var notes = Body("");
        notes.MaxLines = 8;
        notes.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetAutomationId(notes, "UpdateReleaseNotes");
        var updates = UpdateStatusSnapshot;
        bool managed = updates.ValueKind == JsonValueKind.Object;
        var staged = Value(updates, "stagedVersion");
        var version = Value(updates, "availableVersion");
        var hostRelease = version is not null && Uri.TryCreate(Value(updates, "releasePage"), UriKind.Absolute, out var page)
            ? new UpdateResult(UpdateStatus.Available, Value(updates, "currentVersion") ?? "", version, page, "")
            {
                ReleaseNotes = Value(updates, "releaseNotes")
            }
            : null;
        bool CanOpenHistory() => managed
            ? Value(updates, "status") is "failed" or "noCompatibleRelease"
            : lastCheck?.Status is UpdateStatus.Failed or UpdateStatus.NoCompatibleRelease;

        void Refresh()
        {
            var busy = managed ? Truth(updates, "checking") : checking;
            var available = managed ? version is not null || staged is not null : availableRelease is not null;
            check.Content = available ? "Update available" : "Check for updates";
            AutomationProperties.SetName(check, (string)check.Content);
            check.IsEnabled = !busy;
            var message = busy ? "Checking for updates…" :
                managed ? Value(updates, "message") ?? "" : lastCheck?.Message ?? "";
            var changed = EmberControls.SetLiveText(resultMessage, message);
            resultMessage.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmberControls.RaiseLiveRegion(resultMessage, changed && message.Length > 0);
            var release = managed ? hostRelease : availableRelease;
            notes.Text = release?.ReleaseNotes ?? "";
            notes.Visibility = notes.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var link = release is null ? "View releases on GitHub" : "Read full release notes on GitHub";
            open.Content = link;
            AutomationProperties.SetName(open, link);
            open.Visibility = release is not null || !busy && CanOpenHistory() ? Visibility.Visible : Visibility.Collapsed;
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
            if ((managed ? hostRelease : availableRelease) is not null)
            {
                OpenRelease();
                return;
            }

            if (managed)
            {
                check.IsEnabled = false;
                try { await Execute(new { command = "checkUpdates" }); }
                finally { Refresh(); }
                return;
            }
            if (checking)
                return;
            checking = true;
            UpdateCheckChanged?.Invoke();
            try
            {
                using var checker = new ReleaseChecker();
                lastCheck = await checker.CheckAsync();
                var wasAvailable = availableRelease is not null;
                if (lastCheck.Status != UpdateStatus.Failed)
                    availableRelease = lastCheck.Status == UpdateStatus.Available ? lastCheck : null;
                if (wasAvailable != (availableRelease is not null))
                    UpdateAvailabilityChanged?.Invoke();
            }
            finally
            {
                checking = false;
                UpdateCheckChanged?.Invoke();
            }
        };
        void OpenRelease()
        {
            try
            {
                if ((managed ? hostRelease : availableRelease) is { } result)
                    ReleaseChecker.OpenReleasePage(result);
                else if (CanOpenHistory())
                    ReleaseChecker.OpenReleaseHistory();
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                Report("Windows could not open the Redlight release page.");
            }
        }
        open.Click += (_, _) => OpenRelease();
        var bar = new Grid { ColumnSpacing = 6 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        EmberControls.Column(bar, check, 0);
        EmberControls.Column(bar, about, 1);
        quit.HorizontalAlignment = HorizontalAlignment.Right;
        EmberControls.Column(bar, quit, 2);

        Children.Add(bar);
        Children.Add(resultMessage);
        Children.Add(notes);
        Children.Add(open);
        if (Truth(updates, "canInstallNow"))
            Children.Add(CommandButton($"Install version {staged} and restart", "InstallUpdate",
                () => new { command = "installUpdate" }));
    }
}
