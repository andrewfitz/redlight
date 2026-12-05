using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Redlight.Services;

public sealed record ForegroundApplicationInfo(uint ProcessId, string? ExecutablePath, string? PackageFamilyName)
{
    public string? WindowClass { get; init; }
    public bool IsDesktopSurface => WindowClass is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
        or "MultitaskingViewFrame" or "TaskListThumbnailWnd" or "XamlExplorerHostIslandWindow"
        or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland" or "Progman" or "WorkerW"
        || Path.GetFileName(ExecutablePath)?.ToUpperInvariant() is
            "STARTMENUEXPERIENCEHOST.EXE" or "SEARCHHOST.EXE" or "SEARCHAPP.EXE" or "SEARCHUI.EXE";
}

[SupportedOSPlatform("windows")]
public static class DesktopPresence
{
    private static readonly object NotificationGate = new();
    private static long lastNotificationRead;
    private static NotificationState lastNotificationState;

    public static (TimeSpan Idle, bool CountAsPresent, bool ClearlyAway) Sample(bool sessionAway)
    {
        if (sessionAway)
            return PresencePolicy.Classify(true, TimeSpan.Zero, NotificationState.Unknown);

        TimeSpan idle = IdleTime();
        NotificationState notification = idle >= PresencePolicy.AwayAfterIdle
            ? QueryNotificationState()
            : NotificationState.Unknown;
        bool displayRequired = idle >= PresencePolicy.AwayAfterIdle
            && CallNtPowerInformation(16, 0, 0, out uint executionState, sizeof(uint)) == 0
            && (executionState & 2) != 0; // SystemExecutionState, ES_DISPLAY_REQUIRED
        return PresencePolicy.Classify(false, idle, notification, displayRequired);
    }

    private static NotificationState QueryNotificationState()
    {
        lock (NotificationGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (lastNotificationRead == 0 || now - lastNotificationRead >= Stopwatch.Frequency)
            {
                lastNotificationState = Native.SHQueryUserNotificationState(out var current) == 0
                    ? current
                    : NotificationState.Unknown;
                lastNotificationRead = now;
            }
            return lastNotificationState;
        }
    }

    public static TimeSpan IdleTime()
    {
        var input = new Native.LastInput { Size = (uint)Marshal.SizeOf<Native.LastInput>() };
        if (!Native.GetLastInputInfo(ref input))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - input.Tick));
    }

    public static string? ForegroundExecutable() => ForegroundApplication()?.ExecutablePath;

    public static nint ForegroundWindow() => Native.GetForegroundWindow();

    public static ForegroundApplicationInfo? ForegroundApplication() => ApplicationForWindow(ForegroundWindow());

    public static bool HasProcessExited(uint processId)
    {
        const uint queryLimitedInformation = 0x1000;
        const int invalidParameter = 87;
        const uint stillActive = 259;
        using var process = Native.OpenProcess(queryLimitedInformation, false, processId);
        if (process.IsInvalid)
            return Marshal.GetLastWin32Error() == invalidParameter;
        return Native.GetExitCodeProcess(process, out var exitCode) && exitCode != stillActive;
    }

    public static IReadOnlyList<ForegroundApplicationInfo> RunningApplications()
    {
        const uint owner = 4; // GW_OWNER
        const int cloakedAttribute = 14; // DWMWA_CLOAKED
        var apps = new List<ForegroundApplicationInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Native.EnumWindows((window, _) =>
        {
            if (!Native.IsWindowVisible(window) || Native.GetWindow(window, owner) != 0 ||
                Native.GetWindowTextLength(window) == 0 ||
                (Native.DwmGetWindowAttribute(window, cloakedAttribute, out var cloaked, sizeof(int)) == 0 && cloaked != 0))
                return true;

            var app = ApplicationForWindow(window);
            var identity = app?.PackageFamilyName ?? app?.ExecutablePath;
            if (app is { IsDesktopSurface: false } && identity is not null && seen.Add(identity))
                apps.Add(app);
            return true;
        }, 0);
        return apps;
    }

    public static ForegroundApplicationInfo? ApplicationForWindow(nint handle)
    {
        if (handle == 0)
            return null;

        Native.GetWindowThreadProcessId(handle, out uint processId);
        if (processId == 0)
            return null;
        var className = new StringBuilder(256);
        string? windowClass = Native.GetClassName(handle, className, className.Capacity) != 0 ? className.ToString() : null;
        var foreground = Application(processId) ?? new ForegroundApplicationInfo(processId, null, null);

        if (windowClass == "ApplicationFrameWindow" && foreground.PackageFamilyName is null)
        {
            // Some packaged apps use an ApplicationFrameHost window with content in their own process.
            ForegroundApplicationInfo? packagedApp = null;
            Native.EnumChildWindows(handle, (child, _) =>
            {
                Native.GetWindowThreadProcessId(child, out uint childProcessId);
                if (childProcessId == processId)
                    return true;
                var candidate = Application(childProcessId);
                if (candidate?.PackageFamilyName is null)
                    return true;
                packagedApp = candidate;
                return false;
            }, 0);
            foreground = packagedApp ?? new ForegroundApplicationInfo(processId, null, null);
        }
        return foreground with { WindowClass = windowClass };
    }

    [DllImport("powrprof")]
    private static extern uint CallNtPowerInformation(uint level, nint input, uint inputLength, out uint output, uint outputLength);

    private static ForegroundApplicationInfo? Application(uint processId)
    {
        if (processId == 0)
            return null;

        using var process = Native.OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid)
            return null;

        var path = new StringBuilder(512);
        uint length = (uint)path.Capacity;
        bool hasPath = Native.QueryFullProcessImageName(process, 0, path, ref length);
        if (!hasPath && Marshal.GetLastWin32Error() == 122) // ERROR_INSUFFICIENT_BUFFER
        {
            path.EnsureCapacity(32768);
            length = (uint)path.Capacity;
            hasPath = Native.QueryFullProcessImageName(process, 0, path, ref length);
        }
        string? executable = hasPath ? path.ToString() : null;
        uint packageLength = 0;
        string? family = null;
        if (Native.GetPackageFamilyName(process, ref packageLength, null) == 122)
        {
            var package = new StringBuilder((int)packageLength);
            if (Native.GetPackageFamilyName(process, ref packageLength, package) == 0)
                family = package.ToString();
        }

        return executable is null && family is null ? null : new(processId, executable, family);
    }
}
