using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Redlight.Colorimetry;
using Redlight.Engine;
using Redlight.MonitorEffects;
using static Redlight.Output.NativeMethods;

namespace Redlight.Output;

public sealed record DisplayOutputReport(string Key, string State, string Backend, bool SupportsColor,
    bool SupportsWhitepoint, bool SupportsSaturation, bool SupportsInvert, string Detail,
    string DisplayMode = "unknown", string? ProfileState = null);

[SupportedOSPlatform("windows10.0.15063")]
public sealed class WindowsDisplayOutput : IDisplayOutput
{
    private const string Backend = "Win32 layered overlay";
    internal const string GpuTintBackend = "DirectComposition tint overlay";
    internal const string HdrTintBackend = "DirectComposition HDR tint overlay";
    private const string GpuTintOverride = "REDLIGHT_WINDOWS_GPU_TINT";
    internal const string HdrProfileBackend = "Windows HDR calibration profile";
    private const string GammaBackend = "Windows SDR gamma ramp";
    private const string MatrixBackend = "Windows desktop-wide color transform";
    private const string CompositorBackend = "Windows per-display compositor";
    private const string MatrixOptIn = "REDLIGHT_WINDOWS_DESKTOP_TRANSFORM";
    private const string ForceLayeredOverlay = "REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY";
    private readonly object submission = new();
    private readonly Queue<OutputRequest> requests = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread thread;
    private readonly string windowClass = $"Redlight.Output.{Guid.NewGuid():N}";
    private readonly WindowProcedure procedure;
    private readonly WinEventProcedure orderProcedure;
    private nint foregroundOrderHook, objectOrderHook, windowLocationHook;
    private bool checkOrderPending, orderRetryTimer;
    private const uint ObjectLocationChanged = 0x800B;
    private const nuint OrderRetryTimerId = 2;
    private const nuint HdrUpdateTimerId = 3;
    private const nuint SettingsTimerId = 4;
    private const nuint OrderCheckTimerId = 5;
    private const uint NativeWatchMilliseconds = 2000;
    private const int HdrUpdateDelayMilliseconds = 300;
    private const int HdrFailureRetryMilliseconds = 5000;
    private readonly HashSet<nint> filterHandles = new();
    private readonly HashSet<nint> inspectedWindows = new();
    private readonly Dictionary<string, Overlay> overlays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, Overlay> surfaces = new();
    private readonly HashSet<string> gammaSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly DisplayColorProfiles profiles = new();
    private readonly Dictionary<string, HdrAvailability> hdrAvailability = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HdrApplication> hdrApplications = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HdrApplicationFailure> hdrApplicationFailures = new(StringComparer.OrdinalIgnoreCase);
    private HdrProfileSession? hdrProfiles;
    private readonly Dictionary<string, Rect> compositors = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool forceOverlay = Environment.GetEnvironmentVariable(ForceLayeredOverlay) == "1";
    private readonly Func<DirectCompositionTint>? createTestTint;
    private readonly bool gpuTintEnabled = Environment.GetEnvironmentVariable(GpuTintOverride) != "0";
    private DirectCompositionTint? gpuTint;
    private string? gpuTintFailure;
    private long gpuTintRetryAfter;
    private int gpuTintFailures;
    private long gpuTintIdleSince;
    private readonly Dictionary<string, string> gpuCaptureFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HdrApplicationFailure> hdrTintFailures = new(StringComparer.OrdinalIgnoreCase);
    private NativeGammaOutput? gamma;
    private DesktopColorTransform? matrix;
    private WindowsDesktopColorTransform? matrixNative;
    private MonitorColorOutput? compositor;
    private bool preferSdrGamma, allowDesktopColorTransform, compositorAvailable, compositorAccessibilityInactive, matrixAvailable, desktopWideAvailable;
    private bool? useMonitorCompositor;
    private bool excludeCompositorFromCapture;
    private DisplayEffect[] desired = [];
    private DisplayEffect[]? applied;
    private Screen[] screens = [];
    private string[] matrixKeys = [];
    private IReadOnlyList<DisplayDescriptor> displays = Array.Empty<DisplayDescriptor>();
    private IReadOnlyList<DisplayOutputReport> reports = Array.Empty<DisplayOutputReport>();
    private nint instance, watcher;
    private bool disposed, stopped, applying, nativeWatch, nativeRetryPending, suspended, inventoryRetryPending;
    private HashSet<string>? configuredSources;
    private int refreshPending;
    private bool profilesChanged, settingsCheckPending, watchingCompositorAccessibility;
    private bool desktopAvailable = true, displaySleeping;
    private Win32Exception? inventoryError;
    private string? cleanupError;

    private sealed record Screen(DisplayDescriptor Descriptor, string Source, Rect Bounds, bool Mirrored,
        DisplayConfiguration.Output? Target, DisplayConfiguration.ColorMode Mode, int ConfiguredTargetCount, string? MatrixKey, string? ConfiguredCloneKey,
        bool Overlapping = false,
        uint SdrWhiteLevel = 0)
    {
        internal bool Sdr => Mode == DisplayConfiguration.ColorMode.Sdr;
        internal bool Hdr => Mode == DisplayConfiguration.ColorMode.Hdr;
        internal string DisplayMode => Mode switch
        {
            DisplayConfiguration.ColorMode.Sdr => "sdr",
            DisplayConfiguration.ColorMode.AdvancedColor => "advancedColor",
            DisplayConfiguration.ColorMode.Hdr => "hdr",
            _ => "unknown"
        };
        internal string? MonitorPath => string.IsNullOrWhiteSpace(Target?.MonitorPath) ? null : Target.MonitorPath;
    }

    private sealed record HdrAvailability(HdrProfileTarget? Target, string State, string Detail, byte[]? DriverBaseline = null);
    private static readonly HdrAvailability UnavailableHdr = new(null, "unsupported", "HDR calibration is unavailable.");
    private static readonly HashSet<string> EmptySources = new(StringComparer.OrdinalIgnoreCase);
    private sealed record HdrApplication(HdrProfileTarget Target, DisplayEffect Effect, long AppliedAt, byte[]? DriverBaseline);
    private sealed record HdrApplicationFailure(string Detail, long RetryAfter);
    private readonly record struct OutputRequest(Action? Work, DisplayEffect[]? Effects, TaskCompletionSource Completion);
    private sealed class Overlay(nint handle, bool gpu, bool hdr)
    {
        internal nint Handle { get; } = handle;
        internal bool Gpu { get; } = gpu;
        internal bool Hdr { get; } = hdr;
        internal HdrTint? HdrTint { get; set; }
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
        this.preferSdrGamma = preferSdrGamma ?? (Environment.GetEnvironmentVariable(NativeGammaOutput.OptInVariable) != "0");
        this.allowDesktopColorTransform = allowDesktopColorTransform ?? (Environment.GetEnvironmentVariable(MatrixOptIn) != "0");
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
        DesktopWideColorTransform: Volatile.Read(ref desktopWideAvailable));
    public bool SupportsFastTransitions
    {
        get
        {
            var current = GetReports();
            return current.Any(report => report is { State: "active", Backend: CompositorBackend or GpuTintBackend or HdrTintBackend })
                && current.All(report => report.State == "inactive" ||
                    report is { State: "active", Backend: CompositorBackend or GpuTintBackend or HdrTintBackend });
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
        if (this.preferSdrGamma != preferSdrGamma)
        {
            gamma?.ClearRejections();
            if (preferSdrGamma && matrix?.IsActive == true)
                matrix.Apply([], matrixKeys);
        }
        this.preferSdrGamma = preferSdrGamma;
        Volatile.Write(ref this.allowDesktopColorTransform, allowDesktopColorTransform);
        this.excludeCompositorFromCapture = excludeCompositorFromCapture;
        this.useMonitorCompositor = useMonitorCompositor;
        ConfigureCompositor();
        hdrTintFailures.Clear();
        gpuCaptureFailures.Clear();
        hdrApplicationFailures.Clear();
        RefreshHdrAvailability();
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
            compositor = new MonitorColorOutput(excludeCompositorFromCapture, matrixNative!.Initialize);
            compositor.RefreshFailed += () => PostMessage(watcher, ReconcileOutputs);
        }
        else if (enabled)
        {
            compositor!.ConfigureCaptureExclusion(excludeCompositorFromCapture);
        }
        else if (!enabled)
        {
            compositor?.ClearRetryState();
            foreach (string source in compositors.Keys.ToArray())
                CloseCompositor(source);
        }
    }

    public void SetDesktopAvailable(bool available) => Invoke(() =>
    {
        if (desktopAvailable == available)
            return;
        desktopAvailable = available;
        compositor?.ClearRetryState();
        if (available)
        {
            gamma?.ClearRejections();
            Refresh();
        }
        else
            Reconcile(throwOnError: false);
    });

    public void SetDisplaySleeping(bool sleeping) => Invoke(() =>
    {
        if (displaySleeping == sleeping)
            return;
        displaySleeping = sleeping;
        compositor?.ClearRetryState();
        if (sleeping)
            ReconcileOnNotification();
        else
        {
            gamma?.ClearRejections();
            ScheduleRefresh();
        }
    });

    private void Invoke(Action? operation = null, IReadOnlyList<DisplayEffect>? effects = null)
    {
        TaskCompletionSource completion;
        lock (submission)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (stopped)
                throw new InvalidOperationException("The Windows display output thread stopped.");

            var previous = Volatile.Read(ref applied);
            if (!applying && requests.Count == 0 && previous is not null && effects is not null &&
                SameEffects(effects, previous))
                return;

            var next = effects?.ToArray();
            // The native message pump cannot dequeue while this lock is held.
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!PostMessage(watcher, Dispatch))
                throw NativeError("PostMessage");
            requests.Enqueue(new(operation, next, completion));
        }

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
                if (!stopped && !PostMessage(watcher, Stop))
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
            hdrProfiles = new HdrProfileSession();
            hdrProfiles.Recover();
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
            try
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
            }
            finally
            {
                lock (submission)
                {
                    stopped = true;
                    while (requests.TryDequeue(out var request))
                        request.Completion.SetException(new InvalidOperationException("The Windows display output thread stopped."));
                }
            }
        }
    }

    private void ShutdownNativeBackends()
    {
        var errors = new List<string>();
        try
        {
            if (hdrProfiles?.RestoreAll() == false)
                errors.Add(hdrProfiles.Error ?? "Redlight could not restore the previous HDR calibration profile.");
        }
        catch (Exception error) { errors.Add(error.Message); }
        finally
        {
            try { hdrProfiles?.Dispose(); }
            catch (Exception error) { errors.Add(error.Message); }
        }
        foreach (string source in compositors.Keys.ToArray())
        {
            try { CloseCompositor(source); }
            catch (Exception error) { errors.Add(error.Message); }
        }
        try { compositor?.Dispose(); }
        catch (Exception error) { errors.Add(error.Message); }
        try
        {
            if (matrix?.HasPendingRecovery == true)
                errors.Add(matrix.Error ?? "Redlight could not recover the previous desktop color transform.");
            matrix?.Dispose();
            if (matrix?.Error is { } error)
                errors.Add(error);
        }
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
                    OutputRequest request;
                    bool dequeued;
                    lock (submission)
                        dequeued = applying = requests.TryDequeue(out request);
                    if (dequeued)
                        RunRequest(request);
                    return 0;
                case Stop:
                    PostQuitMessage(0);
                    return 0;
                case WmTimer when wParam == OrderCheckTimerId:
                    KillTimer(watcher, OrderCheckTimerId);
                    checkOrderPending = false;
                    RestoreWindowOrder();
                    return 0;
                case ReconcileOutputs:
                    ReconcileOnNotification();
                    return 0;
                case ProfilesChanged:
                    profilesChanged = true;
                    ScheduleRefresh();
                    return 0;
                case RefreshDisplays:
                    Interlocked.Exchange(ref refreshPending, 0);
                    RunRefresh();
                    return 0;
                case WmTimer when wParam == SettingsTimerId:
                    KillTimer(watcher, SettingsTimerId);
                    settingsCheckPending = false;
                    RecheckAccessibility();
                    return 0;
                case WmTimer when wParam == OrderRetryTimerId:
                    if (orderRetryTimer)
                        UpdateWindowOrderWatch();
                    return 0;
                case WmTimer when wParam == HdrUpdateTimerId:
                    KillTimer(watcher, HdrUpdateTimerId);
                    ReconcileOnNotification();
                    return 0;
                case WmTimer when wParam == 1:
                    if (nativeWatch)
                        RunNativeWatch();
                    return 0;
                case WmEndSession when wParam != 0:
                    desktopAvailable = false;
                    try
                    {
                        foreach (string source in gammaSources)
                            gamma?.Restore(source, out _);
                    }
                    catch (Exception error)
                    {
                        System.Diagnostics.Trace.TraceError(error.ToString());
                    }
                    ReconcileOnNotification();
                    return 0;
                case WmPowerBroadcast when wParam == 4: // PBT_APMSUSPEND
                    suspended = true;
                    compositor?.ClearRetryState();
                    try
                    {
                        Reconcile(throwOnError: false);
                    }
                    catch (Exception error)
                    {
                        System.Diagnostics.Trace.TraceError(error.ToString());
                    }
                    return 1;
                case WmPowerBroadcast when wParam is 7 or 18: // PBT_APMRESUMESUSPEND / PBT_APMRESUMEAUTOMATIC
                    suspended = false;
                    gamma?.ClearRejections();
                    compositor?.ClearRetryState();
                    ScheduleRefresh();
                    return 1;
                case WmDeviceChange when wParam == 7: // DBT_DEVNODES_CHANGED
                case WmDisplayChange:
                case WmDwmCompositionChanged:
                    if ((message == WmDisplayChange || message == WmDeviceChange) && matrix?.IsActive == true &&
                        matrixNative!.TopologyError(matrixKeys) is not null)
                        matrix.Apply([], matrixKeys);
                    gamma?.ClearRejections();
                    compositor?.ClearRetryState();
                    if (gpuTint?.IsValid() == false)
                        DisableGpuTint("Windows lost the DirectComposition tint device.");
                    ScheduleRefresh();
                    break;
                case WmSettingChange:
                    if (!settingsCheckPending && ShouldCheckAccessibility)
                    {
                        settingsCheckPending = SetTimer(watcher, SettingsTimerId, 250, 0) != 0;
                        if (!settingsCheckPending)
                            RecheckAccessibility();
                    }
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
                    if (gpuTint?.IsValid() == false)
                        ScheduleRefresh();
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
        if (foregroundOrderHook != 0 && objectOrderHook != 0 && windowLocationHook != 0)
            return;

        // Skip only our rendering thread. The HUD runs on the services thread.
        const uint skipOwnThread = 1;
        if (foregroundOrderHook == 0)
            foregroundOrderHook = SetWinEventHook(3, 3, 0, orderProcedure, 0, 0, skipOwnThread);
        if (objectOrderHook == 0)
            objectOrderHook = SetWinEventHook(0x8002, 0x8004, 0, orderProcedure, 0, 0, skipOwnThread);
        if (windowLocationHook == 0)
            windowLocationHook = SetWinEventHook(ObjectLocationChanged, ObjectLocationChanged, 0, orderProcedure, 0, 0, skipOwnThread);
        if (foregroundOrderHook == 0 || objectOrderHook == 0 || windowLocationHook == 0)
        {
            if (!orderRetryTimer)
                orderRetryTimer = SetTimer(watcher, OrderRetryTimerId, 2000, 0) != 0;
        }
        else if (orderRetryTimer)
        {
            KillTimer(watcher, OrderRetryTimerId);
            orderRetryTimer = false;
        }
        ScheduleOrderCheck();
    }

    private void StopWindowOrderWatch()
    {
        if (foregroundOrderHook != 0)
            UnhookWinEvent(foregroundOrderHook);
        if (objectOrderHook != 0)
            UnhookWinEvent(objectOrderHook);
        if (windowLocationHook != 0)
            UnhookWinEvent(windowLocationHook);
        foregroundOrderHook = objectOrderHook = windowLocationHook = 0;
        if (checkOrderPending)
        {
            KillTimer(watcher, OrderCheckTimerId);
            checkOrderPending = false;
        }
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
        // A topmost window can enter the filtered area without changing its Z-order.
        const int extendedStyle = -20, topmostStyle = 0x8;
        if (eventId == ObjectLocationChanged && (objectId != 0 || (GetWindowLong(window, extendedStyle) & topmostStyle) == 0))
            return;
        // Reordering top-level children can be reported on the desktop's client object.
        if (window != GetDesktopWindow() && (objectId != 0 || GetAncestor(window, 2) != window))
            return;
        ScheduleOrderCheck();
    }

    private void ScheduleOrderCheck()
    {
        if (!checkOrderPending)
            checkOrderPending = SetTimer(watcher, OrderCheckTimerId, 100, 0) != 0;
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
            if (!GetWindowRect(filter, out Rect bounds))
                continue;
            // Only raise the filter for windows that intersect its monitor.
            inspectedWindows.Clear();
            for (nint above = GetWindow(filter, 3); above != 0 && inspectedWindows.Add(above); above = GetWindow(above, 3))
            {
                if (filterHandles.Contains(above) || !IsWindowVisible(above) ||
                    DwmGetWindowAttribute(above, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0 ||
                    !GetWindowRect(above, out Rect aboveBounds) || !Overlap(bounds, aboveBounds))
                    continue;
                const uint noSizeMoveActivateOwner = 0x0213;
                SetWindowPos(filter, Topmost, 0, 0, 0, 0, noSizeMoveActivateOwner);
                break;
            }
        }
    }

    private void ScheduleRefresh()
    {
        if (watcher == 0 || Interlocked.CompareExchange(ref refreshPending, 1, 0) != 0)
            return;
        if (!PostMessage(watcher, RefreshDisplays))
            Interlocked.Exchange(ref refreshPending, 0);
    }

    private bool MatrixAllowed => allowDesktopColorTransform && !forceOverlay && useMonitorCompositor != true;

    private bool HasMatrixDemand => MatrixAllowed && matrixAvailable &&
        desired.Any(effect => !ColorTransformDemand.For(effect).IsNeutral);

    private bool CompositorNeedsAccessibilityCheck => CompositorAllowed && desired.Any(MonitorColorMatrix.IsNeeded);

    private bool ShouldCheckAccessibility => desktopAvailable && !suspended && !displaySleeping &&
        (CompositorNeedsAccessibilityCheck || HasMatrixDemand);

    private bool AccessibilityChanged()
    {
        if (!ShouldCheckAccessibility)
            return false;

        bool changed = false;
        if (CompositorNeedsAccessibilityCheck)
        {
            bool inactive = matrixNative?.WindowedAccessibilityInactive() == true;
            changed = inactive != compositorAccessibilityInactive;
            compositorAccessibilityInactive = inactive;
            watchingCompositorAccessibility = true;
        }

        // The fullscreen path revalidates ownership and accessibility when it reconciles.
        return changed || HasMatrixDemand;
    }

    private void RecheckAccessibility()
    {
        try
        {
            if (inventoryError is null && AccessibilityChanged())
                Reconcile(throwOnError: false);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
            Volatile.Write(ref applied, null);
        }
    }

    private void RunRefresh()
    {
        try
        {
            if (gpuTint?.IsValid() == false)
                DisableGpuTint("Windows lost the DirectComposition tint device.");
            if (profilesChanged)
            {
                profilesChanged = false;
                profiles.Invalidate();
            }
            Refresh();
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
            Volatile.Write(ref applied, null);
        }
    }

    private void RunNativeWatch()
    {
        try
        {
            if (gpuTint?.IsValid() == false)
                DisableGpuTint("Windows lost the DirectComposition tint device.");
            if (inventoryError is not null || inventoryRetryPending)
            {
                Refresh();
                return;
            }
            if (RefreshChangedColorTopology())
                return;
            if (AccessibilityChanged() || nativeRetryPending || gammaSources.Count != 0 ||
                gpuTintIdleSince != 0 && gpuTint is not null ||
                hdrApplicationFailures.Values.Any(failure => Environment.TickCount64 >= failure.RetryAfter) ||
                hdrTintFailures.Values.Any(failure => Environment.TickCount64 >= failure.RetryAfter) ||
                gpuTintFailure is not null && Environment.TickCount64 >= gpuTintRetryAfter)
            {
                Reconcile(throwOnError: false);
            }
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
            Volatile.Write(ref applied, null);
        }
    }

    private bool RefreshChangedColorTopology()
    {
        var configured = DisplayConfiguration.TryActiveOutputs();
        if (!DisplayConfiguration.InventorySourcesChanged(configuredSources, configured) &&
            (configured is null || !ColorTopologyChanged(configured)))
            return false;

        // Act on the snapshot that triggered this refresh, including an incomplete inventory.
        Refresh(configured);
        return true;
    }

    private bool ColorTopologyChanged(IReadOnlyDictionary<string, List<DisplayConfiguration.Output>> configured)
    {
        // HDR switches can bypass WM_DISPLAYCHANGE when the display geometry is unchanged.
        // Poll CCD for mode and HDR reference-white changes. Profile APIs run on actual changes.
        return screens.Any(screen =>
        {
            var targets = configured.GetValueOrDefault(screen.Source);
            var target = screen.Mirrored || targets is not [var unique] ? null : unique;
            if (screen.ConfiguredTargetCount != (targets?.Count ?? 0) ||
                screen.Target != target || screen.Mode != DisplayConfiguration.SourceColorMode(targets) ||
                targets is { Count: > 1 } && screen.ConfiguredCloneKey != DisplayConfiguration.MatrixKey(targets))
                return true;
            if (target is not { Mode: DisplayConfiguration.ColorMode.Hdr, InternalPanel: not null } || screen.Mirrored || screen.Overlapping)
                return false;
            DisplayConfiguration.TryGetSdrWhiteLevel(target, out uint whiteLevel);
            return screen.SdrWhiteLevel != whiteLevel;
        });
    }

    private void ReconcileOnNotification()
    {
        if (inventoryError is not null)
            return;
        try { Reconcile(throwOnError: false); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
            Volatile.Write(ref applied, null);
        }
    }

    private void RunRequest(OutputRequest request)
    {
        Exception? failure = null;
        try
        {
            if (request.Effects is { } effects)
            {
                desired = effects;
                if (inventoryError is not null)
                    throw inventoryError;
                Reconcile(throwOnError: true);
            }
            else
                request.Work!();
        }
        catch (Exception error) { failure = error; }
        lock (submission)
            applying = false;
        if (failure is null)
            request.Completion.SetResult();
        else
            request.Completion.SetException(failure);
    }

    private void Refresh() => Refresh(DisplayConfiguration.TryActiveOutputs());

    private void Refresh(IReadOnlyDictionary<string, List<DisplayConfiguration.Output>>? configured)
    {
        Screen[] discovered;
        try
        {
            discovered = EnumerateScreens(configured);
            inventoryError = null;
            // Keep the CCD sources separate from the GDI screen list. A new source can
            // appear in a poll without changing any previous screen or its color mode.
            configuredSources = configured?.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Win32Exception error)
        {
            if (inventoryError?.Message != error.Message)
                System.Diagnostics.Trace.TraceWarning("Display inventory refresh failed. " + error.Message);
            inventoryError = error;
            UpdateNativeWatch(watch: true);
            Volatile.Write(ref applied, null);
            foreach (string key in overlays.Keys.ToArray())
                Close(key);
            foreach (string source in compositors.Keys.ToArray())
                CloseCompositor(source);
            StopWindowOrderWatch();
            Volatile.Write(ref compositorAvailable, false);
            matrix?.Apply([], []);
            hdrProfiles?.RestoreAll();
            hdrApplications.Clear();
            hdrApplicationFailures.Clear();
            foreach (string source in gammaSources)
                gamma?.Restore(source, out _);
            Volatile.Write(ref reports, Array.AsReadOnly(screens.Select(screen =>
                Report(screen, "error", error.Message)).ToArray()));
            return;
        }

        bool inventoryChanged = !discovered.SequenceEqual(screens);
        Volatile.Write(ref matrixAvailable,
            matrix?.Available == true && discovered.Length != 0 && discovered.All(screen => screen.MatrixKey is not null && !screen.Overlapping));
        compositorAccessibilityInactive = CompositorAllowed && matrixNative?.WindowedAccessibilityInactive() == true;
        if (inventoryChanged)
        {
            hdrTintFailures.Clear();
            gpuCaptureFailures.Clear();
            hdrApplicationFailures.Clear();
            foreach (string key in overlays.Keys.ToArray())
            {
                if (!discovered.Any(screen => screen.Descriptor.Key == key && !screen.Overlapping &&
                    screen.Bounds == overlays[key].Bounds && (screen.Hdr || !overlays[key].Hdr)))
                    Close(key);
            }
            foreach (string source in compositors.Keys.ToArray())
            {
                if (!discovered.Any(screen => screen.Source == source && !screen.Overlapping && screen.Sdr &&
                    screen.Bounds == compositors[source]))
                    CloseCompositor(source);
            }
        }
        screens = discovered;
        RefreshHdrAvailability();
        if (inventoryChanged)
        {
            matrixKeys = screens.Select(screen => screen.MatrixKey).OfType<string>().ToArray();
            Volatile.Write(ref displays, Array.AsReadOnly(screens.Select(screen => screen.Descriptor).ToArray()));
        }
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

    private Screen[] EnumerateScreens(IReadOnlyDictionary<string, List<DisplayConfiguration.Output>>? configured)
    {
        var output = new List<Screen>();
        inventoryRetryPending = configured is null && GetSystemMetrics(SmRemoteSession) == 0 &&
            GetSystemMetrics(SmRemoteControl) == 0;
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
            var targets = configured?.GetValueOrDefault(info.Source);
            bool mirrored = targets is { Count: > 1 } || active.Count > 1;
            var target = !mirrored && targets is [var unique] ? unique : null;
            string? monitorPath = target?.MonitorPath;
            if (string.IsNullOrWhiteSpace(monitorPath) && active.Count == 1)
                monitorPath = active[0].Interface;
            string key = !mirrored && !string.IsNullOrWhiteSpace(monitorPath)
                ? "windows:monitor:" + monitorPath.ToUpperInvariant()
                : "windows:source:" + info.Source.ToUpperInvariant();
            string name = target?.FriendlyName ?? "";
            if (string.IsNullOrWhiteSpace(name))
                name = active.Count == 1 && !string.IsNullOrWhiteSpace(active[0].Description)
                    ? active[0].Description : info.Source;
            // Profile IO occurs after enumeration, outside of the unmanaged monitor callback.
            if (mirrored)
                name += " (duplicated)";
            var descriptor = new DisplayDescriptor(key, name, (info.Flags & 1) != 0)
            {
                InternalPanel = target?.InternalPanel
            };
            output.Add(new Screen(descriptor, info.Source, info.Bounds, mirrored, target,
                DisplayConfiguration.SourceColorMode(targets), targets?.Count ?? 0,
                DisplayConfiguration.MatrixKey(targets, active.Select(device => device.Interface).ToArray()),
                targets is { Count: > 1 } ? DisplayConfiguration.MatrixKey(targets) : null));
            return 1;
        };

        if (!EnumDisplayMonitors(0, 0, callback, 0))
            throw callbackError ?? NativeError("EnumDisplayMonitors");

        // Duplicate targets share a source and receive one effect. Distinct sources
        // with intersecting desktop coordinates cannot be filtered independently.
        var sources = output.OrderByDescending(screen => screen.Descriptor.Primary)
            .DistinctBy(screen => screen.Source, StringComparer.OrdinalIgnoreCase).ToArray();
        var classified = sources.Select(screen => screen with
        {
            Overlapping = sources.Any(other => !ReferenceEquals(screen, other) &&
                (Overlap(screen.Bounds, other.Bounds) || screen.Descriptor.Key == other.Descriptor.Key))
        }).ToArray();
        var scales = profiles.GetForDisplays(classified.Where(screen => !screen.Mirrored && !screen.Overlapping)
            .Select(screen => screen.Source));
        return classified.Select(screen =>
            {
                if (!screen.Mirrored && !screen.Overlapping && screen.Target is { Mode: DisplayConfiguration.ColorMode.Hdr, InternalPanel: not null } target &&
                    DisplayConfiguration.TryGetSdrWhiteLevel(target, out uint whiteLevel))
                    screen = screen with { SdrWhiteLevel = whiteLevel };
                var scale = scales.GetValueOrDefault(screen.Source);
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

    private void RefreshHdrAvailability()
    {
        hdrAvailability.Clear();
        if (!desktopAvailable || suspended)
            return;

        foreach (var screen in screens.Where(screen => screen.Hdr && !screen.Mirrored && !screen.Overlapping))
            hdrAvailability[screen.Descriptor.Key] = ProbeHdrProfile(screen);
    }

    private HdrAvailability ProbeHdrProfile(Screen screen)
    {
        if (!CompositorAllowed)
            return new(null, "unsupported", "The layered tint setting disables the HDR calibration profile.");
        if (screen.MonitorPath is null || screen.Target is not { InternalPanel: not null } output ||
            GetSystemMetrics(SmRemoteSession) != 0 || GetSystemMetrics(SmRemoteControl) != 0)
            return new(null, "unsupported", "HDR calibration requires an independent physical display on the local desktop.");

        var bounds = screen.Bounds;
        if (DxgiDisplay.FindPq(screen.Source, bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) is not { } dxgi)
            return new(null, "unsupported", "DXGI did not confirm PQ HDR output for this display.");

        var target = DisplayConfiguration.ProfileTarget(output);
        if (!hdrProfiles!.TryGetBaseline(target, out var baseline))
            return new(null, "unsupported", hdrProfiles.Error ?? "Windows could not read the HDR calibration baseline.");

        byte[]? driverBaseline = null;
        if (baseline is null)
        {
            if (hdrProfiles.HasPendingRestore(target.MonitorPath))
            {
                if (!hdrApplications.TryGetValue(target.MonitorPath, out var previous) || previous.Target != target)
                    return new(null, "error", "Restore the previous HDR profile before reading the display’s original metadata.");
                driverBaseline = previous.DriverBaseline;
            }
            else
            {
                driverBaseline = DriverReportedHdrProfile.TryCreate(dxgi.Colors, dxgi.MinimumLuminance,
                    dxgi.PeakLuminance, dxgi.FullFrameLuminance);
            }
            baseline = driverBaseline;
        }
        if (baseline is null)
            return new(null, "missing", "Windows did not provide an HDR profile or usable HDR display metadata.");

        try { HdrColorProfile.Parse(baseline); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or NotSupportedException)
        {
            return new(null, "unsupported", "The current HDR calibration cannot be preserved. " + error.Message);
        }

        string detail = driverBaseline is null
            ? "HDR effects can use the display’s current calibration profile."
            : "HDR effects can use the display metadata reported by the graphics driver.";
        return new(target, "available", detail, driverBaseline);
    }

    private HdrAvailability GetHdrAvailability(Screen screen) =>
        desktopAvailable && !suspended
            ? hdrAvailability.GetValueOrDefault(screen.Descriptor.Key, UnavailableHdr)
            : new(null, "unsupported", "Display effects are suspended while the Windows desktop is unavailable.");

    private Dictionary<string, string> RestoreUnusedHdrProfiles(HashSet<string> retained)
    {
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in hdrProfiles!.PendingMonitors.ToArray())
        {
            if (retained.Contains(path))
                continue;
            hdrApplications.Remove(path);
            if (!hdrProfiles.Restore(path))
                errors[path] = hdrProfiles.Error ?? "Windows could not restore the previous HDR calibration profile.";
        }
        foreach (var path in hdrApplications.Keys.ToArray())
        {
            if (!retained.Contains(path))
                hdrApplications.Remove(path);
        }
        return errors;
    }

    private bool TryApplyHdrProfile(Screen screen, HdrProfileTarget target, DisplayEffect effect, out string detail)
    {
        string? renderError = null;
        var hdr = GetHdrAvailability(screen);
        string activeDetail = hdr.DriverBaseline is null
            ? "Windows verified the HDR effect profile selection using the original display calibration."
            : "Windows verified the HDR effect profile selection using display metadata reported by the graphics driver.";
        activeDetail += " Optical output and capture behavior have not been measured.";
        long now = Environment.TickCount64;
        if (hdrApplicationFailures.TryGetValue(target.MonitorPath, out var failure) && now < failure.RetryAfter)
        {
            detail = failure.Detail;
            return false;
        }

        if (hdrApplications.TryGetValue(target.MonitorPath, out var previous) && previous.Target == target)
        {
            if (previous.Effect == effect)
            {
                detail = activeDetail;
                return true;
            }
            long remaining = HdrUpdateDelayMilliseconds - (now - previous.AppliedAt);
            if (remaining > 0 && SetTimer(watcher, HdrUpdateTimerId, (uint)remaining, 0) != 0)
            {
                detail = activeDetail + " The latest adjustment is waiting for a profile update.";
                return true;
            }
        }

        Close(screen.Descriptor.Key);
        CloseCompositor(screen.Source);
        bool success = hdrProfiles!.Apply(target, baseline =>
        {
            baseline ??= hdr.DriverBaseline;
            if (baseline is null)
                return null;
            try { return HdrColorProfile.Parse(baseline).WithEffect(effect, "Redlight HDR"); }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or NotSupportedException)
            {
                renderError = error.Message;
                return null;
            }
        });
        if (success)
        {
            hdrApplicationFailures.Remove(target.MonitorPath);
            if (previous?.Effect != effect || previous.Target != target)
                hdrApplications[target.MonitorPath] = new(target, effect, Environment.TickCount64, hdr.DriverBaseline);
            detail = activeDetail;
            return true;
        }

        hdrApplications.Remove(target.MonitorPath);
        detail = renderError ?? hdrProfiles.Error ?? "Windows could not verify HDR profile activation.";
        if (hdrProfiles.HasPendingRestore(target.MonitorPath) && !hdrProfiles.Restore(target.MonitorPath) && hdrProfiles.Error is { } restoreError)
            detail += " " + restoreError;
        hdrApplicationFailures[target.MonitorPath] = new(detail, Environment.TickCount64 + HdrFailureRetryMilliseconds);
        return false;
    }

    private void Reconcile(bool throwOnError)
    {
        Volatile.Write(ref applied, null);
        var updated = new List<DisplayOutputReport>(screens.Length);
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? keptCompositors = null;
        HashSet<string>? requestedCompositors = null;
        Win32Exception? failure = null;
        bool gammaRetryPending = false;
        var effective = suspended || !desktopAvailable ? [] : desired;
        bool watchCompositor = desktopAvailable && !suspended && !displaySleeping &&
            CompositorNeedsAccessibilityCheck;
        if (watchCompositor && !watchingCompositorAccessibility)
            compositorAccessibilityInactive = matrixNative?.WindowedAccessibilityInactive() == true;
        watchingCompositorAccessibility = watchCompositor;
        var effects = new Dictionary<string, DisplayEffect>(effective.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var effect in effective)
            effects.TryAdd(effect.Key, effect);
        bool wantsMatrix = MatrixAllowed && matrixAvailable &&
            effective.Any(effect => !ColorTransformDemand.For(effect).IsNeutral);
        bool allSdr = screens.All(screen => screen.MatrixKey is not null && !screen.Overlapping);
        bool matrixUniform = wantsMatrix && allSdr && screens.Length == effective.Length &&
            screens.All(screen => effects.ContainsKey(screen.Descriptor.Key)) &&
            effective.Select(ColorTransformDemand.For).Distinct().Count() == 1;
        var activeDisplayKeys = matrixKeys;
        bool recoveredMatrix = !desktopAvailable || suspended || matrix!.Recover(activeDisplayKeys);
        long now = Environment.TickCount64;
        HashSet<string>? demandedHdrPaths = null, hdrTargets = null;
        if (CompositorAllowed)
        {
            foreach (var screen in screens)
            {
                if (!screen.Hdr || screen.Mirrored || screen.Overlapping || screen.MonitorPath is not { } path ||
                    !effects.TryGetValue(screen.Descriptor.Key, out var effect) || !MonitorColorMatrix.IsNeeded(effect))
                    continue;
                (demandedHdrPaths ??= new(StringComparer.OrdinalIgnoreCase)).Add(path);
                if (GetHdrAvailability(screen).Target is not null &&
                    (!hdrApplicationFailures.TryGetValue(path, out var hdrFailure) || hdrFailure.RetryAfter <= now))
                    (hdrTargets ??= new(StringComparer.OrdinalIgnoreCase)).Add(path);
            }
        }
        var hdrRestoreErrors = RestoreUnusedHdrProfiles(hdrTargets ?? EmptySources);
        hdrProfiles!.ResetInactive(demandedHdrPaths ?? EmptySources);
        foreach (var path in hdrApplicationFailures.Keys)
        {
            if (demandedHdrPaths?.Contains(path) != true)
                hdrApplicationFailures.Remove(path);
        }
        var gammaRestoreErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? gammaEligible = null;
        if (recoveredMatrix && !forceOverlay && preferSdrGamma && useMonitorCompositor != true)
        {
            foreach (var screen in screens)
            {
                if (!screen.Mirrored && !screen.Overlapping && screen.Sdr &&
                    (screen.MonitorPath is null || !hdrRestoreErrors.ContainsKey(screen.MonitorPath)) &&
                    CanUseGamma(effects.GetValueOrDefault(screen.Descriptor.Key)))
                    (gammaEligible ??= new(StringComparer.OrdinalIgnoreCase)).Add(screen.Source);
            }
        }

        // Prefer the calibrated hardware curve when it can render the complete request on every
        // display. If any driver declines, release all accepted ramps before trying the global matrix.
        Dictionary<string, string>? acceptedGamma = null;
        if (matrixUniform && !matrix!.HasPendingRestore && recoveredMatrix && hdrRestoreErrors.Count == 0 &&
            gammaEligible?.Count == screens.Length)
        {
            acceptedGamma = new(StringComparer.OrdinalIgnoreCase);
            foreach (var screen in screens)
            {
                if (!TryGamma(screen.Source, effects[screen.Descriptor.Key], out string detail))
                    break;
                acceptedGamma.Add(screen.Source, detail);
            }
        }
        bool useMatrix = matrixUniform && acceptedGamma?.Count != screens.Length;

        foreach (var screen in screens)
        {
            if (gammaEligible?.Contains(screen.Source) != true)
                gamma!.ClearRejection(screen.Source);
        }

        foreach (string source in gammaSources.ToArray())
        {
            if ((useMatrix || gammaEligible?.Contains(source) != true) && !gamma!.Restore(source, out string detail))
                gammaRestoreErrors[source] = detail;
            if (!gamma!.HasRetainedLease(source))
                gammaSources.Remove(source);
        }

        // Restore the previous backend before another global/native path can take ownership.
        if (recoveredMatrix && useMatrix && gammaRestoreErrors.Count == 0 && hdrRestoreErrors.Count == 0)
        {
            var matrixEffects = screens.Any(screen => screen.Mirrored)
                ? screens.Select(screen => effects[screen.Descriptor.Key] with { Key = screen.MatrixKey! }).ToArray()
                : effective;
            matrix!.Apply(matrixEffects, activeDisplayKeys);
        }
        else if (matrix!.HasPendingRestore)
            matrix.Apply([], activeDisplayKeys);
        bool matrixActive = matrix.IsActive;
        bool matrixRestorePending = !recoveredMatrix || (matrix.HasPendingRestore && !matrixActive);
        string? matrixError = !recoveredMatrix ? matrix.Error : wantsMatrix && !allSdr
            ? "The desktop-wide transform requires verified SDR targets."
            : wantsMatrix && !matrixUniform
                ? "The desktop-wide transform requires matching settings on every active display."
                : matrixUniform && (gammaRestoreErrors.Count != 0 || hdrRestoreErrors.Count != 0)
                    ? "The previous native display calibration could not be restored."
                    : matrix.Error;
        string? compositorUnavailable = !CompositorAllowed || compositor is null
            ? null
            : compositor.AvailabilityDetail ??
                (compositorAccessibilityInactive ? null : "The per-display compositor requires an active local desktop without Windows accessibility transforms.");
        bool compositorReady = CompositorAllowed && desktopAvailable && !suspended && !displaySleeping &&
            compositor is not null && compositorUnavailable is null;

        foreach (var screen in screens)
        {
            string key = screen.Descriptor.Key;
            var effect = effects.GetValueOrDefault(key);
            var hdr = GetHdrAvailability(screen);
            if (screen.MonitorPath is { } monitorPath && hdrRestoreErrors.TryGetValue(monitorPath, out string? restoreError))
            {
                updated.Add(Report(screen, "error", restoreError, HdrProfileBackend, profileState: "error", canTint: false));
                continue;
            }
            if (screen.Overlapping)
            {
                updated.Add(Report(screen, "unsupported", "Independent outputs overlap on the desktop."));
                continue;
            }

            if (screen.Hdr && hdr.Target is not null && effect is not null && MonitorColorMatrix.IsNeeded(effect) &&
                recoveredMatrix && !matrix.HasPendingRestore && !matrixActive &&
                !gammaRestoreErrors.ContainsKey(screen.Source) && !gamma!.HasPendingRestore(screen.Source))
            {
                if (TryApplyHdrProfile(screen, hdr.Target, effect, out string detail))
                {
                    updated.Add(Report(screen, "active", detail, HdrProfileBackend, true, "active"));
                    continue;
                }
                hdr = new(null, "error", detail);
                if (hdrProfiles!.HasPendingRestore(screen.MonitorPath!))
                {
                    updated.Add(Report(screen, "error", detail, HdrProfileBackend, profileState: "error", canTint: false));
                    continue;
                }
            }

            if (matrixActive || matrixRestorePending)
            {
                updated.Add(Report(screen, matrixActive ? "active" : "error", matrixActive
                    ? "Windows confirmed the desktop-wide color transform for the active SDR displays."
                    : matrix.Error ?? "Waiting for Windows to restore the desktop-wide filter.", MatrixBackend,
                    canComposite: matrixActive, canTint: matrixActive));
                continue;
            }

            var tint = effect is null ? default : OverlayTint.For(effect);
            bool canComposite = compositorReady && screen.Sdr;
            string? gammaDetail = gammaRestoreErrors.GetValueOrDefault(screen.Source);
            if (gammaDetail is null && effect is not null && !matrix.HasPendingRestore && gammaEligible?.Contains(screen.Source) == true)
            {
                bool success = !useMatrix && acceptedGamma is not null && acceptedGamma.TryGetValue(screen.Source, out gammaDetail);
                if (!success)
                    success = TryGamma(screen.Source, effect, out gammaDetail);
                if (success)
                {
                    CloseCompositor(screen.Source);
                    updated.Add(new(key, "active", GammaBackend, true, true, canComposite, effect.Inverted || canComposite,
                        gammaDetail + " Hardware optical output has not been measured.", screen.DisplayMode));
                    continue;
                }
                gammaRetryPending |= !gamma!.IsRejected(screen.Source, GammaEffect(effect));
            }
            if (gammaRestoreErrors.ContainsKey(screen.Source) || gamma!.HasPendingRestore(screen.Source))
            {
                updated.Add(new(key, "error", GammaBackend, false, false, false, false,
                    gammaDetail ?? "The previous gamma ramp could not be restored.", screen.DisplayMode));
                continue;
            }

            bool wantsCompositor = !screen.Hdr && effect is not null && (useMonitorCompositor == true
                ? MonitorColorMatrix.IsNeeded(effect)
                : effect.Inverted || effect is { Enabled: true, Saturation: < 100 } ||
                    (preferSdrGamma && effect is { Enabled: true, Color: < 100 }));
            string? compositorDetail = CompositorAllowed && wantsCompositor && compositor is not null
                ? !screen.Sdr ? "Windows did not confirm an SDR target." : compositorUnavailable
                : null;
            if (wantsCompositor && screen.Sdr && CompositorAllowed && desktopAvailable && !suspended && !displaySleeping)
                (requestedCompositors ??= new(StringComparer.OrdinalIgnoreCase)).Add(screen.Source);
            if (canComposite && wantsCompositor && effect is not null)
            {
                Rect bounds = screen.Bounds;
                if (compositor!.TryApply(screen.Source, bounds.Left, bounds.Top, bounds.Width, bounds.Height, effect,
                    out compositorDetail))
                {
                    Close(key);
                    compositors[screen.Source] = bounds;
                    (keptCompositors ??= new(StringComparer.OrdinalIgnoreCase)).Add(screen.Source);
                    if (gammaDetail is not null)
                        compositorDetail += " SDR gamma fallback. " + gammaDetail;
                    if (wantsMatrix && matrixError is not null)
                        compositorDetail += " " + matrixError;
                    compositorDetail += " " + WindowCoverageDetail;
                    if (screen.Mirrored)
                        compositorDetail += " One effect applies to every duplicate of this desktop source.";
                    updated.Add(new(key, compositor.HasCaptureError(screen.Source) ? "partial" : "active",
                        CompositorBackend, true, true, true, true, compositorDetail, screen.DisplayMode));
                    continue;
                }
                canComposite = false;
            }
            CloseCompositor(screen.Source);

            bool invert = effect?.Inverted == true;
            bool saturation = effect is { Enabled: true, Saturation: < 100 };
            string? unsupported = (invert, saturation) switch
            {
                (true, true) => "Per-display inversion and saturation are unavailable.",
                (true, false) => "Per-display inversion is unavailable.",
                (false, true) => "Per-display saturation is unavailable.",
                _ => null
            };
            if (wantsMatrix && (invert || saturation) && matrixError is not null)
                unsupported = matrixError;
            string? reportDetail = unsupported ?? (wantsMatrix && tint.Alpha > 0 ? matrixError : null);
            if (screen.Mirrored)
                reportDetail = (reportDetail is null ? "" : reportDetail + " ") + "One effect applies to every duplicate of this desktop source.";
            if (inventoryRetryPending)
                reportDetail = (reportDetail is null ? "" : reportDetail + " ") + "Windows display configuration is temporarily unavailable.";
            if (screen.Hdr && !screen.Mirrored)
                reportDetail = (reportDetail is null ? "" : reportDetail + " ") + hdr.Detail;
            if (!string.IsNullOrEmpty(gammaDetail))
                reportDetail = (reportDetail is null ? "" : reportDetail + " ") + "SDR gamma fallback. " + gammaDetail;
            if (compositorDetail is not null)
                reportDetail = (reportDetail is null ? "" : reportDetail + " ") + "Per-display compositor fallback. " + compositorDetail;
            if (tint.Alpha == 0)
            {
                string state = unsupported is null ? "inactive" : "unsupported";
                string detail = reportDetail ?? (suspended || !desktopAvailable
                        ? "Display effects are suspended while the Windows desktop is unavailable."
                        : "No tint is active.");
                updated.Add(Report(screen, state, detail,
                    hdr.Target is not null ? HdrProfileBackend :
                        useMonitorCompositor == true && canComposite ? CompositorBackend : Backend,
                    canComposite || hdr.Target is not null, screen.Hdr && !screen.Mirrored ? hdr.State : null));
                continue;
            }

            try
            {
                string? captureError = Show(screen, effect!, tint, out string tintBackend, out string? tintFallback);
                if (tintFallback is not null)
                    reportDetail = (reportDetail is null ? "" : reportDetail + " ") + tintFallback;
                if (captureError is not null)
                    reportDetail = reportDetail is null ? captureError : reportDetail + " " + captureError;
                kept.Add(key);
                string tintDetail = tintBackend == HdrTintBackend
                    ? "Composited scRGB HDR tint and dimming."
                    : screen.Mode is DisplayConfiguration.ColorMode.Hdr or DisplayConfiguration.ColorMode.AdvancedColor
                        ? "Composited layered tint and dimming. Advanced Color tone mapping may vary."
                        : "Composited tint and dimming. Tone curve and capture behavior may differ from hardware output.";
                string detail = (reportDetail is null ? tintDetail : reportDetail + " " + tintDetail) + " " + WindowCoverageDetail;
                if (effect!.Color < 100 && tint.ColorRef != 0 && tintBackend != HdrTintBackend)
                    detail += " Warm overlay tint lifts blacks and approximates the selected white point and color temperature.";
                if (tintBackend is GpuTintBackend or HdrTintBackend)
                    detail += " DXGI adapter " + gpuTint!.Adapter + ".";
                updated.Add(Report(screen, unsupported is null && captureError is null ? "active" : "partial",
                    detail, tintBackend, canComposite,
                    screen.Hdr && !screen.Mirrored ? hdr.State : null));
            }
            catch (Win32Exception error)
            {
                Close(key);
                failure ??= error;
                updated.Add(Report(screen, "error", error.Message,
                    profileState: screen.Hdr && !screen.Mirrored ? hdr.State : null, canTint: false));
            }
        }
        foreach (var (monitorPath, detail) in hdrRestoreErrors)
        {
            if (!screens.Any(screen => string.Equals(screen.MonitorPath, monitorPath, StringComparison.OrdinalIgnoreCase)))
                updated.Add(new("windows:monitor:" + monitorPath.ToUpperInvariant(), "error", HdrProfileBackend,
                    false, false, false, false, detail, ProfileState: "error"));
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
            if (keptCompositors?.Contains(source) != true)
                CloseCompositor(source);
        }
        if (overlays.Values.Any(overlay => overlay.Gpu))
            gpuTintIdleSince = 0;
        else if (gpuTint is not null)
        {
            if (gpuTintIdleSince == 0)
                gpuTintIdleSince = now;
            if (suspended || !desktopAvailable || displaySleeping || now - gpuTintIdleSince >= NativeWatchMilliseconds)
            {
                gpuTint.Dispose();
                gpuTint = null;
            }
        }
        foreach (string key in hdrTintFailures.Keys.ToArray())
        {
            if (!kept.Contains(key))
                hdrTintFailures.Remove(key);
        }
        UpdateWindowOrderWatch();
        Volatile.Write(ref desktopWideAvailable, MatrixAllowed && matrixAvailable);
        Volatile.Write(ref compositorAvailable, updated.Any(report => report.SupportsSaturation));
        if (!reports.SequenceEqual(updated))
            Volatile.Write(ref reports, Array.AsReadOnly(updated.ToArray()));
        compositor?.RetainRetryState(requestedCompositors ?? EmptySources);
        nativeRetryPending = failure is not null || gammaRetryPending || compositor?.HasPendingRetry == true || matrixRestorePending || matrix.HasPendingRecovery ||
            gammaSources.Any(gamma!.HasPendingRestore) || hdrRestoreErrors.Count != 0 ||
            hdrProfiles!.PendingMonitors.Any(path => !hdrApplications.ContainsKey(path));
        bool watch = !suspended && desktopAvailable && !displaySleeping &&
            (nativeRetryPending || gammaSources.Count != 0 || gpuTint is not null ||
                hdrApplicationFailures.Count != 0 || hdrTintFailures.Count != 0 ||
                CompositorAllowed && gpuTintFailure is not null && kept.Count != 0 ||
                ShouldCheckAccessibility);
        UpdateNativeWatch(watch || inventoryRetryPending || inventoryError is not null);
        if (failure is null)
            Volatile.Write(ref applied, desired);
        if (throwOnError && failure is not null)
            throw failure;
    }

    private void UpdateNativeWatch(bool watch)
    {
        if (watch && !nativeWatch)
            nativeWatch = SetTimer(watcher, 1, NativeWatchMilliseconds, 0) != 0;
        else if (!watch && nativeWatch)
        {
            KillTimer(watcher, 1);
            nativeWatch = false;
        }
    }

    private const string WindowCoverageDetail = "Start, Search and Quick Settings can appear above this window-based filter.";

    private static DisplayEffect GammaEffect(DisplayEffect effect) => effect.Enabled ? effect :
        effect with { Enabled = true, Color = 100, Whitepoint = 100, Saturation = 100 };

    private bool TryGamma(string source, DisplayEffect effect, out string detail)
    {
        bool success = gamma!.TryApply(source, GammaEffect(effect), out detail);
        // Recovering the journal can introduce leases for other sources.
        gammaSources.Clear();
        gammaSources.UnionWith(gamma.RetainedSources);
        return success;
    }

    private static bool CanUseGamma(DisplayEffect? effect) => effect is not null &&
        (!effect.Enabled || effect.Saturation >= 100) &&
        (effect.Inverted || (effect.Enabled && (effect.Color < 100 || effect.Whitepoint < 100)));

    private static DisplayOutputReport Report(Screen screen, string state, string detail,
        string backend = Backend, bool canComposite = false, string? profileState = null, bool canTint = true) =>
        new(screen.Descriptor.Key, state, backend, canTint && !screen.Overlapping, canTint && !screen.Overlapping,
            canComposite, canComposite, detail,
            screen.DisplayMode, profileState);

    private void CloseCompositor(string source)
    {
        if (compositors.Remove(source))
            compositor!.Close(source);
    }

    private string? Show(Screen screen, DisplayEffect effect, OverlayTint tint, out string backend, out string? fallback)
    {
        string key = screen.Descriptor.Key;
        HdrTint? hdrTint = null;
        fallback = gpuCaptureFailures.GetValueOrDefault(key);
        bool retryGpu = fallback is null && Environment.TickCount64 >= gpuTintRetryAfter;
        bool localGpu = CompositorAllowed && retryGpu && gpuTintEnabled &&
            GetSystemMetrics(SmRemoteSession) == 0 && GetSystemMetrics(SmRemoteControl) == 0;

        if (screen.Hdr && localGpu && screen.Target is { InternalPanel: not null })
        {
            if (hdrTintFailures.TryGetValue(key, out var error) && Environment.TickCount64 < error.RetryAfter)
                fallback = error.Detail;
            else if (screen.SdrWhiteLevel != 0)
                hdrTint = HdrTint.For(effect, screen.SdrWhiteLevel);
            else
                fallback = "Windows did not report the SDR reference white level for the HDR tint.";
        }

        if (hdrTint is { IsTransparent: true })
            hdrTint = null;
        bool useGpu = CompositorAllowed && retryGpu &&
            (hdrTint.HasValue || (!screen.Hdr && createTestTint is not null) || (localGpu && screen.Sdr));
        if (overlays.TryGetValue(key, out var existing) && (existing.Gpu != useGpu || existing.Hdr != hdrTint.HasValue))
            Close(key);

        if (useGpu)
        {
            try
            {
                gpuTint ??= createTestTint?.Invoke() ?? new DirectCompositionTint();
                string? captureError = PresentTint(screen, tint, useGpu: true, hdrTint);
                if (captureError is null)
                {
                    gpuTintFailure = null;
                    gpuTintFailures = 0;
                    hdrTintFailures.Remove(key);
                    backend = hdrTint.HasValue ? HdrTintBackend : GpuTintBackend;
                    return null;
                }
                fallback = captureError;
                gpuCaptureFailures[key] = captureError;
            }
            catch (Exception error) when (error is COMException or Win32Exception or DllNotFoundException or EntryPointNotFoundException)
            {
                fallback = error.Message;
                if (hdrTint.HasValue && gpuTint?.IsValid() == true)
                    hdrTintFailures[key] = new(fallback, Environment.TickCount64 + HdrFailureRetryMilliseconds);
                else
                    DisableGpuTint(fallback);
            }
            Close(key);
        }

        backend = Backend;
        fallback ??= gpuTintFailure;
        if (fallback is not null)
            fallback = (screen.Hdr ? "DirectComposition HDR tint fallback. " : "DirectComposition tint fallback. ") + fallback;
        return PresentTint(screen, tint, useGpu: false);
    }

    private void DisableGpuTint(string detail)
    {
        gpuTintFailure = detail;
        gpuTintRetryAfter = Environment.TickCount64 + Math.Min(30_000, 2_000 << gpuTintFailures);
        gpuTintFailures = Math.Min(gpuTintFailures + 1, 4);
        foreach (string key in overlays.Where(entry => entry.Value.Gpu).Select(entry => entry.Key).ToArray())
            Close(key);
        gpuTint?.Dispose();
        gpuTint = null;
        System.Diagnostics.Trace.TraceWarning("DirectComposition tint fallback. " + detail);
        // Static effects may never receive another Apply.
        ScheduleRefresh();
    }

    private string? PresentTint(Screen screen, OverlayTint tint, bool useGpu, HdrTint? hdrTint = null)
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
            overlay = new Overlay(handle, useGpu, hdrTint.HasValue);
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
            if (hdrTint is { } hdr)
            {
                overlay.Composition ??= gpuTint!.CreateHdr(overlay.Handle);
                overlay.Composition.UpdateHdr(bounds, hdr, moved, overlay.HdrTint != hdr);
                overlay.HdrTint = hdr;
            }
            else
            {
                overlay.Composition ??= gpuTint!.Create(overlay.Handle);
                overlay.Composition.Update(bounds, tint, moved, recolored, alphaChanged);
            }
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
