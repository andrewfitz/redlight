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
    private readonly SwiftAutoCalculator automation;
    private readonly WindowsDisplayOutput output;
    private readonly ProductEngine engine;
    private readonly NativeDesktopServices services;
    private readonly HotkeySettings hotkeys;
    private readonly OutputSettings outputSettings;
    private readonly TimeSpan initialRefreshDelay;

    private ForegroundApp? foreground;
    private nint lastForegroundWindow;
    private long foregroundRetryAfter;
    private long checkForegroundProcessAfter;
    private long samplePresenceAfter;
    private long reconcileForegroundAfter;
    private bool quitting;
    private bool normalQuit;
    private volatile bool suppressUpdate;
    private readonly BackgroundUpdates updates;
    private bool locked, disconnected, suspended, displaySleeping;
    private bool outputDesktopAvailable = true;
    private int displayChanged = 1;
    private int foregroundChanged = 1;
    private (TrayLevel Level, string StatusLine)? lastTrayStatus;

    public DesktopHost(string directory)
    {
        outputSettings = new(directory);
        outputSettings.Load();
        automation = new();
        try
        {
            output = new(outputSettings.Current.PreferSdrGamma, outputSettings.Current.AllowDesktopColorTransform,
                outputSettings.Current.UseMonitorCompositor, outputSettings.Current.ExcludeCompositorFromCapture);
            try
            {
                var version = typeof(DesktopHost).Assembly.GetName().Version?.ToString(3) ?? "development";
                engine = new(directory, output, automation, system: new WindowsSystemSettings(RequestUpdate), version: version);
                try
                {
                    services = new(QueueAction, OnDesktopChange, iconPath: Path.Combine(AppContext.BaseDirectory, "Redlight.ico"),
                        onShortcut: QueueShortcut, onTrayWindowCreated: ShellActivation.IdentifyTrayWindow,
                        onTrayWindowDestroyed: ShellActivation.ForgetTrayWindow);
                    output.DisplaysChanged += OnDisplayInventory;
                    hotkeys = new(directory);
                    if (hotkeys.Load())
                        hotkeys.Register(services);
                    initialRefreshDelay = Tick();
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
            automation.Dispose();
            throw;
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
            var listening = server.RunAsync(stop.Token);
            var refreshing = RefreshAsync();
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
        var delay = initialRefreshDelay;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await refreshRequested.WaitAsync(delay, stop.Token).ConfigureAwait(false);
                lock (writer)
                {
                    // A pipe quit still owes the client its reply before StopHost.
                    delay = quitting ? Timeout.InfiniteTimeSpan : Tick();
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
                case DesktopChange.Resume: suspended = false; break;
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
        if (outputDesktopAvailable != available)
        {
            output.SetDesktopAvailable(available);
            outputDesktopAvailable = available;
        }

        if (Interlocked.Exchange(ref displayChanged, 0) != 0)
            engine.SetDisplays(output.GetDisplays());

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
            reconcileForegroundAfter = foregroundEvent ? now + 100 : now + 5000;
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

        engine.Refresh();
        var (showsTint, inverted, targetColor, statusLine) = engine.TrayStatus();
        var trayStatus = (Level: TrayGlyph.Level(showsTint, inverted, targetColor), StatusLine: statusLine);
        if (lastTrayStatus != trayStatus)
        {
            services.UpdateTray(trayStatus.Level, trayStatus.StatusLine);
            lastTrayStatus = trayStatus;
        }

        long nextSample = away ? samplePresenceAfter : Math.Min(samplePresenceAfter, reconcileForegroundAfter);
        return engine.NextRefreshDelay(TimeSpan.FromMilliseconds(Math.Max(0, nextSample - Environment.TickCount64)));
    }

    private static long PresenceSampleInterval(bool presenceAway, TimeSpan idle)
    {
        var delay = TimeSpan.FromSeconds(5);
        if (!presenceAway)
        {
            var attendedFor = TimeSpan.FromMinutes(10) - idle;
            // When already idle, watch for input within the current app.
            var nextPresenceChange = attendedFor > TimeSpan.Zero ? attendedFor : TimeSpan.FromSeconds(1);
            var awayIn = TimeSpan.FromMinutes(30) - idle;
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

        if (change == DesktopChange.SessionEnding)
        {
            // WM_ENDSESSION must return only after the native output restores the desktop.
            // It cannot wait on the host gate if a shortcut registration is waiting for
            // this same native message thread.
            suppressUpdate = true;
            StopHost();
            output.Dispose();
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

    private static ForegroundApp? RuleApplication(ForegroundApplicationInfo application)
    {
        var path = application.ExecutablePath;
        var id = application.PackageFamilyName ?? path;
        return string.IsNullOrWhiteSpace(id) ? null :
            new ForegroundApp(id, ApplicationName(path, id)) { ExecutablePath = path, ProcessId = application.ProcessId };
    }

    private static string ApplicationName(string? path, string id)
    {
        if (string.IsNullOrEmpty(path))
            return id;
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

    private byte[] AppCandidates() => DesktopStatusResponse.EncodeAppCandidates(
        DesktopPresence.RunningApplications().Where(app => !IsRedlightApplication(app))
            .Select(RuleApplication).OfType<ForegroundApp>(), foreground?.BundleID);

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

            lock (writer)
            {
                if (quitting || stop.IsCancellationRequested)
                    return new(PipeServer.Diagnostic("unreachable", "Redlight is quitting."));

                var name = CommandName(command);
                if (name == "appsCandidates")
                    return new(AppCandidates());
                if (name == "diagnostics")
                    return new(DesktopStatusResponse.EncodeDiagnostics(engine.Snapshot(refresh: false),
                        output.GetReports(), services.HotkeyFailures.Count > 0, services.TrayError is not null,
                        hotkeys.Error is not null, outputSettings.Error is not null));

                if (name == "appsAdjust")
                    RefreshForeground(locked || disconnected || suspended, changed: false);
                var reply = name switch
                {
                    "checkUpdates" => CheckUpdates(),
                    "automaticUpdates" => AutomaticUpdates(command),
                    "maintenanceQuit" => ExecuteDesktopCommand(new { command = "quit" }),
                    "hotkeys" => new CommandReply(true, engine.Snapshot()),
                    "setHotkeys" => ChangeHotkeys(command),
                    "setHotkey" => ChangeHotkeys(command, single: true),
                    "useSuggestedHotkeys" => ApplySuggestedHotkeys(),
                    "setHotkeyRecording" => ChangeHotkeyRecording(command),
                    "outputPreferences" => ChangeOutput(command),
                    "show" => OpenFromRequest(command),
                    _ => engine.Execute(request)
                };

                bool exit = name is ("quit" or "maintenanceQuit") && reply.Ok;
                byte[] payload = Encode(reply);
                if (exit)
                {
                    quitting = true;
                    normalQuit = name == "quit";
                }
                else if (name is not ("status" or "displayList" or "appsList" or "hotkeys"))
                    RequestRefresh();
                return new(payload, exit ? StopHost : null);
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

    private byte[] Encode(CommandReply reply) => DesktopStatusResponse.Encode(reply, hotkeys.Bindings,
        services.HotkeyFailures, output.GetReports(), outputSettings.Current, services.TrayError, hotkeys.Error,
        outputSettings.Error, updates.Snapshot);

    private CommandReply CheckUpdates()
    {
        RequestUpdate();
        return new(true, engine.Snapshot());
    }

    private void RequestUpdate() => _ = updates.RequestCheck();

    private CommandReply AutomaticUpdates(JsonElement command)
    {
        updates.SetAutomatic(command.GetProperty("value").GetBoolean());
        return new(true, engine.Snapshot());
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
            case DesktopAction.Quit: normalQuit = true; quitting = true; StopHost(); return;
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
        output.DisplaysChanged -= OnDisplayInventory;
        try { services.Dispose(); }
        finally
        {
            try { engine.Dispose(); }
            finally
            {
                automation.Dispose();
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
