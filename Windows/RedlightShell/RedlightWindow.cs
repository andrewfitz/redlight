using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;
using Microsoft.UI.Xaml.Shapes;
using VirtualKey = global::Windows.System.VirtualKey;
using Point = global::Windows.Foundation.Point;
using Size = global::Windows.Foundation.Size;
using Redlight.Client;

namespace RedlightShell;

internal sealed partial class RedlightWindow : Window
{
    private readonly RedlightClient client;
    private readonly OpeningStatus firstStatus = new();
    private readonly EmberPalette palette = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim connection = new(1);
    private readonly SemaphoreSlim inputDrain = new(1);
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer previewRenewal = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer writes = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly OrderedDictionary<string, object> pending = [];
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
    private readonly Grid stateRow;
    private readonly FontIcon appPauseGlyph;
    private readonly TextBlock stateLine;
    private readonly TextBlock levelOutputStatus;
    private readonly TextBlock error;
    private readonly StackPanel location;
    private readonly StackPanel footer = new() { Spacing = 12 };
    private readonly Border loginNotice;
    private readonly Border updateNotice;
    private readonly EmberAppRules rules;
    private readonly Button settingsLink;
    private readonly Button pause;
    private readonly PausePill pausePill;
    private readonly EmberDisclosureButton pauseOptions;
    private readonly FontIcon pauseChevron;
    private readonly Grid pauseLengths;
    private readonly Button pauseUntilSunrise;
    private readonly Border pauseSunriseHost;
    private readonly Button retry;
    private readonly Button appearance;
    private readonly UIElement moon;
    private readonly FontIcon sun;
    private readonly Button save;
    private readonly StackPanel savePanel;
    private readonly TextBlock saveHint;
    private readonly Border modeSelection = new() { CornerRadius = new CornerRadius(9), IsHitTestVisible = false };
    private readonly TranslateTransform modeSelectionOffset = new();
    private Storyboard? modeSelectionMotion;
    private readonly ModeSegment auto;
    private readonly ModeSegment manualMode;
    private readonly EmberToggle master;
    private readonly EmberLevel color;
    private readonly EmberLevel whitepoint;
    private readonly EmberLevel saturation;
    private SolarArc? arc;
    private readonly Dictionary<string, (double Low, double High)> editedLimits = [];
    private SettingsPage? settings;
    private Control? controlsReturnFocus;
    private JsonElement status;
    private bool connected;
    private string? connectionFailure;
    private bool suppressNextModeSlide;
    private bool refreshAfterInput;
    private bool closeAfterHostExit;
    private bool updating;
    private bool savingPreset;
    private LimitPreviewCommand? currentLimitPreview;
    private bool? paintedMode;
    private long lastSolarMinute;
    private string displaySignature = "";
    private string presetSignature = "";

    public RedlightWindow(RedlightClient client)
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
        header.MinHeight = 26;
        EmberControls.Column(header, title, 0);

        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        pause = HeaderButton("Pause", "Pause Redlight for 30 minutes");
        pause.Background = clear;
        pause.Click += async (_, _) => await Send(new { command = "pause", value = !Paused });
        pauseOptions = new EmberDisclosureButton(expand => SetPauseLengthsExpanded(expand));
        EmberControls.Style(pauseOptions, palette, "PauseOptions", "Pause lengths", clear);
        pauseOptions.Height = 26;
        pauseOptions.MinHeight = 0;
        pauseOptions.MinWidth = 24;
        pauseOptions.Padding = new Thickness(0);
        pauseOptions.Background = clear;
        pauseOptions.Width = 24;
        pauseOptions.CornerRadius = new CornerRadius(0, 13, 13, 0);
        pauseChevron = EmberControls.Symbol("\uE70D", palette.Tertiary, 10);
        pauseOptions.Content = pauseChevron;
        AutomationProperties.SetHelpText(pauseOptions, "Pause for another length");
        ToolTipService.SetToolTip(pauseOptions, "Pause for another length");
        pausePill = new PausePill(palette, pause, pauseOptions, PauseGlyph());
        EmberControls.Column(header, pausePill, 1);

        appearance = HeaderButton("Appearance", "Switch Windows to light mode");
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
        stateRow = Row(5, new GridLength(1, GridUnitType.Star));
        stateRow.ColumnDefinitions[0].Width = GridLength.Auto;
        appPauseGlyph = EmberControls.Symbol("\uF736", palette.Warning, 10);
        EmberControls.Column(stateRow, appPauseGlyph, 0);
        EmberControls.Column(stateRow, stateLine, 1);
        controls.Children.Add(stateRow);
        var pauseLabel = EmberControls.PopoverLabel("Pause for", palette.Tertiary, 11.5);
        pauseLabel.VerticalAlignment = VerticalAlignment.Center;
        pauseUntilSunrise = PauseLengthButton("Until sunrise", "Pause until sunrise", 0);
        pauseSunriseHost = new Border
        {
            Background = clear,
            Child = pauseUntilSunrise,
            Margin = new Thickness(0, 0, 5, 0),
        };
        pauseLengths = new Grid { RowSpacing = 4, ColumnSpacing = 5 };
        for (int column = 0; column < 3; column++)
            pauseLengths.ColumnDefinitions.Add(new ColumnDefinition());
        pauseLengths.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        pauseLengths.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        pauseLengths.Children.Add(pauseLabel);
        EmberControls.Column(pauseLengths, PauseLengthButton("30 m", "Pause for 30 minutes", 30), 1);
        EmberControls.Column(pauseLengths, PauseLengthButton("1 h", "Pause for 1 hour", 60), 2);
        var twoHours = PauseLengthButton("2 h", "Pause for 2 hours", 120);
        Grid.SetRow(twoHours, 1);
        pauseLengths.Children.Add(twoHours);
        Grid.SetRow(pauseSunriseHost, 1);
        Grid.SetColumnSpan(pauseSunriseHost, 2);
        EmberControls.Column(pauseLengths, pauseSunriseHost, 1);
        pauseOptions.Click += (_, _) => SetPauseLengthsExpanded(pauseLengths.Visibility != Visibility.Visible);
        SetPauseLengthsExpanded(false);
        controls.Children.Add(pauseLengths);
        retry = EmberControls.Button(palette, "Reconnect", "Reconnect");
        retry.Visibility = Visibility.Collapsed;
        retry.Click += async (_, _) => await Reconnect();
        controls.Children.Add(retry);
        controls.Children.Add(new Border
        {
            Background = palette.Surface, CornerRadius = new CornerRadius(12),
            BorderBrush = palette.ControlOutline, BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 1, 11, 1), Child = displays,
        });

        var mode = new Grid { Padding = new Thickness(2) };
        AutomationProperties.SetName(mode, "Mode");
        mode.ColumnDefinitions.Add(new ColumnDefinition());
        mode.ColumnDefinitions.Add(new ColumnDefinition());
        modeSelection.RenderTransform = modeSelectionOffset;
        AutomationProperties.SetAccessibilityView(modeSelection, AccessibilityView.Raw);
        EmberControls.Column(mode, modeSelection, 0);
        auto = ModeButton("Auto", "ModeAuto", true);
        manualMode = ModeButton("Manual", "ModeManual", false);
        EmberControls.Column(mode, auto.View, 0);
        EmberControls.Column(mode, manualMode.View, 1);
        controls.Children.Add(new Border
        {
            Background = palette.Trough, CornerRadius = new CornerRadius(10), Child = mode,
        });

        location = BuildLocationNotice();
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
        save.MinHeight = 24;
        save.Click += (_, _) =>
        {
            savingPreset = !savingPreset;
            ShowPresets();
        };
        save.HorizontalAlignment = HorizontalAlignment.Left;
        saveHint = EmberControls.PopoverLabel("", palette.Tertiary, 12);
        saveHint.Visibility = Visibility.Collapsed;
        saveHint.TextWrapping = TextWrapping.Wrap;
        var saveRow = Row(8);
        saveRow.ColumnDefinitions[0].Width = GridLength.Auto;
        saveRow.ColumnDefinitions.Add(new ColumnDefinition());
        EmberControls.Column(saveRow, save, 0);
        EmberControls.Column(saveRow, saveHint, 1);
        var presetCaption = EmberControls.PopoverLabel("Presets are also the stops Auto moves through.", palette.Tertiary, 11);
        presetCaption.TextWrapping = TextWrapping.Wrap;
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
        levelOutputStatus = EmberControls.PopoverLabel("", palette.Muted, 11);
        levelOutputStatus.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(levelOutputStatus, "SaturationStatus");
        AutomationProperties.SetLiveSetting(levelOutputStatus, AutomationLiveSetting.Polite);
        saturation.Children.Add(levelOutputStatus);
        modePane.Body.Children.Add(color);
        modePane.Body.Children.Add(whitepoint);
        modePane.Body.Children.Add(saturation);
        modePane.Body.Children.Add(savePanel);

        rules = new EmberAppRules(palette, command => Send(command),
            () => client.SendAsync(new { command = "appsCandidates" }, startIfMissing: false, cancellationToken: lifetime.Token));
        controls.Children.Add(modePane);
        footer.Children.Add(rules);
        (settingsLink, loginNotice, updateNotice) = BuildSettingsLink();
        settingsLink.Click += (_, _) => OpenSettings();
        footer.Children.Add(settingsLink);
        controls.Children.Add(footer);

        root.Loaded += async (_, _) => await RefreshOnOpen();
        poll.Tick += async (_, _) => await Refresh();
        previewRenewal.Tick += (_, _) => QueuePreviewRenewal();
        writes.Tick += async (_, _) => await FlushWrites();
        Closed += (_, _) =>
        {
            poll.Stop();
            pausePill.SetActive(false);
            writes.Stop();
            previewRenewal.Stop();
            lifetime.Cancel();
            SettingsPage.UpdateAvailabilityChanged -= UpdateSettingsNotice;
            ShellPreferences.UnitsChanged -= OnUnitsChanged;
        };
        SettingsPage.UpdateAvailabilityChanged += UpdateSettingsNotice;
        ShellPreferences.UnitsChanged += OnUnitsChanged;
        ApplyStatus();
    }

    private bool popupVisible;
    private int popupSession;
    private int openingSession = -1;
    private CancellationTokenSource? openingRead;

    internal FrameworkElement PopupContent => pagePager;

    internal event Action<double>? PagerHeightChanging;
    internal event Action? PagerHeightSettled;
    internal event Action? ExitRequested;
    internal event Action<int>? HostIdentified;

    internal void CloseShell() => ExitRequested?.Invoke();

    internal void HostExited()
    {
        openingRead?.Cancel();
        closeAfterHostExit = true;
        if (popupVisible)
            Disconnect("The Redlight engine has stopped.");
        else
            CloseShell();
    }

    private bool CanStartPager => popupVisible && (scroll.ScrollableHeight <= 0.5 || modePane.IsSliding || pagePager.IsSliding);

    internal double MeasurePopupContent(double width)
    {
        var page = PopupContent;
        page.Measure(new global::Windows.Foundation.Size(width, double.PositiveInfinity));
        return page.DesiredSize.Height;
    }

    internal Func<IDisposable>? BeginExternalDialog { get; set; }

    internal void SetPopupVisible(bool visible)
    {
        popupVisible = visible;
        pausePill.SetActive(visible && settings is null);
        if (!visible)
        {
            color.CancelInteraction();
            whitepoint.CancelInteraction();
            saturation.CancelInteraction();
            popupSession++;
            openingRead?.Cancel();
            EndAppRulePopupSession();
            modeSelectionMotion?.Stop();
            modeSelectionMotion = null;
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
            if (closeAfterHostExit)
                DispatcherQueue.TryEnqueue(() => { if (!popupVisible && closeAfterHostExit) CloseShell(); });
            return;
        }

        suppressNextModeSlide = true;
        BeginAppRulePopupSession();
        if (PopupContent.IsLoaded)
            _ = RefreshOnOpen();
    }

    private async Task RefreshOnOpen()
    {
        if (!popupVisible || closeAfterHostExit || lifetime.IsCancellationRequested || openingSession == popupSession)
            return;
        openingSession = popupSession;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        openingRead = read;
        try { await Refresh(initial: true, opening: read.Token); }
        finally { if (ReferenceEquals(openingRead, read)) openingRead = null; }
    }

    private Task Reconnect() => openingRead is null ? Refresh(initial: true) : Task.CompletedTask;

    private bool Paused => Timestamp(status, "pausedUntil") > DateTimeOffset.Now;

    private void OnUnitsChanged()
    {
        if (DispatcherQueue.HasThreadAccess)
            ApplyStatus();
        else
            DispatcherQueue.TryEnqueue(ApplyStatus);
    }

    private async Task Refresh(bool initial = false, bool waitForConnection = false, CancellationToken? opening = null)
    {
        var token = opening ?? lifetime.Token;
        if (token.IsCancellationRequested)
            return;
        if (!initial)
        {
            if (!connected || pending.Count != 0 || sliderGestureChannel is not null)
                return;
            if (!waitForConnection && !connection.Wait(0))
                return;
        }
        int session = popupSession;
        if (initial || waitForConnection)
        {
            try { await connection.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        }
        bool receivedStatus = false;
        try
        {
            if (session != popupSession)
                return;
            if (waitForConnection && (pending.Count != 0 || inFlight.Count != 0 || sliderGestureChannel is not null))
            {
                refreshAfterInput = true;
                return;
            }
            JsonElement reply;
            if (opening.HasValue && status.ValueKind == JsonValueKind.Undefined)
            {
                reply = await firstStatus.ReadAsync(client.ReadOpeningStatusAsync, timeout =>
                {
                    RedlightApp.LogFailure(timeout);
                    var changed = EmberControls.SetLiveText(stateLine, "Waiting for the Redlight engine to respond…");
                    stateRow.Visibility = Visibility.Visible;
                    EmberControls.RaiseLiveRegion(stateLine, changed);
                }, token);
            }
            else if (initial)
                reply = await client.ReadOpeningStatusAsync(startIfMissing: true, token);
            else
                reply = await client.SendAsync(new { command = "status" }, startIfMissing: initial, cancellationToken: token);
            if (session != popupSession || token.IsCancellationRequested)
                return;
            var next = Get(reply, "status");
            if (Bool(reply, "ok") && next.ValueKind == JsonValueKind.Object)
            {
                receivedStatus = true;
                if (Accept(next) || waitForConnection)
                    ApplyStatus();
            }
            else
            {
                var reason = ErrorMessage(reply);
                Disconnect(string.IsNullOrWhiteSpace(reason) ? "The Redlight engine did not return its current settings." : reason,
                    replaceReason: initial);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var phase = receivedStatus ? "Applying the engine's status to the popup failed." : "Reading the engine's status failed.";
            RedlightApp.LogFailure(new InvalidOperationException(phase, ex));
            if (session == popupSession && !token.IsCancellationRequested)
                Disconnect(string.IsNullOrWhiteSpace(ex.Message) ? $"{phase} See shell-error.log for details." : ex.Message,
                    replaceReason: initial);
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
        string? transportFailure = null;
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
                {
                    if (session == popupSession && command is (LevelCommand or AppRuleLevelCommand) && error.Visibility == Visibility.Visible)
                        ShowError(null);
                    return true;
                }
                var next = Get(reply, "status");
                if (next.ValueKind != JsonValueKind.Object)
                    next = Get(await client.SendAsync(new { command = "status" }, startIfMissing: false, cancellationToken: lifetime.Token), "status");
                if (next.ValueKind == JsonValueKind.Object && session == popupSession)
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
            transportFailure = ex.Message;
            ReportFailure(ex.Message);
            return false;
        }
        finally
        {
            if (writing is not null)
            {
                inFlight.Remove(writing);
                if (writing.StartsWith("limits-", StringComparison.Ordinal) && !pending.ContainsKey(writing))
                    editedLimits.Remove(writing[7..]);
            }
            if (transportFailure is not null && session == popupSession)
                Disconnect(transportFailure);
            else if (readStatus && session == popupSession && !lifetime.IsCancellationRequested)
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
        if (Get(next, "hostProcessId") is { ValueKind: JsonValueKind.Number } hostPid &&
            hostPid.TryGetInt32(out int pid) && pid > 0)
            HostIdentified?.Invoke(pid);
        if (popupVisible && !poll.IsEnabled)
            poll.Start();
        if (!capturedAppRule && connected && JsonElement.DeepEquals(status, next) &&
            paused == pausePill.Paused &&
            palette.HighContrast == EmberPalette.IsHighContrastEnabled() &&
            (!Bool(status, "adaptive") || minute == lastSolarMinute))
            return false;
        status = next;
        connected = true;
        closeAfterHostExit = false;
        connectionFailure = null;
        retry.Visibility = Visibility.Collapsed;
        lastSolarMinute = minute;
        return true;
    }

    private void Disconnect(string reason, bool replaceReason = false)
    {
        if (lifetime.IsCancellationRequested)
            return;
        connected = false;
        if (replaceReason || connectionFailure is null)
            connectionFailure = reason;
        poll.Stop();
        modePane.Finish();
        ApplyStatus();
        retry.Visibility = Visibility.Visible;
    }

    private void ShowError(string? message)
    {
        if (lifetime.IsCancellationRequested)
            return;
        var changed = EmberControls.SetLiveText(error, message ?? "");
        error.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        EmberControls.RaiseLiveRegion(error, changed && error.Visibility == Visibility.Visible);
    }

    private void ApplyStatus()
    {
        if (modePane.IsCapturing)
            return;

        bool automaticMode = Bool(status, "adaptive");
        bool slideMode = connected && !suppressNextModeSlide;
        if (connected && !capturingAppRuleContext)
            suppressNextModeSlide = false;
        if (slideMode && paintedMode is bool previous && previous != automaticMode &&
            settings is null && !pagePager.IsCapturing && CanStartPager)
        {
            _ = modePane.Navigate(forward: !automaticMode, () =>
            {
                ApplyStatusCore(slideMode);
                return paintedMode == automaticMode;
            }, () => popupVisible && settings is null, footer, delta => PagerHeightChanging?.Invoke(delta));
            return;
        }

        ApplyStatusCore(slideMode);
    }

    private void ApplyStatusCore(bool slideMode)
    {
        updating = true;
        try { PaintStatus(slideMode); }
        finally { updating = false; }
    }

    private void PaintStatus(bool slideMode)
    {
        var on = Bool(status, "enabled") || Bool(status, "on");
        var inAuto = Bool(status, "adaptive");
        var previousMode = paintedMode;
        paintedMode = connected ? inAuto : null;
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
        var localColor = color.DraggingValue || (editingRule is null ? PendingChannel("color") : AnyAppRuleWrite("color"));
        var accentColor = currentLimitPreview is { Channel: "color", Value: { } limit } ? limit :
            localColor ? color.Value : TargetColor();
        palette.Update(dark, accentColor, highContrast);
        var root = (Grid)Content;
        root.RequestedTheme = highContrast ? ElementTheme.Default : dark ? ElementTheme.Dark : ElementTheme.Light;

        bool focusPause = paused && !pausePill.Paused && PauseChoiceHasFocus();
        pause.IsEnabled = connected && (on || paused);
        pauseOptions.IsEnabled = connected && on && !paused;
        if (!pauseOptions.IsEnabled && pauseLengths.Visibility == Visibility.Visible)
            SetPauseLengthsExpanded(false);
        pausePill.Update(paused ? Timestamp(status, "pausedUntil") : null);
        if (focusPause && popupVisible && settings is null)
            pause.Focus(FocusState.Programmatic);
        appearance.IsEnabled = connected;
        sun.Visibility = dark ? Visibility.Collapsed : Visibility.Visible;
        moon.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;
        var appearanceAction = dark ? "Switch Windows to light mode" : "Switch Windows to dark mode";
        AutomationProperties.SetName(appearance, appearanceAction);
        AutomationProperties.SetItemStatus(appearance, dark ? "Dark" : "Light");
        ToolTipService.SetToolTip(appearance, appearanceAction);
        master.Input.IsEnabled = connected;
        master.Input.IsChecked = on;
        master.Repaint();
        PaintMode(auto, inAuto);
        PaintMode(manualMode, !inAuto);
        PaintModeSelection(inAuto, previousMode, slideMode);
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
        var pausedApp = connected && on && !paused && pausedForApp && string.IsNullOrEmpty(outputError)
            ? Text(activeApp, "name") : null;
        var stateChanged = EmberControls.SetLiveText(stateLine,
            !connected ? (connectionFailure is null ? "Connecting to the Redlight engine…" : $"Engine disconnected. {connectionFailure}") :
            !string.IsNullOrEmpty(outputError) ? outputError : pausedApp is not null ? $"Off for {pausedApp}" : "");
        stateRow.Visibility = string.IsNullOrEmpty(stateLine.Text) ? Visibility.Collapsed : Visibility.Visible;
        appPauseGlyph.Visibility = pausedApp is null ? Visibility.Collapsed : Visibility.Visible;
        if (pausedApp is not null)
        {
            AutomationProperties.SetName(stateLine, $"Paused while {pausedApp} is in front");
            ToolTipService.SetToolTip(stateRow, $"Redlight pauses while {pausedApp} is in front");
        }
        else
        {
            stateLine.ClearValue(AutomationProperties.NameProperty);
            stateRow.ClearValue(ToolTipService.ToolTipProperty);
        }

        EmberControls.RaiseLiveRegion(stateLine, stateChanged && stateRow.Visibility == Visibility.Visible);

        var capabilities = Get(status, "capabilities");
        ShowDisplays(capabilities);
        ShowPresets();
        if (inAuto && arc is null)
        {
            arc = new SolarArc(palette);
            automatic.Children.Add(arc);
        }
        if (inAuto)
            arc?.Update(status, connected);
        var solar = Get(status, "solarTimeline");
        var hasSolarPosition = solar.ValueKind == JsonValueKind.Array && solar.GetArrayLength() > 1;
        var needsLocation = inAuto && Number(status, "latitude") is null &&
            Number(Get(status, "effectiveLocation"), "latitude") is null && !hasSolarPosition;
        location.Visibility = connected && needsLocation ? Visibility.Visible : Visibility.Collapsed;

        var showBand = inAuto && editingRule?.Kind != "hold";
        var canWriteLevels = connected;
        var output = GetLevelOutput();
        bool desktopWideSaturation = Bool(capabilities, "desktopWideColorTransform") && !Bool(capabilities, "saturation");
        bool canSaturate = canWriteLevels && (output.Saturation.Supported || desktopWideSaturation);
        color.SetAppRuleContext(editingRule?.Name, false);
        whitepoint.SetAppRuleContext(editingRule?.Name, false);
        color.SetValueFormatter(ShellPreferences.UseKelvin ? FormatColorTemperature : null);
        UpdateLevel(color, "color", shownColor, canWriteLevels && output.Color.Supported, true, showBand, null, editingRule?.Kind);
        UpdateLevel(whitepoint, "whitepoint", shownWhitepoint, canWriteLevels && output.Whitepoint.Supported, true, showBand, null, editingRule?.Kind);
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
        if (!canSaturate)
            EndSaturationPreview();
        var outputChanged = EmberControls.SetLiveText(levelOutputStatus, output.Describe(desktopWideSaturation));
        levelOutputStatus.Visibility = connected && levelOutputStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmberControls.RaiseLiveRegion(levelOutputStatus, outputChanged && levelOutputStatus.Visibility == Visibility.Visible);

        UpdateSettingsNotice();
        settings?.Update(connected ? status : default);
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
            ruleKind is null ? PendingChannel(channel) : AnyAppRuleWrite(channel),
            showLimits && ruleKind == "shift" ? ReadLevel(channel) : null);
    }

    private string? FormatColorTemperature(double value)
    {
        var scale = Get(status, "kelvins");
        var index = (int)Math.Clamp(Math.Round(value), 0, 100);
        if (scale.ValueKind == JsonValueKind.Array && index < scale.GetArrayLength())
        {
            var entry = scale[index];
            if (entry.ValueKind == JsonValueKind.Number && entry.TryGetDouble(out var kelvin) && kelvin > 0)
                return $"≈{Math.Round(kelvin / 10, MidpointRounding.AwayFromZero) * 10:N0} K";
            return null;
        }
        var reported = Number(Get(status, "colorKelvin"), "set");
        return value == ReadLevel("color") && reported is > 0 ? $"≈{Math.Round(reported.Value / 10, MidpointRounding.AwayFromZero) * 10:N0} K" : null;
    }

    private const string PreviewKey = "limit-preview";

    private void PreviewLimit(string channel, double? value)
    {
        if (value.HasValue && (!connected || capturingAppRuleContext || !Bool(status, "adaptive")))
            return;
        if (!value.HasValue && currentLimitPreview?.Channel != channel)
            return;

        currentLimitPreview = value.HasValue ? new(channel, value) : null;
        // Put the clear after an already queued release so the displayed output
        // reaches the committed Auto band without a frame at the former limits.
        pending.SetPreview(PreviewKey, new LimitPreviewCommand(channel, value), clearing: !value.HasValue);
        if (value.HasValue)
            previewRenewal.Start();
        else
            previewRenewal.Stop();
        ScheduleInputWrite();

        if (channel == "color" && !palette.HighContrast)
        {
            if (palette.SetAccent(value ?? TargetColor()))
            {
                whitepoint.RepaintTint();
                saturation.RepaintTint();
            }
        }
    }

    private void QueuePreviewRenewal()
    {
        if (currentLimitPreview is null || pending.ContainsKey(PreviewKey))
            return;
        pending[PreviewKey] = currentLimitPreview;
        ScheduleInputWrite();
    }

    private bool PendingChannel(string channel) => pending.ContainsKey(channel) || inFlight.Contains(channel)
        || pending.ContainsKey($"limits-{channel}") || inFlight.Contains($"limits-{channel}");

    private double TargetColor() => Number(Get(status, "color"), "target") ?? ReadLevel("color");

    private double ReadLevel(string channel) => Number(Get(status, channel), "set") ?? 100;

    private void QueueLevel(string channel, double value)
    {
        if (updating || !connected)
            return;
        if (!RouteAppRuleLevel(channel, value))
        {
            pending[channel] = new LevelCommand(channel, value, true);
            // A normal saturation write updates the active preview in the host too.
            // Keep an unsent initial/renewal request current without sending a second IPC per move.
            if (channel == "saturation" && saturationPreviewActive && pending.ContainsKey(SaturationPreviewKey))
                pending[SaturationPreviewKey] = new SaturationPreviewCommand(value);
        }
        if (channel == "color" && !palette.HighContrast)
        {
            if (palette.SetAccent(value))
            {
                whitepoint.RepaintTint();
                saturation.RepaintTint();
            }
        }
        ScheduleInputWrite();
    }

    private void QueueLimit(string channel, bool upper, double value)
    {
        if (updating || !connected || capturingAppRuleContext)
            return;
        if (!editedLimits.TryGetValue(channel, out var band))
        {
            var saved = Get(Get(status, "limits"), channel);
            band = (Number(saved, "min") ?? 0, Number(saved, "max") ?? 100);
        }
        band = upper ? (band.Low, value) : (value, band.High);
        editedLimits[channel] = band;
        var key = $"limits-{channel}";
        bool? editedEnd = upper;
        if (pending.TryGetValue(key, out var queued) && queued is LimitCommand previous && previous.Upper != upper)
            editedEnd = null;
        pending[key] = new LimitCommand(channel, band.Low, band.High, editedEnd);
        ScheduleInputWrite();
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

    private void ScheduleInputWrite()
    {
        // Coalesce input until the next frame. An outstanding IPC schedules its
        // successor on completion, so dragging through a slow host never builds a backlog.
        if (!writes.IsEnabled && inFlight.Count == 0 && !lifetime.IsCancellationRequested)
            writes.Start();
    }

    private async Task FlushWrites()
    {
        writes.Stop();
        if (pending.Count == 0 || !inputDrain.Wait(0))
            return;
        try { await WriteFirstInput(deferDragStatus: true); }
        finally
        {
            inputDrain.Release();
            if (pending.Count > 0)
                ScheduleInputWrite();
            else
                ReconcileInputStatus();
        }
    }

    private async Task<bool> WriteFirstInput(bool deferDragStatus)
    {
        var (key, command) = pending.GetAt(0);
        pending.RemoveAt(0);
        inFlight.Add(key);
        bool readStatus = command is not (LimitPreviewCommand or SaturationPreviewCommand);
        if (deferDragStatus && sliderGestureChannel is { } dragging &&
            (key == dragging || key == AppRuleWriteKey(dragging)))
        {
            readStatus = false;
            refreshAfterInput = true;
            command = command switch
            {
                LevelCommand level => level with { includeStatus = false },
                AppRuleLevelCommand rule => rule with { IncludeStatus = false },
                _ => command,
            };
        }
        return await Send(command, key, readStatus: readStatus);
    }

    private bool ReconcileInputStatus()
    {
        if (!popupVisible || !refreshAfterInput || sliderGestureChannel is not null || pending.Count != 0 || inFlight.Count != 0)
            return false;
        refreshAfterInput = false;
        _ = Refresh(waitForConnection: true);
        return true;
    }

    private ModeSegment ModeButton(string label, string id, bool automaticMode)
    {
        var value = EmberControls.PopoverLabel(label, palette.Text, 12.5);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetAccessibilityView(value, AccessibilityView.Raw);
        var outline = new Border
        {
            CornerRadius = new CornerRadius(9), BorderBrush = palette.Text,
            IsHitTestVisible = false,
        };
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var button = new RadioButton
        {
            GroupName = "Mode",
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0.01,
        };
        EmberControls.Style(button, palette, id, label, transparent);
        button.GotFocus += (_, _) =>
        {
            if (button.FocusState is FocusState.Keyboard or FocusState.Programmatic)
                outline.BorderThickness = new Thickness(2);
        };
        button.LostFocus += (_, _) => outline.BorderThickness = new Thickness(0);
        button.Checked += async (_, _) =>
        {
            if (!updating && connected && Bool(status, "adaptive") != automaticMode)
            {
                int session = popupSession;
                if (await WritePendingInputs() && await Send(new { command = "adaptive", value = automaticMode }) &&
                    automaticMode && session == popupSession)
                    await RequestAutoLocation();
            }
        };
        button.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down))
                return;
            var other = automaticMode ? manualMode.Button : auto.Button;
            if (!other.IsEnabled)
                return;
            args.Handled = true;
            SelectRadioWithKeyboard(button, other);
        };
        ToolTipService.SetToolTip(button, automaticMode ? "Adjust color and white point with the sun" : "Set color and white point manually");
        button.MinHeight = 0;
        var view = new Grid { MinHeight = 24, Children = { value, outline, button } };
        return new ModeSegment(button, view, value);
    }

    private static void SelectRadioWithKeyboard(RadioButton current, RadioButton next)
    {
        // WinUI cannot move keyboard focus to the inactive radio until it is a tab stop.
        next.IsTabStop = true;
        if (next.Focus(FocusState.Keyboard))
            current.IsTabStop = false;
        next.IsChecked = true;
    }

    private async Task RequestAutoLocation()
    {
        bool NeedsLocation() => Bool(status, "adaptive") && Bool(status, "deviceLocationEnabled") &&
            string.Equals(Text(status, "locationSource"), "timeZone", StringComparison.OrdinalIgnoreCase);

        if (!popupVisible || !NeedsLocation())
            return;
        int session = popupSession;
        using var dialog = BeginExternalDialog?.Invoke();
        var result = await DeviceLocation.ReadAsync();
        if (session == popupSession && popupVisible && NeedsLocation() &&
            result.Latitude is double latitude && result.Longitude is double longitude)
            await Send(new { command = "location", value = "device", latitude, longitude });
    }

    private void PaintMode(ModeSegment mode, bool selected)
    {
        mode.Button.IsEnabled = connected;
        mode.Button.IsChecked = selected;
        mode.Button.IsTabStop = selected;
        mode.Label.Foreground = !connected ? palette.Disabled :
            selected && palette.HighContrast ? palette.AccentInk : selected ? palette.Text : palette.Muted;
        mode.Label.FontWeight = selected ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;
    }

    private void PaintModeSelection(bool inAuto, bool? previous, bool animate)
    {
        modeSelection.Background = palette.HighContrast ? connected ? palette.Accent : null : palette.Raised;
        modeSelection.Opacity = connected || palette.HighContrast ? 1 : 0.65;
        int column = inAuto ? 0 : 1;
        if (Grid.GetColumn(modeSelection) == column)
            return;

        double width = modeSelection.ActualWidth;
        double from = modeSelectionOffset.X + width * (inAuto ? 1 : -1);
        modeSelectionMotion?.Stop();
        modeSelectionMotion = null;
        Grid.SetColumn(modeSelection, column);
        if (!animate || previous is null || !popupVisible || settings is not null ||
            palette.HighContrast || width <= 0 || !new UISettings().AnimationsEnabled)
            return;

        var slide = new DoubleAnimation
        {
            From = from, To = 0, Duration = TimeSpan.FromMilliseconds(320),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        Storyboard.SetTarget(slide, modeSelectionOffset);
        Storyboard.SetTargetProperty(slide, "X");
        modeSelectionMotion = new Storyboard { Children = { slide } };
        modeSelectionMotion.Begin();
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
        try { await inputDrain.WaitAsync(lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        writes.Stop();
        try
        {
            while (pending.Count > 0)
            {
                if (!await WriteFirstInput(deferDragStatus: false))
                    return false;
            }
            return true;
        }
        finally
        {
            inputDrain.Release();
            if (pending.Count > 0)
                ScheduleInputWrite();
            else
                ReconcileInputStatus();
        }
    }

    private bool PauseChoiceHasFocus() =>
        pauseOptions.FocusState != FocusState.Unfocused || pauseUntilSunrise.FocusState != FocusState.Unfocused ||
        pauseLengths.Children.OfType<Button>().Any(chip => chip.FocusState != FocusState.Unfocused);

    private void SetPauseLengthsExpanded(bool expanded)
    {
        if (expanded)
        {
            pauseUntilSunrise.IsEnabled = Timestamp(status, "nextSunrise") > DateTimeOffset.Now;
            var help = pauseUntilSunrise.IsEnabled ? "Pause until sunrise" : "Sunrise is unavailable for the current location";
            AutomationProperties.SetHelpText(pauseUntilSunrise, help);
            ToolTipService.SetToolTip(pauseSunriseHost, help);
        }
        EmberControls.SetDisclosureVisibility(pauseLengths, expanded && popupVisible,
            expand: expanded);
        pauseOptions.SetExpanded(expanded);
        pauseChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
    }

    private Button PauseLengthButton(string title, string label, int minutes)
    {
        var button = EmberControls.Button(palette, title, $"PauseFor-{minutes}", label);
        button.MinHeight = 24;
        button.MinWidth = 0;
        button.FontSize = 11.5;
        button.Padding = new Thickness(9, 4, 9, 4);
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
        settings = new SettingsPage(palette, SendSettingsCommand, CloseSettings, Reconnect, settingsDrafts,
            displayKey, AppWindow.Id, NavigateSettings, SettleSettingsCapture, closeShell: CloseShell, beginExternalDialog: BeginExternalDialog);
        if (section is not null)
            settings.ShowSection(section, direct: true);
        if (connected)
            settings.Update(status);
        controls.Visibility = Visibility.Collapsed;
        pausePill.SetActive(false);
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
        pausePill.SetActive(popupVisible);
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
        var bars = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 1.5,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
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

    private sealed record ModeSegment(RadioButton Button, Grid View, TextBlock Label);
    private sealed record LimitPreviewCommand(string Channel, double? Value)
    {
        public string Command => "limitPreview";
    }

    private sealed record LevelCommand(string command, double value, bool slider, bool includeStatus = true);

    private sealed record LimitCommand(string Channel, double Min, double Max,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Upper)
    {
        public string Command => "limits";
    }
}
