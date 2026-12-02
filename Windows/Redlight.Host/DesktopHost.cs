using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Redlight.Automation;
using Redlight.Client;
using Redlight.Engine;
using Redlight.Output;
using Redlight.Services;
using Redlight.Updates;

namespace Redlight.Host;

internal sealed partial class DesktopHost : IDisposable
{
    private const string ShellExecutable = "RedlightShell.exe";
    private readonly object writer = new();
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim refreshRequested = new(0, 1);
    private readonly object refreshGate = new();
    private bool refreshDisposed;
    private readonly ConcurrentQueue<DesktopAction> actions = new();
    private readonly ConcurrentQueue<DesktopChange> changes = new();
    private readonly SwiftAutoCalculator? automation;
    private readonly WindowsDisplayOutput output;
    private readonly ProductEngine engine;
    private readonly NativeDesktopServices services;
    private readonly HotkeySettings hotkeys;
    private readonly OutputSettings outputSettings;

    private ForegroundApp? foreground;
    private nint lastForegroundWindow;
    private long foregroundRetryAfter;
    private long checkForegroundProcessAfter;
    private long samplePresenceAfter;
    private long reconcileForegroundAfter;
    private bool quitting;
    private bool normalQuit;
    private bool quitReplySent;
    private long quitDeadline;
    private volatile bool suppressUpdate;
    private readonly BackgroundUpdates updates;
    private bool locked, disconnected, suspended, displaySleeping;
    private bool outputDesktopAvailable = true;
    private bool outputDisplaySleeping;
    private int displayChanged = 1;
    private int foregroundChanged = 1;
    private (TrayLevel Level, string StatusLine, bool Peeking)? lastTrayStatus;
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> applicationNames = new(StringComparer.OrdinalIgnoreCase);

    public DesktopHost(string directory)
    {
        deviceLocation = new(WatchDeviceLocationAccess, ReadDeviceLocationAsync, () =>
        {
            if (!stop.IsCancellationRequested)
                RequestRefresh();
        });
        outputSettings = new(directory);
        outputSettings.Load();
        automation = LoadAutomation(out var automationUnavailable);
        try
        {
            output = new(outputSettings.Current.PreferSdrGamma, outputSettings.Current.AllowDesktopColorTransform,
                outputSettings.Current.UseMonitorCompositor, outputSettings.Current.ExcludeCompositorFromCapture);
            try
            {
                var version = typeof(DesktopHost).Assembly.GetName().Version?.ToString(3) ?? "development";
                engine = new(directory, output, automation, system: new WindowsSystemSettings(RequestUpdate),
                    version: version, automationUnavailable: automationUnavailable);
                try
                {
                    services = new(QueueAction, OnDesktopChange, iconPath: Path.Combine(AppContext.BaseDirectory, "Redlight.ico"),
                        onShortcut: QueueShortcut, onTrayWindowCreated: ShellActivation.IdentifyTrayWindow,
                        onTrayWindowDestroyed: ShellActivation.ForgetTrayWindow);
                    output.DisplaysChanged += OnDisplayInventory;
                    hotkeys = new(directory);
                    if (hotkeys.Load())
                        hotkeys.Register(services);
                    updates = new(directory, ProductProfile.IsDefault);
                }
                catch
                {
                    try { services?.Dispose(); }
                    finally { engine.Dispose(); }
                    throw;
                }
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }
        catch
        {
            automation?.Dispose();
            throw;
        }
    }

    private static SwiftAutoCalculator? LoadAutomation(out string? unavailable)
    {
        unavailable = null;
        try { return new(); }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or
            EntryPointNotFoundException or InvalidOperationException)
        {
            unavailable = "Adaptive automation could not start. Reinstall Redlight to restore Auto.";
            Trace.TraceError(unavailable + " " + error);
            return null;
        }
    }

    public async Task RunAsync(WaitHandle emergencyStop)
    {
        var exitRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(emergencyStop, (_, _) => exitRequested.TrySetResult(), null,
            Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            updates.Start();
            var server = new PipeServer(ProductProfile.PipeName, Receive);
            // Populate display inventory before the first command can enable a display.
            var refreshing = RefreshAsync();
            var listening = server.RunAsync(stop.Token);
            try
            {
                var finished = await Task.WhenAny(listening, refreshing, exitRequested.Task).ConfigureAwait(false);
                if (finished == exitRequested.Task)
                {
                    suppressUpdate = true;
                    StopHost();
                }
            }
            finally
            {
                stop.Cancel();
                await Task.WhenAll(listening, refreshing).ConfigureAwait(false);
            }
        }
        finally
        {
            registration.Unregister(null);
        }
    }

    private async Task RefreshAsync()
    {
        var delay = TimeSpan.Zero;
        var retryMilliseconds = 250;
        long retryAt = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await refreshRequested.WaitAsync(delay, stop.Token).ConfigureAwait(false);
                lock (writer)
                {
                    long remainingRetry = retryAt - Environment.TickCount64;
                    if (remainingRetry > 0 && !quitting)
                    {
                        delay = TimeSpan.FromMilliseconds(remainingRetry);
                        continue;
                    }
                    try
                    {
                        delay = !quitting ? Tick() : normalQuit ? RefreshQuit() : Timeout.InfiniteTimeSpan;
                        retryAt = 0;
                        retryMilliseconds = 250;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        if (stop.IsCancellationRequested)
                            return;
                        Trace.TraceError(error.ToString());
                        Interlocked.Exchange(ref foregroundChanged, 1);
                        samplePresenceAfter = 0;
                        if (quitting && quitReplySent && Environment.TickCount64 >= quitDeadline)
                        {
                            StopHost();
                            return;
                        }
                        retryAt = Environment.TickCount64 + retryMilliseconds;
                        delay = TimeSpan.FromMilliseconds(retryMilliseconds);
                        retryMilliseconds = Math.Min(retryMilliseconds * 2, 5000);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private void RequestRefresh()
    {
        lock (refreshGate)
        {
            if (!refreshDisposed && refreshRequested.CurrentCount == 0)
                refreshRequested.Release();
        }
    }

    private void QueueAction(DesktopAction action)
    {
        if (action == DesktopAction.TrayToggle)
            PopupTiming.Log.Milestone("TrayActionQueued");
        actions.Enqueue(action);
        RequestRefresh();
    }

    private TimeSpan Tick()
    {
        bool sessionChanged = false;
        while (changes.TryDequeue(out var change))
        {
            switch (change)
            {
                case DesktopChange.SessionLock: locked = true; break;
                case DesktopChange.SessionUnlock: locked = false; break;
                case DesktopChange.SessionDisconnected: disconnected = true; break;
                case DesktopChange.SessionConnected: disconnected = false; break;
                case DesktopChange.Suspend: suspended = true; break;
                case DesktopChange.Resume:
                    suspended = false;
                    deviceLocation.Invalidate();
                    engine.NotifyWake();
                    break;
                case DesktopChange.DisplaySleeping: displaySleeping = true; break;
                case DesktopChange.DisplayAwake: displaySleeping = false; break;
            }
            sessionChanged = true;
            Interlocked.Exchange(ref foregroundChanged, 1);
        }

        // Display power notifications are advisory. A virtual display can report
        // sleep while its interactive desktop is still visible and responding.
        bool available = !locked && !disconnected && !suspended;
        bool away = !available;
        bool reapplyOutput = false;
        if (outputDesktopAvailable != available)
        {
            output.SetDesktopAvailable(available);
            outputDesktopAvailable = available;
            reapplyOutput = available;
        }

        if (outputDisplaySleeping != displaySleeping)
        {
            output.SetDisplaySleeping(displaySleeping);
            outputDisplaySleeping = displaySleeping;
            reapplyOutput |= available && !displaySleeping;
        }

        if (Interlocked.Exchange(ref displayChanged, 0) != 0)
        {
            try { engine.SetDisplays(output.GetDisplays()); }
            catch
            {
                Interlocked.Exchange(ref displayChanged, 1);
                throw;
            }
        }
        else if (reapplyOutput)
            engine.ReapplyOutput();

        bool presenceAway = away || displaySleeping;
        long now = Environment.TickCount64;
        bool foregroundEvent = Interlocked.Exchange(ref foregroundChanged, 0) != 0;
        bool desktopAction = !actions.IsEmpty || !shortcutEvents.IsEmpty;
        bool reconcileForeground = !away && now >= reconcileForegroundAfter;
        if (foregroundEvent || desktopAction || reconcileForeground)
        {
            RefreshForeground(away, foregroundEvent);
            // A WinEvent callback can precede the visible HWND change. Recheck once
            // promptly, then keep the fallback cadence independent of render frames.
            reconcileForegroundAfter = foregroundEvent ? now + 100 : now + 15000;
            if (foregroundRetryAfter != 0)
                reconcileForegroundAfter = Math.Min(reconcileForegroundAfter, foregroundRetryAfter);
        }
        if (sessionChanged || foregroundEvent || desktopAction || now >= samplePresenceAfter)
        {
            var presence = DesktopPresence.Sample(presenceAway);
            engine.SetPresence(presence.CountAsPresent, presence.ClearlyAway);
            samplePresenceAfter = now + PresenceSampleInterval(presenceAway, presence.Idle);
        }

        DrainShortcutEvents(away);
        while (actions.TryDequeue(out var action))
        {
            try { ExecuteAction(action); }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Trace.TraceError(error.ToString());
            }
            if (quitting)
                return TimeSpan.Zero;
        }

        RefreshDeviceLocation(available);
        engine.Refresh();
        PublishTray();
        long nextSample = away ? samplePresenceAfter : Math.Min(samplePresenceAfter, reconcileForegroundAfter);
        return engine.NextRefreshDelay(TimeSpan.FromMilliseconds(Math.Max(0, nextSample - Environment.TickCount64)));
    }

    private void PublishTray()
    {
        var (showsTint, inverted, targetColor, statusLine, peekShowing) = engine.TrayStatus();
        var trayStatus = (Level: TrayGlyph.Level(showsTint, inverted, targetColor), StatusLine: statusLine,
            Peeking: peekShowing);
        if (lastTrayStatus != trayStatus)
        {
            services.UpdateTray(trayStatus.Level, trayStatus.StatusLine, trayStatus.Peeking);
            lastTrayStatus = trayStatus;
        }
    }

    private TimeSpan RefreshQuit()
    {
        engine.Refresh();
        PublishTray();
        if (quitReplySent && (!engine.IsFading || Environment.TickCount64 >= quitDeadline))
        {
            StopHost();
            return Timeout.InfiniteTimeSpan;
        }
        return engine.NextRefreshDelay(TimeSpan.FromMilliseconds(100));
    }

    private void StartQuit()
    {
        quitting = true;
        normalQuit = true;
        deviceLocation.Dispose();
        quitDeadline = Environment.TickCount64 + 2000;
        try { engine.BeginQuit(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Trace.TraceError(error.ToString());
        }
        RequestRefresh();
    }

    private void OnQuitReply()
    {
        lock (writer)
            quitReplySent = true;
        RequestRefresh();
    }

    private static long PresenceSampleInterval(bool presenceAway, TimeSpan idle)
    {
        var delay = TimeSpan.FromSeconds(15);
        if (!presenceAway)
        {
            var attendedFor = TimeSpan.FromMinutes(10) - idle;
            var awayIn = TimeSpan.FromMinutes(30) - idle;
            var nextPresenceChange = attendedFor > TimeSpan.Zero ? attendedFor :
                awayIn > TimeSpan.Zero ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(15);
            if (awayIn > TimeSpan.Zero && awayIn < nextPresenceChange)
                nextPresenceChange = awayIn;
            if (nextPresenceChange < delay)
                delay = nextPresenceChange;
        }
        return (long)delay.TotalMilliseconds;
    }

    private void OnDisplayInventory()
    {
        Interlocked.Exchange(ref displayChanged, 1);
        RequestRefresh();
    }

    private void OnDesktopChange(DesktopChange change)
    {
        // The output worker owns display discovery and signals once its inventory changes.
        if (change == DesktopChange.DisplayChanged)
            return;

        if (change == DesktopChange.CloseRequested)
        {
            suppressUpdate = true;
            StopHost();
            return;
        }

        if (change == DesktopChange.SessionEnding)
        {
            // WM_ENDSESSION must return only after the native output restores the desktop.
            // It cannot wait on the host gate if a shortcut registration is waiting for
            // this same native message thread.
            suppressUpdate = true;
            StopHost();
            try { engine.FlushSettings(); }
            finally { output.Dispose(); }
            return;
        }

        if (change == DesktopChange.ForegroundChanged)
            Interlocked.Exchange(ref foregroundChanged, 1);
        else
            changes.Enqueue(change);
        RequestRefresh();
    }

    private void RefreshForeground(bool away, bool changed)
    {
        if (away)
        {
            lastForegroundWindow = 0;
            foregroundRetryAfter = 0;
            if (foreground is not null)
            {
                foreground = null;
                engine.SetForegroundApp(null);
            }
            return;
        }

        // Redlight and the taskbar keep using the last app while it is still running.
        long now = Environment.TickCount64;
        if (foreground is { ProcessId: > 0 } tracked && now >= checkForegroundProcessAfter)
        {
            checkForegroundProcessAfter = now + 2000;
            if (DesktopPresence.HasProcessExited(tracked.ProcessId))
            {
                foreground = null;
                engine.SetForegroundApp(null);
                lastForegroundWindow = 0;
            }
        }

        // A hook callback can run before GetForegroundWindow reflects the activation.
        // Reconcile the HWND on normal ticks and only resolve an executable when needed.
        nint window = DesktopPresence.ForegroundWindow();
        if (window == 0)
        {
            lastForegroundWindow = 0;
            foregroundRetryAfter = 0;
            return;
        }
        if (!changed && window == lastForegroundWindow &&
            (foregroundRetryAfter == 0 || foregroundRetryAfter > now))
            return;

        lastForegroundWindow = window;
        foregroundRetryAfter = 0;
        var application = DesktopPresence.ApplicationForWindow(window);
        if (application is null)
        {
            foregroundRetryAfter = now + 1000;
            return;
        }

        if (application.IsDesktopSurface || IsRedlightApplication(application))
            return;

        var next = RuleApplication(application);
        if (next is null)
            foregroundRetryAfter = now + 1000;
        if (foreground != next)
        {
            foreground = next;
            engine.SetForegroundApp(next);
        }
    }

    private static bool IsRedlightApplication(ForegroundApplicationInfo application)
    {
        var executable = Path.GetFileName(application.ExecutablePath);
        return application.ProcessId == Environment.ProcessId ||
            string.Equals(executable, ShellExecutable, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(executable, RedlightClient.HostExecutable, StringComparison.OrdinalIgnoreCase);
    }

    private ForegroundApp? RuleApplication(ForegroundApplicationInfo application)
    {
        var path = application.ExecutablePath;
        var id = application.PackageFamilyName ?? (path is null ? null : ApplicationIdentity.StablePath(path));
        if (string.IsNullOrWhiteSpace(id))
            return null;
        var name = string.IsNullOrEmpty(path) ? id : ApplicationName(path);
        return new ForegroundApp(id, name) { ExecutablePath = path, ProcessId = application.ProcessId };
    }

    private string ApplicationName(string path)
    {
        var filename = Path.GetFileNameWithoutExtension(path);
        if (applicationNames.Count >= 256 && !applicationNames.ContainsKey(path))
            return filename;

        // Version resources can live on a network or sleeping drive. Never read a
        // version resource while holding the host writer lock.
        var lookup = applicationNames.GetOrAdd(path, executable => new(() =>
        {
            var reading = Task.Run(() => ReadApplicationName(executable));
            _ = reading.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully && !string.Equals(completed.Result, filename, StringComparison.Ordinal))
                {
                    Interlocked.Exchange(ref foregroundChanged, 1);
                    RequestRefresh();
                }
                else if (completed.Exception is { } error)
                    Trace.TraceError(error.ToString());
            }, TaskScheduler.Default);
            return reading;
        })).Value;
        return lookup.IsCompletedSuccessfully ? lookup.Result : filename;
    }

    private static string ReadApplicationName(string path)
    {
        try
        {
            var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            if (!string.IsNullOrEmpty(description) && description.Length <= 1024 && !description.Any(char.IsControl))
                return description;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // A protected executable or a process exiting during discovery can lack version resources.
        }
        return Path.GetFileNameWithoutExtension(path);
    }

    private byte[] AppCandidates(string? recent) => DesktopStatusResponse.EncodeAppCandidates(
        DesktopPresence.RunningApplications().Where(app => !IsRedlightApplication(app))
            .Select(RuleApplication).OfType<ForegroundApp>(), recent);

    private PipeResponse Receive(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            var request = document.RootElement;
            if (request.ValueKind != JsonValueKind.Object ||
                !request.TryGetProperty("v", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var requestedVersion))
                return new(PipeServer.Diagnostic("invalidInput", "Invalid command request JSON."));
            if (requestedVersion != PipeProtocol.Version)
                return new(PipeServer.Diagnostic("system", "Command protocol version mismatch. Update Redlight."));
            if (!request.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.Object)
                return new(PipeServer.Diagnostic("invalidInput", "Invalid command request JSON."));

            var name = CommandName(command);
            if (name == "appsCandidates")
            {
                string? recent;
                lock (writer)
                {
                    if (quitting || stop.IsCancellationRequested)
                        return new(PipeServer.Diagnostic("unreachable", "Redlight is quitting."));
                    recent = foreground?.BundleID;
                }
                return new(AppCandidates(recent));
            }

            lock (writer)
            {
                if (quitting || stop.IsCancellationRequested)
                    return new(PipeServer.Diagnostic("unreachable", "Redlight is quitting."));

                if (name == "diagnostics")
                    return new(DesktopStatusResponse.EncodeDiagnostics(engine.Snapshot(refresh: false),
                        output.GetReports(), services.HotkeyFailures.Count > 0, services.TrayError is not null,
                        hotkeys.Error is not null, outputSettings.Error is not null));

                if (name == "appRulesPage")
                {
                    if (!command.TryGetProperty("offset", out var start) || start.ValueKind != JsonValueKind.Number ||
                        !start.TryGetInt32(out var offset) || offset < 0)
                        return new(PipeServer.Diagnostic("invalidInput", "The app rule page requires a nonnegative offset."));
                    Guid? expectedRevision = null;
                    if (command.TryGetProperty("revision", out var revision) && revision.ValueKind != JsonValueKind.Null)
                    {
                        if (revision.ValueKind != JsonValueKind.String || !revision.TryGetGuid(out var value))
                            return new(PipeServer.Diagnostic("invalidInput", "Invalid app rule page revision."));
                        expectedRevision = value;
                    }
                    var page = engine.GetAppRulesPage(offset, expectedRevision);
                    return new(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        v = PipeProtocol.Version,
                        ok = true,
                        status = new { appRules = page.Rules, nextOffset = page.NextOffset, revision = page.Revision }
                    }, PipeProtocol.JsonOptions));
                }

                if (name == "appsAdjust")
                    RefreshForeground(locked || disconnected || suspended, changed: false);
                var reply = name switch
                {
                    "checkUpdates" => CheckUpdates(),
                    "downloadUpdate" => DownloadUpdate(command),
                    "automaticUpdates" => AutomaticUpdates(command),
                    "checkAutomatically" => CheckAutomatically(command),
                    "installUpdate" => InstallUpdate(command),
                    "quit" => new(true),
                    "maintenanceQuit" => new(true),
                    "hotkeys" => new CommandReply(true, engine.Snapshot()),
                    "setHotkeys" => ChangeHotkeys(command),
                    "setHotkey" => ChangeHotkeys(command, single: true),
                    "useSuggestedHotkeys" => ApplySuggestedHotkeys(),
                    "setHotkeyRecording" => ChangeHotkeyRecording(command),
                    "outputPreferences" => ChangeOutput(command),
                    "show" => OpenFromRequest(command),
                    _ => engine.Execute(request)
                };

                if (reply.Ok && name is ("adaptive" or "location") && reply.Status is { } status
                    && (!status.Adaptive || !status.DeviceLocationEnabled || status.Latitude.HasValue))
                    deviceLocation.CloseSession();
                if (name == "quit" && reply.Ok)
                {
                    StartQuit();
                    return new(EncodeQuitReply(), OnQuitReply);
                }
                if (name is ("maintenanceQuit" or "installUpdate") && reply.Ok)
                {
                    quitting = true;
                    deviceLocation.Dispose();
                    return new(EncodeQuitReply(), StopHost);
                }
                if (name is not ("status" or "displayList" or "appsList" or "hotkeys"))
                    RequestRefresh();
                return new(Encode(reply));
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or KeyNotFoundException)
        {
            return new(PipeServer.Diagnostic("invalidInput", error.Message));
        }
        catch (Exception error)
        {
            return new(PipeServer.Diagnostic("system", error.Message));
        }
    }

    private static string? CommandName(JsonElement command)
    {
        if (command.TryGetProperty("command", out var name) && name.ValueKind == JsonValueKind.String)
            return name.GetString();

        var members = command.EnumerateObject();
        return members.MoveNext() ? members.Current.Name : null;
    }

    private byte[] EncodeQuitReply()
    {
        try { return Encode(new(true, engine.Snapshot(refresh: false))); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Trace.TraceError(error.ToString());
            return Encode(new(true));
        }
    }

    private byte[] Encode(CommandReply reply) => reply.Status is null
        ? JsonSerializer.SerializeToUtf8Bytes(reply, CommandReply.JsonOptions)
        : DesktopStatusResponse.Encode(reply, hotkeys.Bindings, services.HotkeyFailures, output.GetReports(),
            outputSettings.Current, services.TrayError, hotkeys.Error, outputSettings.Error, updates.Snapshot);

    private CommandReply CheckUpdates()
    {
        RequestUpdate();
        return new(true, engine.Snapshot());
    }

    private void RequestUpdate() => _ = updates.RequestCheck();

    private CommandReply DownloadUpdate(JsonElement command)
    {
        if (!command.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String)
            return new(false, Error: new("invalidInput", "Supply the available Redlight update version."));
        return updates.RequestDownload(version.GetString())
            ? new(true, engine.Snapshot())
            : new(false, Error: new("system", "That Redlight update is no longer ready to download."));
    }

    private CommandReply AutomaticUpdates(JsonElement command)
    {
        updates.SetAutomatic(command.GetProperty("value").GetBoolean());
        return new(true, engine.Snapshot());
    }

    private CommandReply CheckAutomatically(JsonElement command)
    {
        updates.SetCheckAutomatically(command.GetProperty("value").GetBoolean());
        return new(true, engine.Snapshot());
    }

    private CommandReply InstallUpdate(JsonElement command)
    {
        string? version = null;
        if (command.TryGetProperty("version", out var expected))
        {
            if (expected.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(version = expected.GetString()))
                return new(false, Error: new("invalidInput", "Supply the staged Redlight update version."));
        }
        return updates.TryInstallNow(version)
            ? new(true)
            : new(false, Error: new("system", "That Redlight update is no longer ready to install."));
    }

    private CommandReply ChangeHotkeys(JsonElement command, bool single = false)
    {
        if (single)
            hotkeys.ReplaceOne(command, services);
        else
            hotkeys.Replace(command.GetProperty("bindings"), services);
        return HotkeysChanged();
    }

    private CommandReply ChangeOutput(JsonElement command)
    {
        var current = outputSettings.Current;
        var next = new OutputPreferences(
            ReadBool(command, "preferSdrGamma", current.PreferSdrGamma),
            ReadBool(command, "allowDesktopColorTransform", current.AllowDesktopColorTransform),
            ReadCompositorPreference(command, current.UseMonitorCompositor),
            ReadBool(command, "excludeCompositorFromCapture", current.ExcludeCompositorFromCapture));
        outputSettings.Save(next, output);
        if (next != current)
            engine.ReapplyOutput();
        return new(true, engine.Snapshot());
    }

    private static bool? ReadCompositorPreference(JsonElement command, bool? fallback)
    {
        const string property = "useMonitorCompositor";
        if (!command.TryGetProperty(property, out var value))
            return fallback;
        return value.ValueKind == JsonValueKind.Null ? null : ReadBool(command, property, false);
    }

    private static bool ReadBool(JsonElement command, string property, bool fallback)
    {
        if (!command.TryGetProperty(property, out var value))
            return fallback;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException($"'{property}' must be true or false.");
        return value.GetBoolean();
    }

    private CommandReply OpenFromRequest(JsonElement command)
    {
        var value = command.TryGetProperty("value", out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : "";
        if (value is not ("show" or "popover" or "settings"))
            throw new ArgumentException("Specify show, popover or settings.");
        OpenShell(value switch { "popover" => "--tray", "settings" => "--settings", _ => null });
        return new(true, engine.Snapshot());
    }

    private void ExecuteAction(DesktopAction action)
    {
        switch (action)
        {
            case DesktopAction.Open: OpenShell("--tray"); return;
            case DesktopAction.TrayToggle: OpenShell("--tray-toggle"); return;
            case DesktopAction.Settings: OpenShell("--settings"); return;
            case DesktopAction.Quit:
                quitReplySent = true;
                StartQuit();
                return;
        }

        var reply = ExecuteDesktopCommand(ActionCommand(action));
        if (!reply.Ok)
            Trace.TraceError(reply.Error?.Message);
    }

    private static object ActionCommand(DesktopAction action) => action switch
        {
            DesktopAction.TogglePause => new { command = "pause", value = "toggle" },
            DesktopAction.Toggle => new { command = "master", value = "toggle" },
            DesktopAction.Warmer => new { command = "step", channel = "color", value = -5 },
            DesktopAction.Cooler => new { command = "step", channel = "color", value = 5 },
            DesktopAction.Dimmer => new { command = "step", channel = "whitepoint", value = -5 },
            DesktopAction.Brighter => new { command = "step", channel = "whitepoint", value = 5 },
            DesktopAction.ToggleAppearance => new { command = "appearance", value = "toggle" },
            DesktopAction.ToggleAdaptive => new { command = "adaptive", value = "toggle" },
            DesktopAction.PresetDay => new { command = "preset", value = "day" },
            DesktopAction.PresetWarm => new { command = "preset", value = "warm" },
            DesktopAction.PresetSunset => new { command = "preset", value = "sunset" },
            DesktopAction.PresetNight => new { command = "preset", value = "night" },
            DesktopAction.PresetLate => new { command = "preset", value = "deep-red" },
            _ => throw new ArgumentException("Unsupported desktop action.", nameof(action))
        };

    private static void OpenShell(string? argument)
    {
        if (ShellActivation.TryActivate(argument))
            return;

        var executable = Path.Combine(AppContext.BaseDirectory, ShellExecutable);
        PopupTiming.Log.Milestone("ShellLaunchRequested");
        using var process = DetachedProcess.Start(executable, argument);
    }

    private void StopHost()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(RedlightClient.ShellExitEventName, out var shellExit))
            {
                using (shellExit)
                    shellExit.Set();
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            Trace.TraceError(error.ToString());
        }
        finally
        {
            stop.Cancel();
        }
    }

    public void Dispose()
    {
        try
        {
            DisposeDesktop();
            if (normalQuit && !suppressUpdate)
                updates.TryInstallOnQuit();
        }
        finally { updates.Dispose(); }
    }

    private void DisposeDesktop()
    {
        stop.Cancel();
        lock (writer)
            deviceLocation.Dispose();
        output.DisplaysChanged -= OnDisplayInventory;
        try { services.Dispose(); }
        finally
        {
            try { engine.Dispose(); }
            finally
            {
                automation?.Dispose();
                lock (refreshGate)
                {
                    refreshDisposed = true;
                    refreshRequested.Dispose();
                }
                stop.Dispose();
            }
        }
        if (output.ShutdownError is { } restorationError)
            throw new IOException("Windows display output could not return to its previous state. " + restorationError);
    }
}
