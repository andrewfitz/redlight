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
    private const uint RefreshIntervalMs = 16;
    private const nuint RefreshTimer = 1;
    private const string ActiveDetail = "Per-display compositor. Whitepoint uses a linear channel gain.";
    private readonly int thread = Environment.CurrentManagedThreadId;
    private readonly Dictionary<string, Surface> surfaces = new(StringComparer.OrdinalIgnoreCase);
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

    public MonitorColorOutput(bool excludeFromCapture = false)
    {
        this.excludeFromCapture = excludeFromCapture;
        procedure = WindowProc;
    }

    public event Action? RefreshFailed;

    public void ConfigureCaptureExclusion(bool exclude)
    {
        VerifyOwner();
        if (excludeFromCapture == exclude)
            return;
        CloseAll();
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
            catch (EntryPointNotFoundException)
            {
                return "Windows does not provide a required per-display compositor API.";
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
            detail = "No compositor effect is active.";
            return true;
        }

        var unavailable = AvailabilityDetail;
        if (unavailable is not null || width <= 0 || height <= 0)
        {
            Close(source);
            detail = unavailable ?? "The display bounds are empty.";
            return false;
        }

        var bounds = new Rect(x, y, checked(x + width), checked(y + height));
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
            if (error is EntryPointNotFoundException or DllNotFoundException)
                permanentFailure = "Windows does not provide a required per-display compositor API.";
            Close(source);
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
                Trace.TraceWarning(error.Message);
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
        if (initialized)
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
            Require(MagInitialize(), "Initialize Windows Magnification");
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
        // A fixed source can accumulate stale content until explicitly refreshed,
        // especially in virtual desktops. Each display still refreshes every tick.
        foreach (var surface in surfaces.Values)
        {
            if (MagSetWindowSource(surface.Control, surface.Bounds) && InvalidateRect(surface.Control, 0, true))
                continue;

            FailRefresh();
            return;
        }
    }

    private void FailRefresh()
    {
        permanentFailure = "Windows stopped refreshing the per-display compositor.";
        CloseAll();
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
