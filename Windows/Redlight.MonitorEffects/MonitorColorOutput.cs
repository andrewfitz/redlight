using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Redlight.Engine;
using static Redlight.MonitorEffects.NativeMethods;

namespace Redlight.MonitorEffects;

/// <summary>A 1:1 Windows Magnifier control per desktop source, on the caller's PMv2 message pump.</summary>
[SupportedOSPlatform("windows10.0.15063")]
public sealed class MonitorColorOutput : IDisposable
{
    private const uint HostStyle = 0x080800A8; // No-activate, layered, tool window, input transparent and topmost.
    private const uint Popup = 0x80000000;
    private const uint VisibleChild = 0x50000000;
    private const uint ShowWithoutActivating = 0x0050;
    private static readonly nint MessageOnlyWindow = -3; // HWND_MESSAGE
    private const uint AlphaBlend = 2;
    private const uint ReceivesInput = 6;
    private const uint WmTimer = 0x0113;
    private const uint DwmWindowCloaked = 14;
    private const string MissingApi = "Windows does not provide a required per-display compositor API.";
    private const uint RefreshIntervalMs = 16;
    private const int DesktopCheckIntervalMs = 250;
    private const int MinimumRetryDelayMs = 250;
    private const int MaximumRetryDelayMs = 4_000;
    private const string ProtectedWindowDetail = "The foreground window restricts capture. The per-display compositor is suspended on this display.";
    private const nuint RefreshTimer = 1;
    private const string ActiveDetail = "Per-display compositor. Whitepoint uses a linear channel gain.";
    private readonly int thread = Environment.CurrentManagedThreadId;
    private readonly Dictionary<string, Surface> surfaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Retry> retries = new(StringComparer.OrdinalIgnoreCase);
    private long nextDesktopCheck;
    private readonly string hostClass = $"Redlight.MonitorEffects.{Guid.NewGuid():N}";
    private readonly WindowProcedure procedure;
    private readonly nint instance = GetModuleHandle(0);
    private Mutex? mutex;
    private nint refreshWindow;
    private bool refreshTimerRunning;
    private bool ownsMutex, registered, initialized, disposed, excludeFromCapture;
    private string? permanentFailure;

    private sealed record Surface(nint Host, nint Control, Rect Bounds, string? CaptureError)
    {
        internal DisplayEffect? Effect { get; set; }
    }

    private sealed record Retry(int DelayMs, long NotBefore, string Detail);

    private readonly Func<bool>? initializeMagnification;

    public MonitorColorOutput(bool excludeFromCapture = false, Func<bool>? initializeMagnification = null)
    {
        this.excludeFromCapture = excludeFromCapture;
        this.initializeMagnification = initializeMagnification;
        procedure = WindowProc;
    }

    public event Action? RefreshFailed;

    public bool HasPendingRetry => retries.Count != 0;

    public void ClearRetryState()
    {
        VerifyOwner();
        retries.Clear();
    }

    public void RetainRetryState(IReadOnlySet<string> sources)
    {
        VerifyOwner();
        foreach (var source in retries.Keys.ToArray())
        {
            if (!sources.Contains(source))
                retries.Remove(source);
        }
    }

    public void ConfigureCaptureExclusion(bool exclude)
    {
        VerifyOwner();
        if (excludeFromCapture == exclude)
            return;
        CloseAll();
        ClearRetryState();
        excludeFromCapture = exclude;
    }

    public bool Available => AvailabilityDetail is null;

    public string? AvailabilityDetail
    {
        get
        {
            if (permanentFailure is not null)
                return permanentFailure;
            try
            {
                if (!IsWow64Process2(GetCurrentProcess(), out ushort emulatedMachine, out ushort nativeMachine) ||
                    emulatedMachine != 0 || (RuntimeInformation.ProcessArchitecture, nativeMachine) is not
                        ((Architecture.X64, 0x8664) or (Architecture.Arm64, 0xaa64)))
                    return "The compositor requires a native-architecture Redlight process.";
                if (!ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) ||
                    session == 0 || session != WTSGetActiveConsoleSessionId())
                    return "The compositor requires the active Windows console session.";
                // DWM is a core component on supported Windows versions. Its legacy status API
                // can report disabled for a modern .NET host with a generic app manifest.
                nint desktop = GetThreadDesktop(GetCurrentThreadId());
                if (desktop == 0 || !GetUserObjectInformation(desktop, ReceivesInput, out int input, sizeof(int), out _) || input == 0)
                    return "The Windows desktop is not receiving input.";
                return null;
            }
            catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException)
            {
                return permanentFailure = MissingApi;
            }
        }
    }

    public bool TryApply(string source, int x, int y, int width, int height, DisplayEffect effect, out string detail)
    {
        VerifyOwner();
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentNullException.ThrowIfNull(effect);
        if (!MonitorColorMatrix.IsNeeded(effect))
        {
            Close(source);
            retries.Remove(source);
            detail = "No compositor effect is active.";
            return true;
        }

        var unavailable = AvailabilityDetail;
        if (unavailable is not null || width <= 0 || height <= 0)
        {
            Close(source);
            detail = unavailable ?? "The display bounds are empty.";
            if (unavailable is not null && permanentFailure is null)
                DeferRetry(source, unavailable);
            return false;
        }

        var bounds = new Rect(x, y, checked(x + width), checked(y + height));
        if (ProtectedForegroundBounds() is Rect foreground && Intersects(bounds, foreground))
        {
            Close(source);
            retries[source] = new(0, 0, ProtectedWindowDetail);
            detail = ProtectedWindowDetail;
            return false;
        }

        if (retries.TryGetValue(source, out var retry) && Environment.TickCount64 < retry.NotBefore)
        {
            detail = retry.Detail;
            return false;
        }
        if (surfaces.TryGetValue(source, out var surface) && surface.Bounds != bounds)
        {
            Close(source);
            surface = null;
        }

        try
        {
            Initialize();
            if (surface is null)
            {
                surface = Create(bounds);
                surfaces.Add(source, surface);
                RefreshExclusions();
            }
            if (surface.Effect != effect)
            {
                SetEffect(surface, effect);
                if (surface.Effect is null)
                {
                    StartRefreshTimer();
                    Require(SetWindowPos(surface.Host, -1, x, y, width, height, ShowWithoutActivating), "Show compositor");
                }
                surface.Effect = effect;
            }
            detail = surface.CaptureError is { } error ? ActiveDetail + " " + error :
                excludeFromCapture ? ActiveDetail + " Windows capture exclusion requested." : ActiveDetail;
            return true;
        }
        catch (Exception error) when (error is Win32Exception or EntryPointNotFoundException or DllNotFoundException
            or UnauthorizedAccessException or IOException)
        {
            Close(source);
            if (error is EntryPointNotFoundException or DllNotFoundException)
            {
                permanentFailure = MissingApi;
                retries.Clear();
            }
            else
            {
                DeferRetry(source, error.Message);
            }
            detail = permanentFailure ?? error.Message;
            return false;
        }
    }

    public nint GetSurfaceWindow(string source) =>
        surfaces.TryGetValue(source, out var surface) ? surface.Host : 0;

    public bool HasCaptureError(string source) =>
        surfaces.TryGetValue(source, out var surface) && surface.CaptureError is not null;

    public void Close(string source)
    {
        VerifyOwner();
        if (surfaces.Remove(source, out var surface))
        {
            DestroyWindow(surface.Host);
            // Never retain handles of closed transparent hosts in any filter list.
            try { RefreshExclusions(); }
            catch (Win32Exception error)
            {
                foreach (var remainingSource in surfaces.Keys)
                    DeferRetry(remainingSource, error.Message);
                CloseAll();
                NotifyRefreshFailed();
            }
        }
        ReleaseIfIdle();
    }

    private void ReleaseIfIdle()
    {
        if (surfaces.Count != 0)
            return;
        if (refreshTimerRunning)
        {
            refreshTimerRunning = false;
            KillTimer(refreshWindow, RefreshTimer);
        }
        if (ownsMutex)
        {
            mutex!.ReleaseMutex();
            ownsMutex = false;
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        VerifyOwner();
        CloseAll();
        mutex?.Dispose();
        if (refreshWindow != 0)
            DestroyWindow(refreshWindow);
        if (registered)
            UnregisterClass(hostClass, instance);
        if (initialized && initializeMagnification is null)
            MagUninitialize();
        disposed = true;
    }

    private void VerifyOwner()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (thread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Display effects must be used on the window-owning thread.");
    }

    private void Initialize()
    {
        if (!ownsMutex)
        {
            mutex ??= new Mutex(false, @"Local\Redlight.MonitorColorOutput");
            try { ownsMutex = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { ownsMutex = true; }
            if (!ownsMutex)
                throw new Win32Exception("Another Redlight compositor is active in this session.");
        }
        if (!initialized)
        {
            Require(initializeMagnification?.Invoke() ?? MagInitialize(), "Initialize Windows Magnification");
            initialized = true;
        }
        if (!registered)
        {
            var window = new WindowClass { Procedure = procedure, Instance = instance, Name = hostClass };
            Require(RegisterClass(in window) != 0, "Register compositor window");
            registered = true;
        }
    }

    private unsafe Surface Create(Rect bounds)
    {
        nint host = CreateWindowEx(HostStyle, hostClass, "Redlight color effect", Popup,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0, 0, instance, 0);
        Require(host != 0, "Create compositor window");
        try
        {
            Require(SetLayeredWindowAttributes(host, 0, byte.MaxValue, AlphaBlend), "Make compositor input transparent");
            string? captureError = excludeFromCapture ? WindowCapturePreference.Apply(host, true) : null;
            nint control = CreateWindowEx(0, "Magnifier", "", VisibleChild, 0, 0, bounds.Width, bounds.Height, host, 0, instance, 0);
            Require(control != 0, "Create Magnifier control");
            float* identity = stackalloc float[9] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            Require(MagSetWindowTransform(control, identity), "Set unit magnification");
            Require(MagSetWindowSource(control, bounds), "Set compositor display bounds");
            return new(host, control, bounds, captureError);
        }
        catch
        {
            DestroyWindow(host);
            throw;
        }
    }

    private unsafe void RefreshExclusions()
    {
        if (surfaces.Count == 0)
            return;
        nint[] hosts = surfaces.Values.Select(surface => surface.Host).ToArray();
        fixed (nint* excluded = hosts)
        {
            foreach (var surface in surfaces.Values)
                Require(MagSetWindowFilterList(surface.Control, 0, hosts.Length, excluded), "Exclude compositor windows");
        }
    }

    private static unsafe void SetEffect(Surface surface, DisplayEffect effect)
    {
        Span<float> matrix = stackalloc float[MonitorColorMatrix.CoefficientCount];
        MonitorColorMatrix.Write(effect, matrix);
        fixed (float* values = matrix)
            Require(MagSetColorEffect(surface.Control, values), "Set compositor color effect");
    }

    private void StartRefreshTimer()
    {
        if (refreshTimerRunning)
            return;
        if (refreshWindow == 0)
        {
            nint window = CreateWindowEx(0, hostClass, "", 0, 0, 0, 0, 0, MessageOnlyWindow, 0, instance, 0);
            Require(window != 0, "Create compositor refresh window");
            refreshWindow = window;
        }
        Require(SetTimer(refreshWindow, RefreshTimer, RefreshIntervalMs, 0) != 0, "Start compositor refresh");
        refreshTimerRunning = true;
        nextDesktopCheck = 0;
    }

    private void CloseAll()
    {
        foreach (var surface in surfaces.Values)
            DestroyWindow(surface.Host);
        surfaces.Clear();
        ReleaseIfIdle();
    }

    private nint WindowProc(nint window, uint message, nuint wParam, nint lParam)
    {
        if (window == refreshWindow && message == WmTimer && wParam == RefreshTimer)
        {
            if (refreshTimerRunning)
                RefreshSources();
            return 0;
        }

        return message switch
        {
            0x0084 => -1, // WM_NCHITTEST, HTTRANSPARENT
            0x0021 => 3, // WM_MOUSEACTIVATE, MA_NOACTIVATE
            _ => DefWindowProc(window, message, wParam, lParam)
        };
    }

    private void RefreshSources()
    {
        long now = Environment.TickCount64;
        if (now >= nextDesktopCheck)
        {
            nextDesktopCheck = now + DesktopCheckIntervalMs;
            string? unavailable = AvailabilityDetail;
            if (unavailable is not null)
            {
                foreach (var source in surfaces.Keys)
                    DeferRetry(source, unavailable);
                CloseAll();
                NotifyRefreshFailed();
                return;
            }
            if (ProtectedForegroundBounds() is Rect foreground)
            {
                var protectedSources = surfaces.Where(pair => Intersects(pair.Value.Bounds, foreground))
                    .Select(pair => pair.Key).ToArray();
                foreach (var source in protectedSources)
                {
                    Close(source);
                    retries[source] = new(0, 0, ProtectedWindowDetail);
                }
                if (protectedSources.Length != 0)
                    NotifyRefreshFailed();
            }
        }

        // Fixed sources can retain stale content. Refresh only the active controls.
        foreach (var (source, surface) in surfaces)
        {
            if (MagSetWindowSource(surface.Control, surface.Bounds) && InvalidateRect(surface.Control, 0, false))
            {
                retries.Remove(source);
                continue;
            }

            DeferRetry(source, "Windows stopped refreshing the per-display compositor.");
            Close(source);
            NotifyRefreshFailed();
            return;
        }
    }

    private static Rect? ProtectedForegroundBounds()
    {
        nint window = GetForegroundWindow();
        if (window == 0 || !IsWindowVisible(window) || IsIconic(window) ||
            !GetWindowDisplayAffinity(window, out uint affinity) || affinity == 0 ||
            (DwmGetWindowAttribute(window, DwmWindowCloaked, out uint cloaked, sizeof(uint)) == 0 && cloaked != 0))
            return null;
        return GetWindowRect(window, out var bounds) ? bounds : null;
    }

    private static bool Intersects(Rect left, Rect right) =>
        left.Left < right.Right && right.Left < left.Right &&
        left.Top < right.Bottom && right.Top < left.Bottom;

    private void DeferRetry(string source, string detail)
    {
        int previous = retries.GetValueOrDefault(source)?.DelayMs ?? 0;
        int delay = Math.Clamp(previous * 2, MinimumRetryDelayMs, MaximumRetryDelayMs);
        retries[source] = new(delay, Environment.TickCount64 + delay, detail);
    }

    private void NotifyRefreshFailed()
    {
        try { RefreshFailed?.Invoke(); }
        catch (Exception error) { Trace.TraceError(error.ToString()); }
    }

    private static void Require(bool result, string operation)
    {
        if (result)
            return;
        int code = Marshal.GetLastPInvokeError();
        string error = code == 0 ? "the Windows API returned no error code" : new Win32Exception(code).Message;
        throw new Win32Exception(code, $"{operation} failed ({error}).");
    }
}
