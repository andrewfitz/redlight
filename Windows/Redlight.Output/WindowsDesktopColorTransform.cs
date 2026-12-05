using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using static Redlight.Output.DisplayConfiguration;

namespace Redlight.Output;

[SupportedOSPlatform("windows")]
internal sealed class WindowsDesktopColorTransform : IDesktopColorTransformNative
{
    private const string LockName = @"Local\RedlightMatrixLab";
    private const int MaxPaths = 32;
    private const int MaxModes = 128;
    private static readonly bool supported = IsSupported();
    private bool initialized;
    private Mutex? exclusive;

    public bool Available => supported;

    private static bool IsSupported()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) ||
            !IsWow64Process2(GetCurrentProcess(), out var emulated, out var machine) || emulated != 0)
            return false;

        return (RuntimeInformation.ProcessArchitecture, machine) is
            (Architecture.X64, 0x8664) or (Architecture.Arm64, 0xaa64);
    }

    // Restoring a matrix already owned by this session remains safe while the
    // lock screen owns input. An active console and the Default thread desktop
    // are still required. Only a new transform requires Default to own input.
    public uint? LocalSessionForRestore()
    {
        if (!Available || !ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) ||
            session == 0 || session != WTSGetActiveConsoleSessionId() ||
            GetSystemMetrics(0x1000) != 0 || GetSystemMetrics(0x2001) != 0)
            return null;

        const int clientProtocolType = 16;
        if (!WTSQuerySessionInformation(0, session, clientProtocolType, out nint protocol, out uint bytes))
            return null;
        bool local;
        try
        {
            local = protocol != 0 && bytes == sizeof(ushort) && Marshal.ReadInt16(protocol) == 0;
        }
        finally
        {
            WTSFreeMemory(protocol);
        }
        if (!local || !HasName(GetProcessWindowStation(), "WinSta0") ||
            !HasName(GetThreadDesktop(GetCurrentThreadId()), "Default"))
            return null;

        return session;
    }

    public uint? LocalSession()
    {
        if (LocalSessionForRestore() is not uint session)
            return null;

        const uint desktopReadObjects = 1;
        nint input = OpenInputDesktop(0, false, desktopReadObjects);
        if (input == 0)
            return null;
        try
        {
            return HasName(input, "Default") ? session : null;
        }
        finally
        {
            CloseDesktop(input);
        }
    }

    public string? SessionIdentity() => GammaWindowsEndpoint.SessionIdentity();

    public string? BlockReason(uint session, IReadOnlyCollection<string> activeOutputKeys)
    {
        if (DisplaySafetyError(activeOutputKeys) is { } displayError)
            return displayError;
        if (!AccessibilityInactive() || !MagnifierAbsent(session))
            return "Turn off Windows Magnifier, contrast themes, and color filters to use Redlight's desktop-wide color transforms.";
        if (!Initialize())
            return "Windows could not initialize desktop magnification for the color filter.";
        if (!MagGetFullscreenTransform(out float zoom, out int x, out int y))
            return "Windows could not read the fullscreen magnification settings.";
        if (zoom != 1f || x != 0 || y != 0)
            return "Windows fullscreen magnification is active.";

        return null;
    }

    internal bool WindowedAccessibilityInactive() =>
        LocalSession() is uint session && AccessibilityInactive() && MagnifierAbsent(session);

    public bool HasExclusiveAccess()
    {
        try
        {
            exclusive = new Mutex(false, LockName);
            if (exclusive.WaitOne(0))
                return true;
        }
        catch (AbandonedMutexException)
        {
            // The previous owner may have left a matrix. Release the abandoned slot without writing.
            exclusive!.ReleaseMutex();
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (IOException)
        {
        }
        exclusive?.Dispose();
        exclusive = null;
        return false;
    }

    public void ReleaseExclusiveAccess()
    {
        if (exclusive is null)
            return;
        exclusive.ReleaseMutex();
        exclusive.Dispose();
        exclusive = null;
    }

    public unsafe float[]? Read()
    {
        var matrix = new float[25];
        fixed (float* values = matrix)
            return initialized && MagGetFullscreenColorEffect(values) ? matrix : null;
    }

    public unsafe bool Write(float[] matrix)
    {
        fixed (float* values = matrix)
            return initialized && MagSetFullscreenColorEffect(values);
    }

    public void Dispose()
    {
        ReleaseExclusiveAccess();
        if (initialized)
        {
            MagUninitialize();
            initialized = false;
        }
    }

    internal bool Initialize()
    {
        try
        {
            return initialized || (initialized = MagInitialize());
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
    }

    private static unsafe bool HasName(nint handle, string expected)
    {
        const int objectName = 2;
        const uint bytes = 128 * sizeof(char);
        char* buffer = stackalloc char[128];
        if (handle == 0 || !GetUserObjectInformation(handle, objectName, buffer, bytes, out uint size) ||
            size < sizeof(char) || size > bytes)
            return false;

        return new ReadOnlySpan<char>(buffer, (int)(size / sizeof(char)) - 1)
            .Equals(expected.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool AccessibilityInactive()
    {
        const uint getHighContrast = 0x42;
        var contrast = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
        if (!SystemParametersInfo(getHighContrast, contrast.Size, ref contrast, 0) || (contrast.Flags & 1) != 0)
            return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\ColorFiltering");
            return key?.GetValue("Active") is null or 0;
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static bool MagnifierAbsent(uint session)
    {
        const uint snapshotProcesses = 2;
        const int noMoreFiles = 18;
        nint snapshot = CreateToolhelp32Snapshot(snapshotProcesses, 0);
        if (snapshot == -1)
            return false;

        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            if (!Process32First(snapshot, ref entry))
                return false;
            do
            {
                if (string.Equals(entry.Executable, "Magnify.exe", StringComparison.OrdinalIgnoreCase) &&
                    (!ProcessIdToSessionId(entry.ProcessId, out uint owner) || owner == session))
                    return false;
            }
            while (Process32Next(snapshot, ref entry));
            return Marshal.GetLastPInvokeError() == noMoreFiles;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    public string? TopologyError(IReadOnlyCollection<string> activeOutputKeys) => DisplaySafetyError(activeOutputKeys);

    private static unsafe string? DisplaySafetyError(IReadOnlyCollection<string> activeOutputKeys)
    {
        const string unknownTargets = "Windows could not match Redlight's display list to every active desktop target.";
        bool clones = activeOutputKeys.Any(key => key.StartsWith("windows:clone:", StringComparison.OrdinalIgnoreCase));
        uint flags = clones ? OnlyActivePaths | 0x10 /* QDC_VIRTUAL_MODE_AWARE */ : OnlyActivePaths;
        if (QueryActive(flags, MaxPaths, MaxModes) is not { } config ||
            config.Paths.Length == 0 || config.Modes.Length == 0)
            return unknownTargets;

        var targetIds = new HashSet<(Luid, uint)>();
        var physicalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rectangles = new List<(long Left, long Top, long Right, long Bottom)>();
        foreach (var group in config.Paths.GroupBy(path => (path.Source.Adapter, path.Source.Id)))
        {
            var (adapter, id) = group.Key;
            var members = new List<DisplayConfiguration.Output>();
            foreach (var path in group)
            {
                if (path.Target.Available == 0 || !targetIds.Add((path.Target.Adapter, path.Target.Id)))
                    return unknownTargets;
                if (ReadColorMode(path.Target) != ColorMode.Sdr)
                    return "Desktop-wide color transforms require a confirmed SDR mode for every active display.";
                var name = new TargetName { Header = new(2, (uint)sizeof(TargetName), path.Target.Adapter, path.Target.Id) };
                if (DisplayConfigGetDeviceInfo(&name.Header) != 0)
                    return unknownTargets;
                if (ReadName(name.MonitorPath, 128) is not { } monitorPath || !physicalPaths.Add(monitorPath))
                    return unknownTargets;
                members.Add(new(monitorPath, "", ColorMode.Sdr, null, adapter, id, path.Target.Adapter, path.Target.Id));
            }
            if (!clones)
            {
                // An independent CCD target already has its exact v1 physical recovery key.
                // Clone-mode indices and legacy GDI child enumeration are unnecessary here.
                if (members.Count != 1 || MatrixKey(members) is not { } singleton || !keys.Add(singleton))
                    return unknownTargets;
                continue;
            }

            var source = new SourceName { Header = new(1, (uint)sizeof(SourceName), adapter, id) };
            if (DisplayConfigGetDeviceInfo(&source.Header) != 0 || ReadName(source.Name, 32) is not { } sourceName)
                return unknownTargets;

            var modes = config.Modes.Where(mode => mode.Type == 1 && mode.Adapter == adapter && mode.Id == id).ToArray();
            if (modes is not [var mode] || mode.Data[0] == 0 || mode.Data[1] == 0 ||
                group.Any(path => !HasSourceMode(config.Modes, path.Source, path.Flags)))
                return unknownTargets;
            long left = (int)mode.Data[3], top = (int)mode.Data[4];
            long right = left + mode.Data[0], bottom = top + mode.Data[1];
            if (rectangles.Any(other => left < other.Right && other.Left < right && top < other.Bottom && other.Top < bottom))
                return unknownTargets;
            rectangles.Add((left, top, right, bottom));

            var gdiPaths = new List<string>();
            for (uint index = 0; ; index++)
            {
                var device = new NativeMethods.DisplayDevice { Size = (uint)Marshal.SizeOf<NativeMethods.DisplayDevice>() };
                if (!NativeMethods.EnumDisplayDevices(sourceName, index, ref device, 1))
                    break;
                if ((device.Flags & 1) != 0)
                    gdiPaths.Add(device.Interface);
            }
            if (MatrixKey(members, gdiPaths) is not { } key || !keys.Add(key))
                return unknownTargets;
        }
        return keys.Count == activeOutputKeys.Count && keys.SetEquals(activeOutputKeys) ? null : unknownTargets;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast
    {
        internal uint Size, Flags;
        internal nint Scheme;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size, Usage, ProcessId;
        internal nuint DefaultHeap;
        internal uint ModuleId, Threads, ParentId;
        internal int Priority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Executable;
    }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern bool IsWow64Process2(nint process, out ushort emulated, out ushort machine);
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll")] private static extern nint CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW")] private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)] private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
    private static extern bool WTSQuerySessionInformation(nint server, uint session, int type, out nint value, out uint bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint buffer);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", ExactSpelling = true)]
    private static extern unsafe bool GetUserObjectInformation(nint handle, int index, char* buffer, uint bytes, out uint needed);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint size, ref HighContrast contrast, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("magnification.dll")] private static extern bool MagInitialize();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("magnification.dll")] private static extern bool MagUninitialize();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("magnification.dll")] private static extern bool MagGetFullscreenTransform(out float zoom, out int x, out int y);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("magnification.dll")] private static extern unsafe bool MagGetFullscreenColorEffect(float* matrix);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("magnification.dll")] private static extern unsafe bool MagSetFullscreenColorEffect(float* matrix);
}
