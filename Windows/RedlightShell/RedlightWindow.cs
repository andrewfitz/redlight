using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Point = global::Windows.Foundation.Point;
using Size = global::Windows.Foundation.Size;
using Redlight.Client;

namespace RedlightShell;

internal sealed partial class RedlightWindow : Window
{
    private readonly IProductClient client;
    private readonly EmberPalette palette = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim connection = new(1);
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer previewRenewal = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer writes = new() { Interval = TimeSpan.FromMilliseconds(85) };
    private readonly Dictionary<string, object> pending = [];
    private Dictionary<SettingsDraftKey, object> settingsDrafts = [];
    private readonly HashSet<string> inFlight = [];
    private readonly ScrollViewer scroll;
    private readonly StackPanel controls = new() { Spacing = 12 };
    private readonly StackPanel displays = new();
    private readonly Grid presets = new() { ColumnSpacing = 5 };
    private readonly StackPanel manual = new() { Spacing = 8 };
    private readonly StackPanel automatic = new() { Spacing = 5 };
    private readonly PopupPager modePane = new();
    private readonly PopupPager pagePager = new();
    private readonly TextBlock stateLine;
    private readonly TextBlock unavailable;
    private readonly TextBlock error;
    private readonly Button location;
    private readonly EmberAppRules rules;
    private readonly Button settingsLink;
    private readonly Button pause;
    private readonly UIElement pauseGlyph;
    private readonly UIElement peekGlyph;
    private readonly StackPanel resumeContent;
    private readonly TextBlock resumeCountdown;
    private readonly Button pauseOptions;
    private readonly FontIcon pauseChevron;
    private readonly StackPanel pauseLengths;
    private readonly Button pauseUntilSunrise;
    private readonly Button retry;
    private readonly Button appearance;
    private readonly UIElement moon;
    private readonly FontIcon sun;
    private readonly Button save;
    private readonly StackPanel savePanel;
    private readonly TextBlock saveHint;
    private readonly ModeSegment auto;
    private readonly ModeSegment manualMode;
    private readonly EmberToggle master;
    private readonly EmberLevel color;
    private readonly EmberLevel whitepoint;
    private readonly EmberLevel saturation;
    private readonly SolarArc arc;
    private readonly Dictionary<string, (double Low, double High)> editedLimits = [];
    private SettingsPage? settings;
    private Control? controlsReturnFocus;
    private JsonElement status;
    private bool connected;
    private bool updating;
    private bool savingPreset;
    private LimitPreviewCommand? currentLimitPreview;
    private bool? paintedMode;
    private long lastSolarMinute;
    private string displaySignature = "";
    private string presetSignature = "";

    public RedlightWindow(IProductClient client)
    {
        this.client = client;
        modePane.MotionEnded += () => PagerHeightSettled?.Invoke();
        pagePager.MotionEnded += () => PagerHeightSettled?.Invoke();
        Title = "Redlight";
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                settings?.CancelShortcutRecording();
        };

        var root = new Grid { Background = palette.Background, RequestedTheme = ElementTheme.Dark };
        var page = pagePager.Body;
        page.Padding = new Thickness(14);
        page.Spacing = 7;
        pagePager.MaxWidth = 300;
        scroll = new ScrollViewer
        {
            Content = pagePager,
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        page.Children.Add(controls);
        error = EmberControls.PopoverLabel("", palette.Warning, 12);
        error.TextWrapping = TextWrapping.Wrap;
        error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(error, "CommandError");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        page.Children.Add(error);
        root.Children.Add(scroll);
        Content = root;

        var title = EmberControls.PopoverLabel("Redlight", palette.Text, 14, true);
        EmberControls.Heading(title, AutomationHeadingLevel.Level1);
        var header = Row(6, GridLength.Auto, GridLength.Auto, GridLength.Auto);
        header.Height = 26;
        EmberControls.Column(header, title, 0);

        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        pause = HeaderButton("Pause", "Pause Redlight for 30 minutes");
        pause.Background = clear;
        pause.Width = 24;
        pauseGlyph = PauseGlyph();
        peekGlyph = EmberControls.Symbol("\uE7B3", palette.Text, 10);
        resumeCountdown = EmberControls.PopoverLabel("", palette.Text, 12);
        resumeContent = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children = { EmberControls.Symbol("\uE768", palette.Accent, 9), resumeCountdown },
        };
        pause.Click += async (_, _) => await Send(new { command = "pause", value = !Paused });
        pauseOptions = HeaderButton("PauseOptions", "Pause lengths");
        pauseOptions.Background = clear;
        pauseOptions.Width = 22;
        pauseOptions.CornerRadius = new CornerRadius(0, 13, 13, 0);
        pauseChevron = EmberControls.Symbol("\uE70D", palette.Tertiary, 10);
        pauseOptions.Content = pauseChevron;
        AutomationProperties.SetHelpText(pauseOptions, "Pause for another length");
        ToolTipService.SetToolTip(pauseOptions, "Pause for another length");
        var pauseGroup = new StackPanel { Orientation = Orientation.Horizontal };
        pauseGroup.Children.Add(pause);
        pauseGroup.Children.Add(pauseOptions);
        EmberControls.Column(header, new Border
        {
            CornerRadius = new CornerRadius(13), Background = palette.Surface, Child = pauseGroup,
        }, 1);

        appearance = HeaderButton("Appearance", "Switch to light appearance");
        appearance.Width = 26;
        moon = CrescentMoon();
        sun = EmberControls.Symbol("\uE706", palette.Text, 13);
        appearance.Content = new Grid { Width = 13, Height = 13, Children = { moon, sun } };
        appearance.Click += async (_, _) => await Send(new { command = "appearance", value = palette.IsDark ? "light" : "dark" });
        EmberControls.Column(header, appearance, 2);
        master = new EmberToggle(palette, "Master", "Enable Redlight") { Margin = new Thickness(2, 0, 0, 0) };
        master.Input.MinHeight = 26;
        WireToggle(master.Input, value => new { command = "master", value });
        EmberControls.Column(header, master, 3);
        controls.Children.Add(header);

        stateLine = EmberControls.PopoverLabel("", palette.Warning, 12);
        stateLine.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(stateLine, "EngineStatus");
        AutomationProperties.SetLiveSetting(stateLine, AutomationLiveSetting.Polite);
        controls.Children.Add(stateLine);
        var pauseLabel = EmberControls.PopoverLabel("Pause for", palette.Tertiary, 11.5);
        pauseLabel.VerticalAlignment = VerticalAlignment.Center;
        pauseUntilSunrise = PauseLengthButton("Until sunrise", "Pause until sunrise", 0);
        pauseLengths = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children =
            {
                pauseLabel,
                PauseLengthButton("30 m", "Pause for 30 minutes", 30),
                PauseLengthButton("1 h", "Pause for 1 hour", 60),
                PauseLengthButton("2 h", "Pause for 2 hours", 120),
                pauseUntilSunrise,
            },
        };
        pauseOptions.Click += (_, _) => SetPauseLengthsExpanded(pauseLengths.Visibility != Visibility.Visible);
        SetPauseLengthsExpanded(false);
        controls.Children.Add(pauseLengths);
        retry = EmberControls.Button(palette, "Reconnect", "Reconnect");
        retry.Visibility = Visibility.Collapsed;
        retry.Click += async (_, _) => await Refresh(true);
        controls.Children.Add(retry);
        controls.Children.Add(new Border
        {
            Background = palette.Surface, CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 2, 12, 2), Child = displays,
        });

        var mode = new Grid { Padding = new Thickness(2) };
        mode.ColumnDefinitions.Add(new ColumnDefinition());
        mode.ColumnDefinitions.Add(new ColumnDefinition());
        auto = ModeButton("Auto", "ModeAuto", true);
        manualMode = ModeButton("Manual", "ModeManual", false);
        EmberControls.Column(mode, auto.View, 0);
        EmberControls.Column(mode, manualMode.View, 1);
        controls.Children.Add(new Border
        {
            Background = palette.Trough, CornerRadius = new CornerRadius(10), Child = mode,
        });

        arc = new SolarArc(palette);
        automatic.Children.Add(arc);
        location = NavigationButton("Set location for Auto", "OpenLocation");
        location.Click += (_, _) => OpenSettings(section: "location", returnFocus: location);
        automatic.Children.Add(location);
        modePane.Margin = new Thickness(-14, 0, -14, 0);
        modePane.Body.Padding = new Thickness(14, 0, 14, 0);
        modePane.Body.Spacing = 12;
        modePane.Body.Children.Add(automatic);

        manual.Children.Add(presets);
        save = EmberControls.Button(palette, "Save to a preset…", "SavePreset", "Save to a preset");
        save.Background = clear;
        save.Foreground = palette.Muted;
        save.FontSize = 12;
        save.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
        save.MinHeight = 0;
        save.Height = 16;
        save.Padding = new Thickness(0);
        save.Click += (_, _) =>
        {
            savingPreset = !savingPreset;
            ShowPresets();
        };
        save.HorizontalAlignment = HorizontalAlignment.Left;
        saveHint = EmberControls.PopoverLabel("", palette.Tertiary, 12);
        saveHint.Visibility = Visibility.Collapsed;
        saveHint.TextTrimming = TextTrimming.CharacterEllipsis;
        var saveRow = Row(8);
        saveRow.ColumnDefinitions[0].Width = GridLength.Auto;
        saveRow.ColumnDefinitions.Add(new ColumnDefinition());
        EmberControls.Column(saveRow, save, 0);
        EmberControls.Column(saveRow, saveHint, 1);
        var presetCaption = EmberControls.PopoverLabel("Presets are also the stops Auto moves through.", palette.Tertiary, 11);
        presetCaption.Height = 13;
        presetCaption.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(presetCaption, presetCaption.Text);
        savePanel = new StackPanel { Spacing = 3, Children = { saveRow, presetCaption } };
        modePane.Body.Children.Add(manual);

        color = new EmberLevel(palette, "color", "Color temp", QueueLevel, QueueLimit, ResetChannel, PreviewLimit);
        whitepoint = new EmberLevel(palette, "whitepoint", "White point", QueueLevel, QueueLimit, ResetChannel, PreviewLimit);
        saturation = new EmberLevel(palette, "saturation", "Saturation", QueueLevel, QueueLimit, ResetChannel);
        WireToggle(saturation.Toggle!.Input, value => new { command = "saturationEnabled", value });
        AddAppRuleLine();
        WireAppRuleSlider(color, "color");
        WireAppRuleSlider(whitepoint, "whitepoint");
        WireAppRuleSlider(saturation, "saturation");
        WireSaturationPreview();
        unavailable = EmberControls.PopoverLabel("", palette.Muted, 11);
        unavailable.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(unavailable, "SaturationStatus");
        saturation.Children.Add(unavailable);
        modePane.Body.Children.Add(color);
        modePane.Body.Children.Add(whitepoint);
        modePane.Body.Children.Add(saturation);
        modePane.Body.Children.Add(savePanel);

        rules = new EmberAppRules(palette, command => Send(command),
            () => client.SendAsync(new { command = "appsCandidates" }, startIfMissing: false, cancellationToken: lifetime.Token));
        modePane.Body.Children.Add(rules);
        controls.Children.Add(modePane);

        settingsLink = NavigationButton("Settings", "OpenSettings");
        settingsLink.Click += (_, _) => OpenSettings();
        controls.Children.Add(settingsLink);

        root.Loaded += async (_, _) =>
        {
            await Refresh(true);
            if (popupVisible && !lifetime.IsCancellationRequested)
                poll.Start();
        };
        poll.Tick += async (_, _) => await Refresh();
        previewRenewal.Tick += (_, _) => QueuePreviewRenewal();
        writes.Tick += async (_, _) => await FlushWrites();
        Closed += (_, _) =>
        {
            poll.Stop();
            writes.Stop();
            previewRenewal.Stop();
            lifetime.Cancel();
            ShellPreferences.UnitsChanged -= OnUnitsChanged;
        };
        ShellPreferences.UnitsChanged += OnUnitsChanged;
        ApplyStatus();
    }

    private bool popupVisible;
    private int popupSession;

    internal FrameworkElement PopupContent => pagePager;

    internal event Action<double>? PagerHeightChanging;
    internal event Action? PagerHeightSettled;

    private bool CanStartPager => popupVisible && (scroll.ScrollableHeight <= 0.5 || modePane.IsSliding || pagePager.IsSliding);

    internal double MeasurePopupContent(double width)
    {
        var page = PopupContent;
        page.Measure(new global::Windows.Foundation.Size(width, double.PositiveInfinity));
        return page.DesiredSize.Height;
    }

    internal void SetPopupChrome(Thickness arrowMargin) => scroll.Margin = arrowMargin;

    internal void SetPopupVisible(bool visible)
    {
        popupVisible = visible;
        if (!visible)
        {
            color.CancelInteraction();
            whitepoint.CancelInteraction();
            saturation.CancelInteraction();
            popupSession++;
            EndAppRulePopupSession();
            modePane.Finish();
            pagePager.Finish();
            poll.Stop();
            HideSettings(restoreFocus: false);
            // In-flight saves still reference their old draft buffer.
            settingsDrafts = [];
            savingPreset = false;
            ShowPresets();
            SetPauseLengthsExpanded(false);
            ShowError(null);
            scroll.ChangeView(null, 0, null, disableAnimation: true);
            return;
        }

        BeginAppRulePopupSession();
        if (PopupContent.IsLoaded)
        {
            _ = Refresh(true);
            poll.Start();
        }
    }

    private bool Paused => Timestamp(status, "pausedUntil") > DateTimeOffset.Now;

    private void OnUnitsChanged()
    {
        if (DispatcherQueue.HasThreadAccess)
            ApplyStatus();
        else
            DispatcherQueue.TryEnqueue(ApplyStatus);
    }

    private async Task Refresh(bool initial = false)
    {
        if (lifetime.IsCancellationRequested || pending.Count != 0 || !connection.Wait(0))
            return;
        try
        {
            var reply = await client.SendAsync(new { command = "status" }, startIfMissing: initial, cancellationToken: lifetime.Token);
            var next = Get(reply, "status");
            if (Bool(reply, "ok") && next.ValueKind == JsonValueKind.Object)
            {
                if (Accept(next))
                    ApplyStatus();
            }
            else
                Disconnect(ErrorMessage(reply) ?? "The Redlight engine did not return its current settings.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Disconnect(initial ? $"Connecting to the Redlight engine failed. {ex.Message}" : "The Redlight engine is unavailable.");
        }
        finally { connection.Release(); }
    }

    private async Task<string?> SendSettingsCommand(object command, Func<bool>? clearSubmitted)
    {
        string? failure = null;
        int session = popupSession;
        return await Send(command, settingsError: message => failure = message, onSuccess: () =>
        {
            if (clearSubmitted?.Invoke() == true && session == popupSession)
                settings?.InvalidateDrafts();
        })
            ? null : failure ?? "Redlight could not apply this change.";
    }

    private async Task<bool> Send(object command, string? writing = null, Action<string>? settingsError = null,
        Action? onSuccess = null, bool readStatus = true)
    {
        var connectionFailed = false;
        int session = popupSession;
        void ReportFailure(string message)
        {
            if (settingsError is not null)
                settingsError(message);
            else if (popupVisible && session == popupSession)
                ShowError(message);
        }

        try
        {
            await connection.WaitAsync(lifetime.Token);
            try
            {
                var payload = command is AppRuleLevelCommand appRule ? appRule.Payload() : command;
                var reply = await client.SendAsync(payload, startIfMissing: false, cancellationToken: lifetime.Token);
                if (!Bool(reply, "ok"))
                {
                    ReportFailure(ErrorMessage(reply) ?? "Redlight could not complete the adjustment.");
                    return false;
                }
                onSuccess?.Invoke();
                if (!readStatus)
                    return true;
                var next = Get(reply, "status");
                if (next.ValueKind != JsonValueKind.Object)
                    next = Get(await client.SendAsync(new { command = "status" }, startIfMissing: false, cancellationToken: lifetime.Token), "status");
                if (next.ValueKind == JsonValueKind.Object)
                    Accept(next);
                if (session == popupSession)
                    ShowError(null);
                return true;
            }
            finally { connection.Release(); }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            connectionFailed = true;
            ReportFailure(ex.Message);
            return false;
        }
        finally
        {
            if (writing is not null)
                inFlight.Remove(writing);
            if (connectionFailed)
                Disconnect("The Redlight engine is unavailable.");
            else if (!lifetime.IsCancellationRequested)
                ApplyStatus();
        }
    }

    private bool Accept(JsonElement next)
    {
        if (lifetime.IsCancellationRequested)
            return false;
        var minute = DateTimeOffset.Now.ToUnixTimeSeconds() / 60;
        var paused = Paused;
        var capturedAppRule = CaptureAppRuleContext(next);
        if (!capturedAppRule && connected && JsonElement.DeepEquals(status, next) &&
            paused == ReferenceEquals(pause.Content, resumeContent) &&
            palette.HighContrast == EmberPalette.IsHighContrastEnabled() &&
            (!Bool(status, "adaptive") || minute == lastSolarMinute))
        {
            if (paused)
                UpdatePauseCountdown();
            return false;
        }
        status = next;
        connected = true;
        retry.Visibility = Visibility.Collapsed;
        lastSolarMinute = minute;
        return true;
    }

    private void Disconnect(string reason)
    {
        if (lifetime.IsCancellationRequested)
            return;
        connected = false;
        modePane.Finish();
        ApplyStatus();
        stateLine.Text = $"Engine disconnected. {reason}";
        stateLine.Visibility = Visibility.Visible;
        retry.Visibility = Visibility.Visible;
    }

    private void ShowError(string? message)
    {
        if (lifetime.IsCancellationRequested)
            return;
        error.Text = message ?? "";
        error.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyStatus()
    {
        if (modePane.IsCapturing)
            return;

        bool automaticMode = Bool(status, "adaptive");
        if (connected && paintedMode is bool previous && previous != automaticMode &&
            settings is null && !pagePager.IsCapturing && CanStartPager)
        {
            _ = modePane.Navigate(forward: !automaticMode, () =>
            {
                ApplyStatusCore();
                return paintedMode == automaticMode;
            }, () => popupVisible && settings is null, settingsLink, delta => PagerHeightChanging?.Invoke(delta));
            return;
        }

        ApplyStatusCore();
    }

    private void ApplyStatusCore()
    {
        updating = true;
        var on = Bool(status, "enabled") || Bool(status, "on");
        var inAuto = Bool(status, "adaptive");
        paintedMode = connected ? inAuto : null;
        var peeking = Bool(status, "peeking");
        var paused = Paused;
        var appTarget = AppRuleTarget();
        var editingRule = editingGlobalLevels ? null : appTarget;
        var shownWhitepoint = editingRule is null ? ReadLevel("whitepoint") : DisplayedAppRuleLevel(editingRule, "whitepoint");
        var shownColor = editingRule is not null ? DisplayedAppRuleLevel(editingRule, "color") :
            pending.TryGetValue("color", out var command) && command is LevelCommand value ? value.value : ReadLevel("color");
        var highContrast = EmberPalette.IsHighContrastEnabled();
        var dark = Text(status, "appearance") switch
        {
            "light" => false,
            "dark" => true,
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
        };
        var accentColor = currentLimitPreview is { Channel: "color", Value: { } limit } ? limit : shownColor;
        palette.Update(dark, on && !paused && !peeking ? accentColor : 100, highContrast);
        var root = (Grid)Content;
        root.RequestedTheme = highContrast ? ElementTheme.Default : dark ? ElementTheme.Dark : ElementTheme.Light;

        pause.IsEnabled = connected && (on || paused);
        pauseOptions.IsEnabled = connected && on && !paused;
        pauseOptions.Visibility = paused ? Visibility.Collapsed : Visibility.Visible;
        if (!pauseOptions.IsEnabled)
            SetPauseLengthsExpanded(false);
        pauseUntilSunrise.IsEnabled = Timestamp(status, "nextSunrise") > DateTimeOffset.Now;
        var sunriseHelp = pauseUntilSunrise.IsEnabled
            ? "Pause until sunrise" : "Sunrise is unavailable for the current location";
        AutomationProperties.SetHelpText(pauseUntilSunrise, sunriseHelp);
        ToolTipService.SetToolTip(pauseUntilSunrise, sunriseHelp);
        pause.Width = paused ? double.NaN : 24;
        pause.CornerRadius = paused ? new CornerRadius(13) : new CornerRadius(13, 0, 0, 13);
        pause.Padding = paused ? new Thickness(10, 0, 10, 0) : new Thickness(4, 0, 0, 0);
        var pauseContent = paused ? resumeContent : peeking ? peekGlyph : pauseGlyph;
        if (!ReferenceEquals(pause.Content, pauseContent))
        {
            pause.Content = pauseContent;
            AutomationProperties.SetName(pause, paused ? "Resume Redlight" : "Pause Redlight for 30 minutes");
            if (!paused)
            {
                resumeCountdown.Text = "";
                AutomationProperties.SetItemStatus(pause, peeking ? "Peeking" : "");
                ToolTipService.SetToolTip(pause, "Pause Redlight for 30 minutes");
            }
        }
        if (paused)
            UpdatePauseCountdown();
        appearance.IsEnabled = connected;
        sun.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;
        moon.Visibility = dark ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(appearance, dark ? "Switch to light appearance" : "Switch to dark appearance");
        master.Input.IsEnabled = connected;
        master.Input.IsChecked = on;
        master.Repaint();
        PaintMode(auto, inAuto);
        PaintMode(manualMode, !inAuto);
        automatic.Visibility = inAuto ? Visibility.Visible : Visibility.Collapsed;
        manual.Visibility = inAuto ? Visibility.Collapsed : Visibility.Visible;
        savePanel.Visibility = inAuto || editingRule is not null ? Visibility.Collapsed : Visibility.Visible;
        if (inAuto || editingRule is not null)
            savingPreset = false;
        PaintAppRuleLine(appTarget, inAuto);

        rules.Update(status, connected);
        var activeApp = Get(status, "activeApp");
        var pausedForApp = Get(Get(activeApp, "rule"), "pause").ValueKind == JsonValueKind.Object;
        var outputError = Text(status, "outputError");
        stateLine.Text = !connected ? "Connecting to the Redlight engine…" :
            !string.IsNullOrEmpty(outputError) ? outputError :
            peeking ? "Peeking at unfiltered colors" :
            pausedForApp ? $"Off for {Text(activeApp, "name")}" : "";
        stateLine.Visibility = string.IsNullOrEmpty(stateLine.Text) ? Visibility.Collapsed : Visibility.Visible;

        var capabilities = Get(status, "capabilities");
        ShowDisplays(capabilities);
        ShowPresets();
        arc.Update(status, connected);
        var solar = Get(status, "solarTimeline");
        var hasSolarPosition = solar.ValueKind == JsonValueKind.Array && solar.GetArrayLength() > 1;
        var needsLocation = Number(status, "latitude") is null && !hasSolarPosition;
        location.Visibility = connected && needsLocation ? Visibility.Visible : Visibility.Collapsed;

        var showBand = inAuto && editingRule?.Kind != "hold";
        var canWriteLevels = connected && !capturingAppRuleContext;
        color.SetAppRuleContext(editingRule?.Name, false);
        whitepoint.SetAppRuleContext(editingRule?.Name, false);
        color.SetValueFormatter(ShellPreferences.UseKelvin ? FormatColorTemperature : null);
        UpdateLevel(color, "color", shownColor, canWriteLevels, true, showBand, null, editingRule?.Kind);
        UpdateLevel(whitepoint, "whitepoint", shownWhitepoint, canWriteLevels, true, showBand, null, editingRule?.Kind);
        var desktopWideSaturation = Bool(capabilities, "desktopWideColorTransform") && !Bool(capabilities, "saturation");
        var canSaturate = canWriteLevels && (Bool(capabilities, "saturation") || desktopWideSaturation);
        var saturationOn = Bool(status, "saturationEnabled");
        saturation.SetAppRuleContext(editingRule?.Name, editingRule?.Saturation is not null);
        saturation.Toggle!.Input.IsEnabled = canSaturate && editingRule is null;
        saturation.Toggle.Input.IsChecked = saturationOn;
        saturation.Toggle.Repaint();
        var shownSaturation = editingRule is null ? Number(Get(status, "saturation"), "set") ?? 0 :
            DisplayedAppRuleLevel(editingRule, "saturation");
        UpdateLevel(saturation, "saturation", shownSaturation, canSaturate,
            canSaturate && (editingRule is null ? saturationOn : editingRule.Saturation is not null),
            false, null, editingRule?.Kind, editingRule?.Saturation is not null);
        unavailable.Text = desktopWideSaturation ? "Desktop-wide. All active displays must use the same settings." :
            !canSaturate ? "Unavailable with the current display output." : "";
        unavailable.Visibility = connected && unavailable.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        settings?.Update(connected ? status : default);
        updating = false;
    }

    private void UpdatePauseCountdown()
    {
        var remaining = Timestamp(status, "pausedUntil") - DateTimeOffset.Now;
        var minutes = Math.Max(1, (long)Math.Ceiling(remaining?.TotalMinutes ?? 0));
        var hours = minutes / 60;
        var remainder = minutes % 60;
        var countdown = hours == 0 ? $"{minutes} min" :
            remainder == 0 ? $"{hours} h" : $"{hours} h {remainder} m";
        if (resumeCountdown.Text == countdown)
            return;

        resumeCountdown.Text = countdown;
        static string Count(long count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")}";
        var duration = hours == 0 ? Count(minutes, "minute") : remainder == 0 ? Count(hours, "hour") :
            $"{Count(hours, "hour")} {Count(remainder, "minute")}";
        AutomationProperties.SetItemStatus(pause, $"Paused, {duration} left");
        ToolTipService.SetToolTip(pause, $"Resume Redlight ({countdown} left)");
    }

    private void UpdateLevel(EmberLevel level, string channel, double value, bool enabled, bool vivid,
        bool showLimits, string? formatted, string? ruleKind = null, bool resetAppSaturation = false)
    {
        var band = Get(Get(status, "limits"), channel);
        var min = Number(band, "min");
        var max = Number(band, "max");
        var autoDefaults = Get(status, $"{channel}AutoSettingsAreDefault");
        var autoChanged = autoDefaults.ValueKind == JsonValueKind.False ||
            autoDefaults.ValueKind == JsonValueKind.Undefined && (min != (channel == "whitepoint" ? 50 : 0) || max != 100);
        var changed = Get(status, $"{channel}IsDefault").ValueKind == JsonValueKind.False;
        var reset = channel != "saturation" && connected &&
            (autoChanged || changed && (showLimits || Text(status, "activePreset") is null));
        if (showLimits && editedLimits.TryGetValue(channel, out var local))
            (min, max) = local;
        var fixedShift = showLimits && ruleKind == "shift" && min.HasValue && min == max;
        level.Update(value, enabled && !fixedShift, vivid, ruleKind is null ? reset : resetAppSaturation,
            showLimits ? min : null, showLimits ? max : null, formatted,
            ruleKind is null ? PendingChannel(channel) : AnyAppRuleWrite(channel));
    }

    private string? FormatColorTemperature(double value)
    {
        var scale = Get(status, "kelvins");
        var index = (int)Math.Clamp(Math.Round(value), 0, 100);
        if (scale.ValueKind == JsonValueKind.Array && index < scale.GetArrayLength())
        {
            var entry = scale[index];
            if (entry.ValueKind == JsonValueKind.Number && entry.TryGetDouble(out var kelvin) && kelvin > 0)
                return $"{Math.Round(kelvin / 10, MidpointRounding.AwayFromZero) * 10:N0} K";
            return "< 500 K";
        }
        var reported = Number(Get(status, "colorKelvin"), "set");
        return value == ReadLevel("color") && reported is > 0 ? $"{Math.Round(reported.Value / 10, MidpointRounding.AwayFromZero) * 10:N0} K" : null;
    }

    private const string PreviewKey = "limit-preview";

    private void PreviewLimit(string channel, double? value)
    {
        if (value.HasValue && (!connected || !Bool(status, "adaptive")))
            return;
        if (!value.HasValue && currentLimitPreview?.Channel != channel)
            return;

        currentLimitPreview = value.HasValue ? new(channel, value) : null;
        // Put the clear after an already queued release so the displayed output
        // reaches the committed Auto band without a frame at the former limits.
        if (!value.HasValue)
            pending.Remove(PreviewKey);
        pending[PreviewKey] = new LimitPreviewCommand(channel, value);
        if (value.HasValue)
            previewRenewal.Start();
        else
            previewRenewal.Stop();
        writes.Start();

        if (channel == "color" && !palette.HighContrast)
        {
            var visible = (Bool(status, "enabled") || Bool(status, "on")) && !Paused && !Bool(status, "peeking");
            palette.Accent.Color = EmberPalette.Tint(visible ? value ?? ReadLevel("color") : 100);
            whitepoint.Repaint();
            saturation.Repaint();
        }
    }

    private void QueuePreviewRenewal()
    {
        if (currentLimitPreview is null || pending.ContainsKey(PreviewKey))
            return;
        pending[PreviewKey] = currentLimitPreview;
        writes.Start();
    }

    private bool PendingChannel(string channel) => pending.ContainsKey(channel) || inFlight.Contains(channel)
        || pending.ContainsKey($"limits-{channel}") || inFlight.Contains($"limits-{channel}");

    private double ReadLevel(string channel) => Number(Get(status, channel), "set") ?? 100;

    private void QueueLevel(string channel, double value)
    {
        if (updating || !connected)
            return;
        if (!RouteAppRuleLevel(channel, value))
        {
            pending[channel] = new LevelCommand(channel, value, true);
            if (channel == "saturation" && saturationPreviewActive) QueueSaturationPreview(value);
        }
        if (channel == "color")
        {
            if (!palette.HighContrast)
                palette.Accent.Color = EmberPalette.Tint(value);
            whitepoint.Repaint();
            saturation.Repaint();
        }
        writes.Start();
    }

    private void QueueLimit(string channel, bool upper, double value)
    {
        if (updating || !connected)
            return;
        if (!editedLimits.TryGetValue(channel, out var band))
        {
            var saved = Get(Get(status, "limits"), channel);
            band = (Number(saved, "min") ?? 0, Number(saved, "max") ?? 100);
        }
        band = upper ? (band.Low, value) : (value, band.High);
        editedLimits[channel] = band;
        pending[$"limits-{channel}"] = new { command = "limits", channel, min = band.Low, max = band.High };
        writes.Start();
    }

    private async void ResetChannel(string channel)
    {
        if (channel == "saturation")
        {
            if (!editingGlobalLevels && AppRuleTarget() is { } target && openedOverApp is { } foreground)
            {
                pending.Remove(AppRuleWriteKey(channel));
                await Send(new AppRuleLevelCommand(target.Id, foreground, channel, 100));
            }
            return;
        }

        pending.Remove(channel);
        pending.Remove($"limits-{channel}");
        editedLimits.Remove(channel);
        await Send(new { command = "reset", value = channel });
    }

    private async Task FlushWrites()
    {
        writes.Stop();
        if (inFlight.Count > 0)
        {
            writes.Start();
            return;
        }
        if (pending.Count == 0)
            return;
        var (key, command) = pending.First();
        pending.Remove(key);
        inFlight.Add(key);
        await Send(command, key, readStatus: command is not (LimitPreviewCommand or SaturationPreviewCommand));
        if (key.StartsWith("limits-", StringComparison.Ordinal) && !pending.ContainsKey(key))
            editedLimits.Remove(key[7..]);
        if (pending.Count > 0 && !lifetime.IsCancellationRequested)
            writes.Start();
    }

    private void ShowDisplays(JsonElement capabilities)
    {
        var list = Get(status, "displays");
        var canFilter = Bool(capabilities, "perDisplayFilter");
        var canInvert = Bool(capabilities, "perDisplayInvert");
        var reports = Get(status, "outputReports");
        var invertible = reports.ValueKind == JsonValueKind.Array
            ? reports.EnumerateArray().Select(report => (Key: Text(report, "key"), Supports: Bool(report, "supportsInvert")))
                .Where(report => report.Key is not null)
                .GroupBy(report => report.Key!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Any(report => report.Supports), StringComparer.Ordinal)
            : [];
        var signature = $"{connected}:{canFilter}:{canInvert}:{palette.IsDark}:{palette.HighContrast}:{Raw(list)}:{string.Join(",", invertible)}";
        if (signature == displaySignature)
            return;
        displaySignature = signature;
        displays.Children.Clear();
        if (!connected || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            var note = EmberControls.PopoverLabel(connected ? "No displays detected" : "Displays unavailable", palette.Muted);
            note.Height = 30;
            displays.Children.Add(note);
            return;
        }

        foreach (var item in list.EnumerateArray())
        {
            var key = Text(item, "key") ?? "";
            var name = Text(item, "name") ?? "Display";
            var number = Number(item, "number") ?? displays.Children.Count + 1;
            var enabled = Bool(item, "enabled");
            var row = Row(6, GridLength.Auto, GridLength.Auto, GridLength.Auto);
            row.Height = 30;
            var glyph = EmberControls.Symbol("\uE7F4", enabled ? palette.Text : palette.Tertiary, 14);
            EmberControls.Column(row, glyph, 0);

            // The first column is the monitor symbol; let the name take any remaining space.
            row.ColumnDefinitions[0].Width = new GridLength(17);
            row.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            var detail = EmberControls.Button(palette, "", $"DisplayDetails-{number:0}", $"Settings for {name}");
            detail.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            detail.Padding = new Thickness(0);
            detail.MinWidth = 0;
            detail.HorizontalAlignment = HorizontalAlignment.Stretch;
            detail.HorizontalContentAlignment = HorizontalAlignment.Left;
            var nameText = EmberControls.PopoverLabel(name, enabled ? palette.Text : palette.Tertiary);
            // A short fit adjustment preserves names that just miss the available width.
            nameText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var nameWidth = nameText.DesiredSize.Width;
            nameText.TextTrimming = TextTrimming.CharacterEllipsis;
            detail.SizeChanged += (_, args) =>
            {
                if (nameWidth > 0)
                    nameText.FontSize = 13 * Math.Clamp(args.NewSize.Width / nameWidth, 0.92, 1);
            };
            detail.Content = nameText;
            ToolTipService.SetToolTip(detail, name);
            detail.Click += (_, _) => OpenSettings(displayKey: key, returnFocus: detail);
            EmberControls.Column(row, detail, 1);

            var canInvertHere = canInvert && (!invertible.TryGetValue(key, out var supportsInvert) || supportsInvert);
            var invert = new ToggleButton { Content = "Invert", IsChecked = Bool(item, "inverted"), IsEnabled = canInvertHere };
            EmberControls.Style(invert, palette, $"DisplayInvert-{number:0}", $"Invert colors on {name}");
            invert.Background = invert.IsChecked == true ? palette.Accent : palette.Band;
            invert.Foreground = invert.IsChecked == true ? palette.AccentInk : palette.Muted;
            invert.FontSize = 11.5;
            invert.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
            invert.Padding = new Thickness(7, 0, 7, 0);
            invert.MinHeight = 0;
            invert.Height = 20;
            invert.CornerRadius = new CornerRadius(10);
            // Match the applying surface across the native toggle's checked states.
            foreach (var state in new[] { "", "PointerOver", "Pressed", "Disabled" })
            {
                invert.Resources[$"ToggleButtonBackgroundChecked{state}"] = palette.Accent;
                invert.Resources[$"ToggleButtonForegroundChecked{state}"] = palette.AccentInk;
                invert.Resources[$"ToggleButtonBackground{state}"] = palette.Band;
            }
            ToolTipService.SetToolTip(invert, canInvertHere ? $"Invert colors on {name}" : "Inversion is unavailable with the current display output");
            WireToggle(invert, value => new { command = "invert", selector = key, value },
                () => Bool(item, "inverted"));
            EmberControls.Column(row, invert, 2);

            var toggle = new EmberToggle(palette, $"DisplayEnabled-{number:0}", $"Enable Redlight on {name}");
            toggle.Input.IsChecked = enabled;
            toggle.Input.IsEnabled = canFilter;
            WireToggle(toggle.Input, value => new { command = "display", selector = key, value }, () => enabled);
            EmberControls.Column(row, toggle, 3);

            if (displays.Children.Count > 0)
            {
                row.BorderBrush = palette.Line;
                row.BorderThickness = new Thickness(0, 1, 0, 0);
                row.Padding = new Thickness(0, 0, 0, 1);
            }
            displays.Children.Add(row);
        }
    }

    private void ShowPresets()
    {
        var list = Get(status, "presets");
        var active = Text(status, "activePreset");
        var signature = $"{connected}:{savingPreset}:{palette.IsDark}:{palette.HighContrast}:{active}:{Raw(list)}";
        if (signature == presetSignature)
            return;
        presetSignature = signature;
        save.Content = savingPreset ? "Cancel" : "Save to a preset…";
        saveHint.Text = savingPreset ? "Pick a preset to overwrite" : "";
        saveHint.Visibility = savingPreset ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(save, savingPreset ? "Cancel saving a preset" : "Save to a preset");
        presets.Children.Clear();
        presets.ColumnDefinitions.Clear();
        save.IsEnabled = connected && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0;
        if (!save.IsEnabled)
            return;
        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            var id = Text(item, "id") ?? "";
            var name = Text(item, "name") ?? id;
            var level = Number(item, "color") ?? 100;
            var button = EmberControls.Button(palette, "", $"Preset-{id}",
                savingPreset ? $"Overwrite {name} preset" : id == active ? $"{name}, selected preset" : name);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(0);
            button.MinWidth = 0;
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var swatch = new Border
            {
                Height = 34, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(palette.Swatch(level)),
                BorderThickness = new Thickness(!palette.IsDark && level > 90 ? 1 : 0), BorderBrush = palette.Band,
            };
            if (id == active || savingPreset)
            {
                var sign = EmberControls.PopoverLabel(id == active ? "✓" : "↓", palette.AccentInk, 13, true);
                sign.HorizontalAlignment = HorizontalAlignment.Center;
                swatch.Child = sign;
            }
            var text = EmberControls.PopoverLabel(name, id == active ? palette.Text : palette.Muted, 10.5, id == active);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.Height = 13;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            button.Content = new StackPanel { Spacing = 5, Children = { swatch, text } };
            button.Click += async (_, _) =>
            {
                var overwriting = savingPreset;
                int session = popupSession;
                if (!await WritePendingInputs())
                    return;
                if (await Send(new { command = overwriting ? "savePreset" : "preset", value = id }) &&
                    session == popupSession)
                {
                    savingPreset = false;
                    ShowPresets();
                }
            };
            ToolTipService.SetToolTip(button, savingPreset ? $"Overwrite {name} preset" : name);
            presets.ColumnDefinitions.Add(new ColumnDefinition());
            EmberControls.Column(presets, button, index++);
        }
    }

    private ModeSegment ModeButton(string label, string id, bool automaticMode)
    {
        var value = EmberControls.PopoverLabel(label, palette.Text, 12.5);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetAccessibilityView(value, AccessibilityView.Raw);
        var tile = new Border
        {
            CornerRadius = new CornerRadius(9), Child = value,
            BorderBrush = palette.Text, IsHitTestVisible = false,
        };
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var button = new ToggleButton
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0.01,
        };
        EmberControls.Style(button, palette, id, label, transparent);
        button.GotFocus += (_, _) =>
        {
            if (button.FocusState == FocusState.Keyboard)
                tile.BorderThickness = new Thickness(2);
        };
        button.LostFocus += (_, _) => tile.BorderThickness = new Thickness(0);
        button.Checked += async (_, _) =>
        {
            if (!updating && connected && Bool(status, "adaptive") != automaticMode)
            {
                if (await WritePendingInputs())
                    await Send(new { command = "adaptive", value = automaticMode });
            }
        };
        button.Unchecked += (_, _) =>
        {
            if (!updating && connected && Bool(status, "adaptive") == automaticMode)
                ApplyStatus();
        };
        ToolTipService.SetToolTip(button, automaticMode ? "Adjust color and white point with the sun" : "Set color and white point manually");
        button.MinHeight = 0;
        var view = new Grid { Height = 24, Children = { tile, button } };
        return new ModeSegment(button, view, tile, value);
    }

    private void PaintMode(ModeSegment mode, bool selected)
    {
        mode.Button.IsEnabled = connected;
        mode.Button.IsChecked = selected;
        mode.Tile.Background = selected ? palette.Raised : null;
        mode.Tile.Opacity = connected ? 1 : 0.65;
        mode.Label.Foreground = selected ? palette.Text : palette.Muted;
        mode.Label.FontWeight = selected ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;
    }

    private void WireToggle(ToggleButton toggle, Func<bool, object> command, Func<bool>? fallback = null)
    {
        var restoring = false;
        async void Changed(object sender, RoutedEventArgs args)
        {
            if (updating || restoring || !connected || !toggle.IsEnabled)
                return;
            if (!await Send(command(toggle.IsChecked == true)) && fallback is not null)
            {
                restoring = true;
                toggle.IsChecked = fallback();
                restoring = false;
            }
        }
        toggle.Checked += Changed;
        toggle.Unchecked += Changed;
    }

    private async Task<bool> WritePendingInputs()
    {
        var batch = pending.ToArray();
        pending.Clear();
        foreach (var (key, command) in batch)
        {
            var applied = await Send(command, readStatus: command is not (LimitPreviewCommand or SaturationPreviewCommand));
            if (key.StartsWith("limits-", StringComparison.Ordinal) && !pending.ContainsKey(key))
                editedLimits.Remove(key[7..]);
            if (!applied)
                return false;
        }
        return true;
    }

    private void SetPauseLengthsExpanded(bool expanded)
    {
        pauseLengths.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        pauseChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
        AutomationProperties.SetItemStatus(pauseOptions, expanded ? "Expanded" : "Collapsed");
    }

    private Button PauseLengthButton(string title, string label, int minutes)
    {
        var button = EmberControls.Button(palette, title, $"PauseFor-{minutes}", label);
        button.Height = 22;
        button.MinHeight = 0;
        button.MinWidth = 0;
        button.FontSize = 11.5;
        button.Padding = new Thickness(8, 0, 8, 0);
        button.CornerRadius = new CornerRadius(11);
        ToolTipService.SetToolTip(button, label);
        button.Click += async (_, _) =>
        {
            int session = popupSession;
            if (await Send(new { command = "pauseFor", value = minutes == 0 ? "sunrise" : (object)minutes }) &&
                popupVisible && session == popupSession && settings is null && Paused)
                pause.Focus(FocusState.Programmatic);
        };
        return button;
    }

    public void OpenSettings() => OpenSettings(returnFocus: settingsLink);

    private void OpenSettings(string? displayKey = null, string? section = null, Control? returnFocus = null)
    {
        if (settings is not null || pagePager.IsCapturing)
            return;

        color.CancelInteraction();
        whitepoint.CancelInteraction();
        saturation.CancelInteraction();
        modePane.Finish();
        NavigateSettings(true, () => ShowSettings(displayKey, section, returnFocus));
    }

    private void ShowSettings(string? displayKey, string? section, Control? returnFocus)
    {
        controlsReturnFocus = returnFocus;
        ShowError(null);
        settings = new SettingsPage(palette, SendSettingsCommand, CloseSettings, () => Refresh(true), settingsDrafts,
            displayKey, AppWindow.Id, NavigateSettings, SettleSettingsCapture);
        if (section is not null)
            settings.ShowSection(section, direct: true);
        if (connected)
            settings.Update(status);
        controls.Visibility = Visibility.Collapsed;
        settings.Loaded += (sender, _) =>
        {
            if (sender is FrameworkElement element && FocusManager.FindFirstFocusableElement(element) is Control first)
                first.Focus(FocusState.Programmatic);
        };
        pagePager.Body.Children.Insert(1, settings);
        scroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void CloseSettings()
    {
        if (settings is null || pagePager.IsCapturing)
            return;

        NavigateSettings(false, () => HideSettings(restoreFocus: true));
    }

    private void HideSettings(bool restoreFocus)
    {
        if (settings is null)
            return;

        settings.CancelShortcutRecording();
        pagePager.Body.Children.Remove(settings);
        settings = null;
        controls.Visibility = Visibility.Visible;
        scroll.ChangeView(null, 0, null, disableAnimation: true);
        if (restoreFocus && controlsReturnFocus?.Focus(FocusState.Programmatic) != true)
            settingsLink.Focus(FocusState.Programmatic);
        controlsReturnFocus = null;
    }

    private void NavigateSettings(bool forward, Action change)
    {
        if (!CanStartPager)
        {
            pagePager.Finish();
            change();
            return;
        }

        _ = pagePager.Navigate(forward, () =>
        {
            change();
            return true;
        }, () => popupVisible, glideHeight: delta => PagerHeightChanging?.Invoke(delta));
    }

    private void SettleSettingsCapture()
    {
        if (pagePager.IsCapturing)
            pagePager.Finish();
    }

    private Button HeaderButton(string id, string label)
    {
        var button = EmberControls.Button(palette, "", id, label);
        button.Height = 26;
        button.MinHeight = 0;
        button.MinWidth = 0;
        button.Padding = new Thickness(0);
        button.CornerRadius = new CornerRadius(13);
        return button;
    }

    private UIElement CrescentMoon()
    {
        var silhouette = new PathFigure { StartPoint = new Point(4.8, 0.45), IsClosed = true };
        silhouette.Segments.Add(Curve(1.4, 1.35, 0.2, 3.8, 0.3, 6.65));
        silhouette.Segments.Add(Curve(0.4, 10.15, 3.3, 12.7, 6.7, 12.7));
        silhouette.Segments.Add(Curve(9.6, 12.7, 11.8, 11.0, 12.6, 8.4));
        silhouette.Segments.Add(Curve(12.75, 7.9, 12.4, 7.7, 12.0, 7.9));
        silhouette.Segments.Add(Curve(9.6, 9.05, 7.15, 8.5, 5.73, 6.92));
        silhouette.Segments.Add(Curve(4.0, 5.0, 4.1, 2.65, 5.22, 1.05));
        silhouette.Segments.Add(Curve(5.45, 0.65, 5.22, 0.38, 4.8, 0.45));
        var path = new Microsoft.UI.Xaml.Shapes.Path
        {
            Fill = palette.Text, IsHitTestVisible = false,
            Data = new PathGeometry { Figures = { silhouette } },
        };
        AutomationProperties.SetAccessibilityView(path, AccessibilityView.Raw);
        return path;
    }

    private static BezierSegment Curve(double firstX, double firstY, double secondX, double secondY, double endX, double endY) =>
        new() { Point1 = new Point(firstX, firstY), Point2 = new Point(secondX, secondY), Point3 = new Point(endX, endY) };

    private UIElement PauseGlyph()
    {
        var bars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1.5 };
        for (var i = 0; i < 2; i++)
        {
            bars.Children.Add(new Border
            {
                Background = palette.Text, Width = 2.6, Height = 9,
                CornerRadius = new CornerRadius(0.7),
            });
        }
        AutomationProperties.SetAccessibilityView(bars, AccessibilityView.Raw);
        return bars;
    }

    private Button NavigationButton(string label, string id)
    {
        var button = EmberControls.Button(palette, "", id, label);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(12, 0, 12, 0);
        button.MinHeight = 34;
        button.CornerRadius = new CornerRadius(12);
        var row = Row(4, GridLength.Auto);
        EmberControls.Column(row, EmberControls.PopoverLabel(label, palette.Text), 0);
        EmberControls.Column(row, EmberControls.Symbol("\uE76C", palette.Muted, 10), 1);
        button.Content = row;
        return button;
    }

    private static Grid Row(double gap, params GridLength[] columns)
    {
        var row = new Grid { ColumnSpacing = gap };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var width in columns)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        return row;
    }

    internal static JsonElement Get(JsonElement from, string property) =>
        from.ValueKind == JsonValueKind.Object && from.TryGetProperty(property, out var value) ? value : default;
    internal static bool Bool(JsonElement from, string property) => Get(from, property).ValueKind == JsonValueKind.True;
    internal static string? Text(JsonElement from, string property) =>
        Get(from, property) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    internal static double? Number(JsonElement from, string property) =>
        Get(from, property) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var value) && double.IsFinite(value)
            ? value : null;
    private static string Raw(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? "" : value.GetRawText();
    internal static DateTimeOffset? Timestamp(JsonElement from, string property) =>
        DateTimeOffset.TryParse(Text(from, property), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value : null;
    private static string? ErrorMessage(JsonElement reply) => Text(Get(reply, "error"), "message") ?? Text(reply, "error");

    private sealed record ModeSegment(ToggleButton Button, Grid View, Border Tile, TextBlock Label);
    private sealed record LimitPreviewCommand(string Channel, double? Value)
    {
        public string Command => "limitPreview";
    }

    private sealed record LevelCommand(string command, double value, bool slider);
}
