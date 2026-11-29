using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Redlight.Colorimetry;
using Redlight.Engine;
using Redlight.MonitorEffects;
using static Redlight.Output.NativeMethods;

namespace Redlight.Output;

public sealed record DisplayOutputReport(string Key, string State, string Backend, bool SupportsColor,
    bool SupportsWhitepoint, bool SupportsSaturation, bool SupportsInvert, string Detail);

[SupportedOSPlatform("windows10.0.15063")]
public sealed class WindowsDisplayOutput : IDisplayOutput
{
    private const string Backend = "Win32 layered overlay";
    internal const string GpuTintBackend = "DirectComposition tint overlay";
    private const string GpuTintOverride = "REDLIGHT_WINDOWS_GPU_TINT";
    private const string GammaBackend = "Windows SDR gamma ramp";
    private const string MatrixBackend = "Windows desktop-wide color transform";
    private const string CompositorBackend = "Windows per-display compositor";
    private const string MatrixOptIn = "REDLIGHT_WINDOWS_DESKTOP_TRANSFORM";
    private const string ForceLayeredOverlay = "REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY";
    private readonly object submission = new();
    private readonly Queue<OutputRequest> requests = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread thread;
    private readonly string windowClass = $"Redlight.Output.{Guid.NewGuid():N}";
    private readonly WindowProcedure procedure;
    private readonly WinEventProcedure orderProcedure;
    private nint foregroundOrderHook, objectOrderHook;
    private bool checkOrderPending, orderRetryTimer;
    private const nuint OrderRetryTimerId = 2;
    private readonly HashSet<nint> filterHandles = new();
    private readonly HashSet<nint> inspectedWindows = new();
    private readonly Dictionary<string, Overlay> overlays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, Overlay> surfaces = new();
    private readonly HashSet<string> gammaSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly DisplayColorProfiles profiles = new();
    private readonly Dictionary<string, Rect> compositors = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool forceOverlay = Environment.GetEnvironmentVariable(ForceLayeredOverlay) == "1";
    private readonly Func<DirectCompositionTint>? createTestTint;
    private readonly bool gpuTintEnabled = Environment.GetEnvironmentVariable(GpuTintOverride) != "0";
    private DirectCompositionTint? gpuTint;
    private string? gpuTintFailure;
    private NativeGammaOutput? gamma;
    private DesktopColorTransform? matrix;
    private WindowsDesktopColorTransform? matrixNative;
    private MonitorColorOutput? compositor;
    private bool preferSdrGamma, allowDesktopColorTransform, compositorAvailable, compositorAccessibilityInactive, matrixAvailable;
    private bool? useMonitorCompositor;
    private bool excludeCompositorFromCapture;
    private DisplayEffect[] desired = [];
    private DisplayEffect[]? applied;
    private Screen[] screens = [];
    private IReadOnlyList<DisplayDescriptor> displays = Array.Empty<DisplayDescriptor>();
    private IReadOnlyList<DisplayOutputReport> reports = Array.Empty<DisplayOutputReport>();
    private nint instance, watcher;
    private bool disposed, refreshPending, applying, nativeWatch, suspended;
    private bool desktopAvailable = true;
    private Win32Exception? inventoryError;
    private string? cleanupError;

    private sealed record Screen(DisplayDescriptor Descriptor, string Source, Rect Bounds, bool Shared, bool Sdr);
    private sealed record OutputRequest(Action Work, TaskCompletionSource Completion);
    private sealed class Overlay(nint handle, bool gpu)
    {
        internal nint Handle { get; } = handle;
        internal bool Gpu { get; } = gpu;
        internal DirectCompositionTint.Surface? Composition { get; set; }
        internal bool RequestedExclusion { get; set; }
        internal string? CaptureError { get; set; }
        internal OverlayTint Tint { get; set; }
        internal Rect Bounds { get; set; }
    }

    public WindowsDisplayOutput(bool? preferSdrGamma = null, bool? allowDesktopColorTransform = null,
        bool? useMonitorCompositor = null, bool excludeCompositorFromCapture = false)
        : this(preferSdrGamma, allowDesktopColorTransform, useMonitorCompositor, excludeCompositorFromCapture, null)
    {
    }

    internal WindowsDisplayOutput(bool? preferSdrGamma, bool? allowDesktopColorTransform, bool? useMonitorCompositor,
        bool excludeCompositorFromCapture, Func<DirectCompositionTint>? createTestTint)
    {
        this.createTestTint = createTestTint;
        this.preferSdrGamma = preferSdrGamma ?? (Environment.GetEnvironmentVariable(NativeGammaOutput.OptInVariable) == "1");
        this.allowDesktopColorTransform = allowDesktopColorTransform ?? (Environment.GetEnvironmentVariable(MatrixOptIn) == "1");
        this.useMonitorCompositor = useMonitorCompositor;
        this.excludeCompositorFromCapture = excludeCompositorFromCapture;
        procedure = WindowProc;
        orderProcedure = OnWindowOrderChanged;
        thread = new Thread(Run) { IsBackground = true, Name = "Redlight display output" };
        thread.Start();
        ready.Task.GetAwaiter().GetResult();
    }

    private bool CompositorAllowed => !forceOverlay && useMonitorCompositor != false;

    public OutputCapabilities Capabilities => new(Saturation: Volatile.Read(ref compositorAvailable),
        PerDisplayInvert: Volatile.Read(ref compositorAvailable), PerDisplayFilter: true,
        DesktopWideColorTransform: Volatile.Read(ref allowDesktopColorTransform) && Volatile.Read(ref matrixAvailable));
    public bool SupportsFastTransitions
    {
        get
        {
            var current = GetReports();
            return current.Any(report => report.Backend is CompositorBackend or GpuTintBackend)
                && current.All(report => report.State == "inactive" ||
                    report is { State: "active", Backend: CompositorBackend or GpuTintBackend });
        }
    }
    public event Action? DisplaysChanged;
    public string? ShutdownError => Volatile.Read(ref cleanupError);
    public IReadOnlyList<DisplayDescriptor> GetDisplays() => Volatile.Read(ref displays);
    public IReadOnlyList<DisplayOutputReport> GetReports() => Volatile.Read(ref reports);

    public void Apply(IReadOnlyList<DisplayEffect> effects) => Invoke(effects: effects);

    public void Configure(bool preferSdrGamma, bool allowDesktopColorTransform, bool? useMonitorCompositor = null,
        bool excludeCompositorFromCapture = false) => Invoke(() =>
    {
        if (this.preferSdrGamma == preferSdrGamma && this.allowDesktopColorTransform == allowDesktopColorTransform &&
            this.useMonitorCompositor == useMonitorCompositor && this.excludeCompositorFromCapture == excludeCompositorFromCapture)
            return;
        this.preferSdrGamma = preferSdrGamma;
        Volatile.Write(ref this.allowDesktopColorTransform, allowDesktopColorTransform);
        this.excludeCompositorFromCapture = excludeCompositorFromCapture;
        this.useMonitorCompositor = useMonitorCompositor;
        ConfigureCompositor();
        if (inventoryError is not null)
            throw inventoryError;
        Reconcile(throwOnError: true);
    });

    private void ConfigureCompositor()
    {
        bool enabled = CompositorAllowed;
        compositorAccessibilityInactive = enabled && matrixNative?.WindowedAccessibilityInactive() == true;
        if (enabled && compositor is null)
        {
            compositor = new MonitorColorOutput(excludeCompositorFromCapture);
            compositor.RefreshFailed += ScheduleRefresh;
        }
        else if (enabled)
        {
            compositor!.ConfigureCaptureExclusion(excludeCompositorFromCapture);
        }
        else if (!enabled)
        {
            foreach (string source in compositors.Keys.ToArray())
                CloseCompositor(source);
        }
    }

    public void SetDesktopAvailable(bool available) => Invoke(() =>
    {
        if (desktopAvailable == available)
            return;
        desktopAvailable = available;
        if (available)
            Refresh();
        else
            Reconcile(throwOnError: false);
    });

    private void Invoke(Action? operation = null, IReadOnlyList<DisplayEffect>? effects = null)
    {
        TaskCompletionSource completion;
        lock (submission)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (stopped.Task.IsCompleted)
                throw new InvalidOperationException("The Windows display output thread stopped.");

            var previous = Volatile.Read(ref applied);
            if (!applying && requests.Count == 0 && previous is not null && effects is not null &&
                SameEffects(effects, previous))
                return;

            if (effects is not null)
            {
                var next = effects.ToArray();
                operation = () =>
                {
                    desired = next;
                    if (inventoryError is not null)
                        throw inventoryError;
                    Reconcile(throwOnError: true);
                };
            }
            // The native message pump cannot dequeue while this lock is held.
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!PostMessage(watcher, Dispatch))
                throw NativeError("PostMessage");
            requests.Enqueue(new(operation!, completion));
        }

        var completed = Task.WhenAny(completion.Task, stopped.Task).GetAwaiter().GetResult();
        if (completed == stopped.Task)
            throw new InvalidOperationException("The Windows display output thread stopped.");
        completion.Task.GetAwaiter().GetResult();
    }

    private static bool SameEffects(IReadOnlyList<DisplayEffect> effects, DisplayEffect[] previous)
    {
        if (effects.Count != previous.Length)
            return false;
        for (int i = 0; i < previous.Length; i++)
        {
            if (effects[i] != previous[i])
                return false;
        }
        return true;
    }

    public void Dispose()
    {
        lock (submission)
        {
            if (!disposed)
            {
                if (!stopped.Task.IsCompleted && !PostMessage(watcher, Stop))
                    throw NativeError("PostMessage");
                disposed = true;
            }
        }
        thread.Join();
    }

    private void Run()
    {
        bool registered = false;
        try
        {
            if (SetThreadDpiAwarenessContext(-4) == 0)
                throw NativeError("SetThreadDpiAwarenessContext");
            instance = GetModuleHandle(0);
            var registration = new WindowClass { Procedure = procedure, Instance = instance, Name = windowClass };
            registered = RegisterClass(in registration) != 0;
            if (!registered)
                throw NativeError("RegisterClass");
            watcher = CreateWindowEx(0, windowClass, "Redlight display notifications", Popup, 0, 0, 0, 0,
                0, 0, instance, 0);
            if (watcher == 0)
                throw NativeError("CreateWindowEx");

            gamma = new NativeGammaOutput();
            gammaSources.UnionWith(gamma.Recover());
            matrixNative = new WindowsDesktopColorTransform();
            matrix = new DesktopColorTransform(matrixNative, DesktopMatrixRecovery.ForCurrentSession());
            ConfigureCompositor();
            using var profileWatcher = profiles.WatchChanges(() => PostMessage(watcher, ProfilesChanged));
            Refresh();
            ready.SetResult();
            while (true)
            {
                int result = GetMessage(out var message, 0, 0, 0);
                if (result == 0)
                    break;
                if (result == -1)
                    throw NativeError("GetMessage");
                DispatchMessage(in message);
            }
        }
        catch (Exception error)
        {
            if (!ready.TrySetException(error))
                System.Diagnostics.Trace.TraceError(error.ToString());
        }
        finally
        {
            StopWindowOrderWatch();
            foreach (string key in overlays.Keys.ToArray())
                Close(key);
            gpuTint?.Dispose();
            ShutdownNativeBackends();
            if (watcher != 0)
                DestroyWindow(watcher);
            if (registered)
                UnregisterClass(windowClass, instance);
            Volatile.Write(ref reports, Array.Empty<DisplayOutputReport>());
            stopped.TrySetResult();
            lock (submission)
                requests.Clear();
        }
    }

    private void ShutdownNativeBackends()
    {
        var errors = new List<string>();
        foreach (string source in compositors.Keys.ToArray())
        {
            try { CloseCompositor(source); }
            catch (Exception error) { errors.Add(error.Message); }
        }
        try
        {
            if (matrix?.HasPendingRecovery == true)
                errors.Add(matrix.Error ?? "Redlight could not recover the previous desktop color transform.");
            matrix?.Dispose();
            if (matrix?.Error is { } error)
                errors.Add(error);
        }
        catch (Exception error) { errors.Add(error.Message); }
        try { compositor?.Dispose(); }
        catch (Exception error) { errors.Add(error.Message); }
        try
        {
            if (gamma is not null)
            {
                foreach (string source in gammaSources)
                {
                    if (!gamma.Restore(source, out var detail))
                        errors.Add(detail);
                }
            }
        }
        catch (Exception error) { errors.Add(error.Message); }
        finally
        {
            try { gamma?.Dispose(); }
            catch (Exception error) { errors.Add(error.Message); }
        }
        if (errors.Count != 0)
            Volatile.Write(ref cleanupError, string.Join(" ", errors.Distinct(StringComparer.Ordinal)));
    }

    private nint WindowProc(nint window, uint message, nuint wParam, nint lParam)
    {
        if (window == watcher)
        {
            switch (message)
            {
                case Dispatch:
                    OutputRequest? request;
                    lock (submission)
                        applying = requests.TryDequeue(out request);
                    if (request is not null)
                        RunRequest(request);
                    return 0;
                case Stop:
                    PostQuitMessage(0);
                    return 0;
                case CheckWindowOrder:
                    checkOrderPending = false;
                    RestoreWindowOrder();
                    return 0;
                case ProfilesChanged:
                    profiles.Invalidate();
                    ScheduleRefresh();
                    return 0;
                case RefreshDisplays:
                    refreshPending = false;
                    try { Refresh(); }
                    catch (Exception error)
                    {
                        System.Diagnostics.Trace.TraceError(error.ToString());
                        Volatile.Write(ref applied, null);
                    }
                    return 0;
                case WmTimer when wParam == OrderRetryTimerId:
                    if (orderRetryTimer)
                        UpdateWindowOrderWatch();
                    return 0;
                case WmTimer when wParam == 1:
                    if (nativeWatch)
                        ScheduleRefresh();
                    return 0;
                case WmPowerBroadcast when wParam == 4: // PBT_APMSUSPEND
                    suspended = true;
                    try
                    {
                        Reconcile(throwOnError: false);
                    }
                    catch (Exception error)
                    {
                        System.Diagnostics.Trace.TraceError(error.ToString());
                    }
                    return 1;
                case WmPowerBroadcast when wParam == 18: // PBT_APMRESUMEAUTOMATIC
                    suspended = false;
                    ScheduleRefresh();
                    return 1;
                case WmDeviceChange when wParam == 7: // DBT_DEVNODES_CHANGED
                case WmDisplayChange:
                case WmDwmCompositionChanged:
                case WmSettingChange:
                    ScheduleRefresh();
                    break;
            }
        }
        else
        {
            switch (message)
            {
                case WmDpiChanged:
                    ScheduleRefresh();
                    return 0;
                case WmEraseBackground:
                    return 1;
                case WmMouseActivate:
                    return 3; // MA_NOACTIVATE
                case WmNcHitTest when surfaces.TryGetValue(window, out var overlay) && overlay.Gpu:
                    return -1; // HTTRANSPARENT
                case WmPaint when surfaces.TryGetValue(window, out var overlay) && overlay.Gpu:
                    ValidateRect(window, 0);
                    if (gpuTintFailure is null && gpuTint?.IsValid() == false)
                        DisableGpuTint("Windows lost the DirectComposition tint device.");
                    return 0;
                case WmPaint when surfaces.TryGetValue(window, out var overlay):
                    PaintOverlay(overlay);
                    return 0;
            }
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    private void UpdateWindowOrderWatch()
    {
        if (overlays.Count == 0 && compositors.Count == 0)
        {
            StopWindowOrderWatch();
            return;
        }
        if (foregroundOrderHook != 0 && objectOrderHook != 0)
            return;

        // Skip only our rendering thread. The HUD runs on the services thread.
        const uint skipOwnThread = 1;
        if (foregroundOrderHook == 0)
            foregroundOrderHook = SetWinEventHook(3, 3, 0, orderProcedure, 0, 0, skipOwnThread);
        if (objectOrderHook == 0)
            objectOrderHook = SetWinEventHook(0x8002, 0x8004, 0, orderProcedure, 0, 0, skipOwnThread);
        if (foregroundOrderHook == 0 || objectOrderHook == 0)
        {
            if (!orderRetryTimer)
                orderRetryTimer = SetTimer(watcher, OrderRetryTimerId, 2000, 0) != 0;
        }
        else if (orderRetryTimer)
        {
            KillTimer(watcher, OrderRetryTimerId);
            orderRetryTimer = false;
        }
        if (!checkOrderPending)
            checkOrderPending = PostMessage(watcher, CheckWindowOrder);
    }

    private void StopWindowOrderWatch()
    {
        if (foregroundOrderHook != 0)
            UnhookWinEvent(foregroundOrderHook);
        if (objectOrderHook != 0)
            UnhookWinEvent(objectOrderHook);
        foregroundOrderHook = objectOrderHook = 0;
        if (orderRetryTimer)
        {
            KillTimer(watcher, OrderRetryTimerId);
            orderRetryTimer = false;
        }
    }

    private void OnWindowOrderChanged(nint hook, uint eventId, nint window, int objectId,
        int childId, uint threadId, uint time)
    {
        if (checkOrderPending || (overlays.Count == 0 && compositors.Count == 0) ||
            window == 0 || childId != 0 || eventId == 0x8003) // EVENT_OBJECT_HIDE
            return;
        // Reordering top-level children can be reported on the desktop's client object.
        if (window != GetDesktopWindow() && (objectId != 0 || GetAncestor(window, 2) != window))
            return;
        checkOrderPending = PostMessage(watcher, CheckWindowOrder);
    }

    private void RestoreWindowOrder()
    {
        filterHandles.Clear();
        foreach (var overlay in overlays.Values)
            filterHandles.Add(overlay.Handle);
        foreach (string source in compositors.Keys)
        {
            if (compositor?.GetSurfaceWindow(source) is { } handle && handle != 0)
                filterHandles.Add(handle);
        }
        foreach (nint filter in filterHandles)
        {
            // A topmost window on another monitor can move here without changing its Z-order.
            inspectedWindows.Clear();
            for (nint above = GetWindow(filter, 3); above != 0 && inspectedWindows.Add(above); above = GetWindow(above, 3))
            {
                if (filterHandles.Contains(above) || !IsWindowVisible(above))
                    continue;
                const uint noSizeMoveActivateOwner = 0x0213;
                SetWindowPos(filter, Topmost, 0, 0, 0, 0, noSizeMoveActivateOwner);
                break;
            }
        }
    }

    private void ScheduleRefresh()
    {
        if (!refreshPending && watcher != 0)
            refreshPending = PostMessage(watcher, RefreshDisplays);
    }

    private void RunRequest(OutputRequest request)
    {
        Exception? failure = null;
        try { request.Work(); }
        catch (Exception error) { failure = error; }
        lock (submission)
            applying = false;
        if (failure is null)
            request.Completion.SetResult();
        else
            request.Completion.SetException(failure);
    }

    private void Refresh()
    {
        Screen[] discovered;
        try
        {
            discovered = EnumerateScreens();
            inventoryError = null;
        }
        catch (Win32Exception error)
        {
            inventoryError = error;
            Volatile.Write(ref applied, null);
            foreach (string key in overlays.Keys.ToArray())
                Close(key);
            foreach (string source in compositors.Keys.ToArray())
                CloseCompositor(source);
            StopWindowOrderWatch();
            Volatile.Write(ref compositorAvailable, false);
            matrix?.Apply([], []);
            foreach (string source in gammaSources)
                gamma?.Restore(source, out _);
            Volatile.Write(ref reports, Array.AsReadOnly(screens.Select(screen =>
                Report(screen, "error", error.Message)).ToArray()));
            return;
        }

        bool inventoryChanged = !discovered.SequenceEqual(screens);
        Volatile.Write(ref matrixAvailable, matrix?.Available == true);
        compositorAccessibilityInactive = CompositorAllowed && matrixNative?.WindowedAccessibilityInactive() == true;
        if (inventoryChanged)
        {
            foreach (string key in overlays.Keys.ToArray())
            {
                if (!discovered.Any(screen => screen.Descriptor.Key == key && !screen.Shared &&
                    screen.Bounds == overlays[key].Bounds))
                    Close(key);
            }
            foreach (string source in compositors.Keys.ToArray())
            {
                if (!discovered.Any(screen => screen.Source == source && !screen.Shared && screen.Sdr &&
                    screen.Bounds == compositors[source]))
                    CloseCompositor(source);
            }
        }
        screens = discovered;
        if (inventoryChanged)
            Volatile.Write(ref displays, Array.AsReadOnly(screens.Select(screen => screen.Descriptor).ToArray()));
        Reconcile(throwOnError: false);
        if (inventoryChanged && DisplaysChanged is { } notify)
        {
            // Engine callbacks may call Apply while handling a display change.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                foreach (Action listener in notify.GetInvocationList())
                {
                    try { listener(); }
                    catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
                }
            });
        }
    }

    private Screen[] EnumerateScreens()
    {
        var output = new List<Screen>();
        var configured = DisplayConfiguration.ActiveOutputs();
        Win32Exception? callbackError = null;
        MonitorProcedure callback = (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info))
            {
                callbackError = NativeError("GetMonitorInfo");
                return 0;
            }

            var active = new List<DisplayDevice>();
            for (uint index = 0; ; index++)
            {
                var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(info.Source, index, ref device, 1))
                    break;
                if ((device.Flags & 1) != 0)
                    active.Add(device);
            }
            var targets = configured.GetValueOrDefault(info.Source);
            bool shared = targets is { Count: > 1 } || active.Count > 1;
            var target = targets is { Count: 1 } ? targets[0] : null;
            string? monitorPath = target?.MonitorPath;
            if (string.IsNullOrWhiteSpace(monitorPath) && active.Count == 1)
                monitorPath = active[0].Interface;
            string key = !shared && !string.IsNullOrWhiteSpace(monitorPath)
                ? "windows:monitor:" + monitorPath.ToUpperInvariant()
                : "windows:source:" + info.Source.ToUpperInvariant();
            string name = target?.FriendlyName ?? "";
            if (string.IsNullOrWhiteSpace(name))
                name = active.Count == 1 && !string.IsNullOrWhiteSpace(active[0].Description)
                    ? active[0].Description : info.Source;
            // Profile IO occurs after enumeration, outside of the unmanaged monitor callback.
            var descriptor = new DisplayDescriptor(key, name, (info.Flags & 1) != 0)
            {
                InternalPanel = shared ? null : target?.InternalPanel
            };
            output.Add(new Screen(descriptor, info.Source, info.Bounds, shared, target?.Sdr == true));
            return 1;
        };

        if (!EnumDisplayMonitors(0, 0, callback, 0))
            throw callbackError ?? NativeError("EnumDisplayMonitors");

        // A shared or overlapping desktop region cannot display independent effects.
        var classified = output.Select(screen => screen with
        {
            Shared = screen.Shared || output.Any(other => !ReferenceEquals(screen, other) &&
                (Overlap(screen.Bounds, other.Bounds) || screen.Descriptor.Key == other.Descriptor.Key))
        }).ToArray();
        var scales = profiles.GetForDisplays(classified.Where(screen => !screen.Shared).Select(screen => screen.Source));
        return classified.Select(screen =>
            {
                var scale = screen.Shared ? null : scales.GetValueOrDefault(screen.Source);
                return scale is null ? screen : screen with
                {
                    Descriptor = screen.Descriptor with { Kelvins = scale.Kelvins, KelvinSource = scale.Source }
                };
            })
            .DistinctBy(screen => screen.Descriptor.Key)
            .OrderByDescending(screen => screen.Descriptor.Primary)
            .ThenBy(screen => screen.Descriptor.Key, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool Overlap(Rect first, Rect second) =>
        first.Left < second.Right && second.Left < first.Right &&
        first.Top < second.Bottom && second.Top < first.Bottom;

    private void Reconcile(bool throwOnError)
    {
        Volatile.Write(ref applied, null);
        var updated = new List<DisplayOutputReport>(screens.Length);
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keptCompositors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Win32Exception? failure = null;
        var effective = suspended || !desktopAvailable ? [] : desired;
        var effects = effective.DistinctBy(effect => effect.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(effect => effect.Key, StringComparer.OrdinalIgnoreCase);
        bool wantsMatrix = allowDesktopColorTransform &&
            effective.Any(effect => !ColorTransformDemand.For(effect).IsNeutral);
        bool matrixUniform = wantsMatrix && screens.Length == effective.Length &&
            effective.Select(ColorTransformDemand.For).Distinct().Count() == 1;
        string[] displayKeys = screens.Select(screen => screen.Descriptor.Key).ToArray();
        bool recoveredMatrix = !desktopAvailable || suspended || matrix!.Recover(displayKeys);
        var gammaRestoreErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gammaEligible = screens.Where(screen => recoveredMatrix && !matrixUniform && preferSdrGamma && !screen.Shared &&
                CanUseGamma(effects.GetValueOrDefault(screen.Descriptor.Key)))
            .Select(screen => screen.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string source in gammaSources.ToArray())
        {
            if (!gammaEligible.Contains(source) && !gamma!.Restore(source, out string detail))
                gammaRestoreErrors[source] = detail;
            if (!gamma!.HasRetainedLease(source))
                gammaSources.Remove(source);
        }

        // Restore the previous backend before another global/native path can take ownership.
        if (recoveredMatrix && matrixUniform && gammaRestoreErrors.Count == 0)
            matrix!.Apply(effective, displayKeys);
        else if (matrix!.HasPendingRestore)
            matrix.Apply([], displayKeys);
        bool matrixActive = matrix.IsActive;
        bool matrixRestorePending = !recoveredMatrix || (matrix.HasPendingRestore && !matrixActive);
        string? matrixError = !recoveredMatrix ? matrix.Error : wantsMatrix && !matrixUniform
            ? "The desktop-wide transform requires matching settings on every active display."
            : matrixUniform && gammaRestoreErrors.Count != 0
                ? "The previous SDR gamma ramp could not be restored."
                : matrix.Error;
        string? compositorUnavailable = !CompositorAllowed || compositor is null
            ? null
            : compositor.AvailabilityDetail ??
                (compositorAccessibilityInactive ? null : "The per-display compositor requires an active local desktop without Windows accessibility transforms.");
        bool compositorReady = CompositorAllowed && desktopAvailable && !suspended &&
            compositor is not null && compositorUnavailable is null;

        foreach (var screen in screens)
        {
            string key = screen.Descriptor.Key;
            var effect = effects.GetValueOrDefault(key);
            if (screen.Shared)
            {
                updated.Add(Report(screen, "unsupported", "Multiple outputs share these desktop coordinates."));
                continue;
            }

            var tint = effect is null ? default : OverlayTint.For(effect);
            bool canComposite = recoveredMatrix && compositorReady && screen.Sdr && !matrix.HasPendingRestore && !matrixActive;
            string? gammaDetail = gammaRestoreErrors.GetValueOrDefault(screen.Source);
            if (gammaDetail is null && effect is not null && !matrix.HasPendingRestore && gammaEligible.Contains(screen.Source))
            {
                var gammaEffect = effect.Enabled ? effect : effect with { Enabled = true, Color = 100, Whitepoint = 100 };
                bool success = gamma!.TryApply(screen.Source, gammaEffect, out gammaDetail);
                if (gamma.HasRetainedLease(screen.Source))
                    gammaSources.Add(screen.Source);
                else
                    gammaSources.Remove(screen.Source);
                if (success)
                {
                    updated.Add(new(key, "active", GammaBackend, true, true, canComposite, effect.Inverted || canComposite,
                        gammaDetail + " Hardware optical output has not been measured."));
                    continue;
                }
            }
            if (gamma!.HasPendingRestore(screen.Source))
            {
                updated.Add(new(key, "error", GammaBackend, true, true, false, false,
                    gammaDetail ?? "The previous gamma ramp could not be restored."));
                continue;
            }

            bool wantsCompositor = effect is not null && (useMonitorCompositor == true
                ? MonitorColorMatrix.IsNeeded(effect)
                : effect.Inverted || effect is { Enabled: true, Saturation: < 100 });
            string? compositorDetail = CompositorAllowed && wantsCompositor && compositor is not null
                ? !screen.Sdr ? "Windows did not confirm an SDR target." : compositorUnavailable
                : null;
            if (canComposite && wantsCompositor && effect is not null)
            {
                Close(key);
                Rect bounds = screen.Bounds;
                if (compositor!.TryApply(screen.Source, bounds.Left, bounds.Top, bounds.Width, bounds.Height, effect,
                    out compositorDetail))
                {
                    compositors[screen.Source] = bounds;
                    keptCompositors.Add(screen.Source);
                    if (gammaDetail is not null)
                        compositorDetail += " SDR gamma fallback. " + gammaDetail;
                    if (wantsMatrix && matrixError is not null)
                        compositorDetail += " " + matrixError;
                    updated.Add(new(key, compositor.HasCaptureError(screen.Source) ? "partial" : "active",
                        CompositorBackend, true, true, true, true, compositorDetail));
                    continue;
                }
                canComposite = false;
            }
            CloseCompositor(screen.Source);

            bool invert = !matrixActive && effect?.Inverted == true;
            bool saturation = !matrixActive && effect is { Enabled: true, Saturation: < 100 };
            string? unsupported = (invert, saturation) switch
            {
                (true, true) => "Per-display inversion and saturation are unavailable.",
                (true, false) => "Per-display inversion is unavailable.",
                (false, true) => "Per-display saturation is unavailable.",
                _ => null
            };
            if ((wantsMatrix || matrixRestorePending) && matrixError is not null)
                unsupported = matrixError;
            string? reportDetail = unsupported;
            if (!string.IsNullOrEmpty(gammaDetail))
                reportDetail = (reportDetail is null ? "" : reportDetail + " ") + "SDR gamma fallback. " + gammaDetail;
            if (compositorDetail is not null)
                reportDetail = (reportDetail is null ? "" : reportDetail + " ") + "Per-display compositor fallback. " + compositorDetail;
            if (tint.Alpha == 0)
            {
                string state = matrixRestorePending ? "error" : matrixActive ? "active" :
                    unsupported is null ? "inactive" : "unsupported";
                string detail = reportDetail ?? (matrixActive
                    ? "Verified desktop-wide color effect readback."
                    : suspended || !desktopAvailable
                        ? "Display effects are suspended while the Windows desktop is unavailable."
                        : "No tint is active.");
                updated.Add(Report(screen, state, detail,
                    matrixActive ? MatrixBackend : useMonitorCompositor == true && canComposite ? CompositorBackend : Backend,
                    canComposite));
                continue;
            }

            try
            {
                string? captureError = Show(screen, tint, out string tintBackend);
                if (gpuTintFailure is { } fallback && tintBackend == Backend)
                    reportDetail = (reportDetail is null ? "" : reportDetail + " ") + "DirectComposition tint fallback. " + fallback;
                if (captureError is not null)
                    reportDetail = reportDetail is null ? captureError : reportDetail + " " + captureError;
                kept.Add(key);
                string detail = reportDetail ?? (matrixActive
                    ? "Composited tint and dimming with verified desktop-wide color effect readback."
                    : "Composited tint and dimming. Tone curve and capture behavior may differ from hardware output.");
                if (tintBackend == GpuTintBackend)
                    detail += " DXGI adapter " + gpuTint!.Adapter + ".";
                updated.Add(Report(screen, matrixRestorePending ? "error" : unsupported is null && captureError is null ? "active" : "partial",
                    detail, matrixActive ? tintBackend + " + " + MatrixBackend : tintBackend, canComposite));
            }
            catch (Win32Exception error)
            {
                Close(key);
                failure ??= error;
                updated.Add(Report(screen, "error", error.Message));
            }
        }
        foreach (var (source, detail) in gammaRestoreErrors)
        {
            if (!screens.Any(screen => screen.Source == source))
                updated.Add(new("windows:source:" + source.ToUpperInvariant(), "error", GammaBackend,
                    false, false, false, false, detail));
        }

        foreach (string key in overlays.Keys.ToArray())
        {
            if (!kept.Contains(key))
                Close(key);
        }
        foreach (string source in compositors.Keys.ToArray())
        {
            if (!keptCompositors.Contains(source))
                CloseCompositor(source);
        }
        if (gpuTintFailure is not null && !overlays.Values.Any(overlay => overlay.Gpu))
        {
            gpuTint?.Dispose();
            gpuTint = null;
        }
        UpdateWindowOrderWatch();
        Volatile.Write(ref compositorAvailable, updated.Any(report => report.SupportsSaturation));
        Volatile.Write(ref reports, Array.AsReadOnly(updated.ToArray()));
        bool watch = !suspended && desktopAvailable &&
            (matrix.HasPendingRestore || matrix.HasPendingRecovery || gammaSources.Any(gamma!.HasPendingRestore));
        if (watch && !nativeWatch)
            nativeWatch = SetTimer(watcher, 1, 2000, 0) != 0;
        else if (!watch && nativeWatch)
        {
            KillTimer(watcher, 1);
            nativeWatch = false;
        }
        if (failure is null)
            Volatile.Write(ref applied, desired);
        if (throwOnError && failure is not null)
            throw failure;
    }

    private static bool CanUseGamma(DisplayEffect? effect) => effect is not null &&
        (!effect.Enabled || effect.Saturation >= 100) &&
        (effect.Inverted || (effect.Enabled && (effect.Color < 100 || effect.Whitepoint < 100)));

    private static DisplayOutputReport Report(Screen screen, string state, string detail,
        string backend = Backend, bool canComposite = false) =>
        new(screen.Descriptor.Key, state, backend, !screen.Shared, !screen.Shared, canComposite, canComposite, detail);

    private void CloseCompositor(string source)
    {
        if (compositors.Remove(source))
            compositor!.Close(source);
    }

    private string? Show(Screen screen, OverlayTint tint, out string backend)
    {
        string key = screen.Descriptor.Key;
        bool useGpu = CompositorAllowed && gpuTintFailure is null && (createTestTint is not null ||
            (gpuTintEnabled && screen.Sdr && GetSystemMetrics(SmRemoteSession) == 0 && GetSystemMetrics(SmRemoteControl) == 0));
        if (overlays.TryGetValue(key, out var existing) && existing.Gpu != useGpu)
            Close(key);

        if (useGpu)
        {
            try
            {
                gpuTint ??= createTestTint?.Invoke() ?? new DirectCompositionTint();
                string? captureError = PresentTint(screen, tint, useGpu: true);
                if (captureError is null)
                {
                    backend = GpuTintBackend;
                    return null;
                }
                DisableGpuTint(captureError);
            }
            catch (Exception error) when (error is COMException or Win32Exception or DllNotFoundException or EntryPointNotFoundException)
            {
                DisableGpuTint(error.Message);
            }
            Close(key);
        }

        backend = Backend;
        return PresentTint(screen, tint, useGpu: false);
    }

    private void DisableGpuTint(string detail)
    {
        gpuTintFailure = detail;
        System.Diagnostics.Trace.TraceWarning("DirectComposition tint fallback. " + detail);
        ScheduleRefresh();
    }

    private string? PresentTint(Screen screen, OverlayTint tint, bool useGpu)
    {
        string key = screen.Descriptor.Key;
        Rect bounds = screen.Bounds;
        bool created = !overlays.TryGetValue(key, out var overlay);
        if (overlay is null)
        {
            uint style = OverlayStyle | (useGpu ? NoRedirectionBitmap : 0);
            nint handle = CreateWindowEx(style, windowClass, "Redlight display tint", Popup,
                bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0, 0, instance, 0);
            if (handle == 0)
                throw NativeError("CreateWindowEx");
            overlay = new Overlay(handle, useGpu);
            overlays.Add(key, overlay);
            surfaces.Add(handle, overlay);
        }

        bool moved = created || overlay.Bounds != bounds;
        bool recolored = created || overlay.Tint.ColorRef != tint.ColorRef;
        bool alphaChanged = created || overlay.Tint.Alpha != tint.Alpha;
        if ((created || (!useGpu && alphaChanged)) &&
            !SetLayeredWindowAttributes(overlay.Handle, 0, useGpu ? byte.MaxValue : tint.Alpha, 2))
            throw NativeError("SetLayeredWindowAttributes");

        if (overlay.RequestedExclusion != excludeCompositorFromCapture)
        {
            overlay.CaptureError = WindowCapturePreference.Apply(overlay.Handle, excludeCompositorFromCapture);
            overlay.RequestedExclusion = excludeCompositorFromCapture;
        }

        if (useGpu)
        {
            if (overlay.CaptureError is not null)
                return overlay.CaptureError;
            overlay.Composition ??= gpuTint!.Create(overlay.Handle);
            overlay.Composition.Update(bounds, tint, moved, recolored, alphaChanged);
        }
        overlay.Tint = tint;
        overlay.Bounds = bounds;
        if (moved && !SetWindowPos(overlay.Handle, Topmost, bounds.Left, bounds.Top,
            bounds.Width, bounds.Height, ShowWithoutActivating))
            throw NativeError("SetWindowPos");

        if (!useGpu && (moved || recolored))
        {
            InvalidateRect(overlay.Handle, 0, false);
            UpdateWindow(overlay.Handle);
        }
        return overlay.CaptureError;
    }

    private static void PaintOverlay(Overlay overlay)
    {
        nint dc = BeginPaint(overlay.Handle, out var paint);
        if (dc != 0)
        {
            SetDCBrushColor(dc, overlay.Tint.ColorRef);
            FillRect(dc, in paint.UpdateRect, GetStockObject(18)); // DC_BRUSH
        }
        EndPaint(overlay.Handle, in paint);
    }

    private void Close(string key)
    {
        if (!overlays.Remove(key, out var overlay))
            return;
        surfaces.Remove(overlay.Handle);
        DestroyWindow(overlay.Handle);
        overlay.Composition?.Dispose();
    }

    private static Win32Exception NativeError(string operation)
    {
        int code = Marshal.GetLastPInvokeError();
        return new Win32Exception(code, $"{operation} failed (Win32 {code}).");
    }
}
