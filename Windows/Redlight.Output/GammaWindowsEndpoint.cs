using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using DisplayPath = Redlight.Output.DisplayConfiguration.Path;
using static Redlight.Output.DisplayConfiguration;

namespace Redlight.Output;

internal sealed unsafe class GammaWindowsEndpoint(nint dc, string context, string monitorPath, string calibrationContext) : IGammaEndpoint
{
    private const uint ActivePaths = 0x10 | 0x40;
    private const uint VirtualMode = 0x8;
    private const int InsufficientBuffer = 122;
    private const int RemoteSession = 0x1000;

    public string Context { get; } = context;
    public string MonitorPath { get; } = monitorPath;
    public string CalibrationContext { get; } = calibrationContext;

    private static readonly Lazy<Guid?> Boot = new(ReadBootIdentifier);
    private static readonly Lazy<string?> Session = new(ReadSessionIdentity);

    internal static string? BootIdentity() => Boot.Value is Guid boot
        ? Convert.ToHexString(SHA256.HashData(boot.ToByteArray())) : null;

    internal static string? SessionIdentity() => Session.Value;

    private static Guid? ReadBootIdentifier()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        byte* bootInfo = stackalloc byte[32];
        if (NtQuerySystemInformation(90, bootInfo, 32, out uint length) != 0 || length < 16)
            return null;
        var boot = new Guid(new ReadOnlySpan<byte>(bootInfo, 16));
        return boot == Guid.Empty ? null : boot;
    }

    private static string? ReadSessionIdentity()
    {
        if (Boot.Value is not Guid boot)
            return null;

        byte* statistics = stackalloc byte[64];
        if (!GetTokenInformation((nint)(-4), 10, statistics, 64, out uint length) || length < 16 ||
            !ProcessIdToSessionId(GetCurrentProcessId(), out uint session))
            return null;

        Span<byte> identity = stackalloc byte[28];
        boot.TryWriteBytes(identity);
        new ReadOnlySpan<byte>(statistics + 8, 8).CopyTo(identity[16..]); // TOKEN_STATISTICS.AuthenticationId
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(identity[24..], session);
        return Convert.ToHexString(SHA256.HashData(identity));
    }

    internal static IDisposable? AcquireExclusive()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            // Share the guard with DisplayLab so its saved baseline cannot become our own.
            var mutex = new Mutex(true, @"Local\RedlightDisplayLabRampProbe", out bool created);
            if (created)
                return new GammaGuard(mutex);

            mutex.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static IGammaEndpoint? Open(string source) => Open(source, restoreOnly: false);

    // WTS lock notifications can arrive after the input desktop changes. Only
    // restoration of an exactly owned ramp may use the active console in that state.
    internal static IGammaEndpoint? OpenForRestore(string source) => Open(source, restoreOnly: true);

    private static IGammaEndpoint? Open(string source, bool restoreOnly)
    {
        if (!OperatingSystem.IsWindows() || !IsLocalConsole() || (!restoreOnly && !IsDefaultInputDesktop()))
            return null;

        var active = QueryActive(ActivePaths);
        return active is { } config ? OpenSource(source, config.Paths, config.Modes) : null;
    }

    internal static IReadOnlyList<string>? ActiveSources()
    {
        if (!OperatingSystem.IsWindows() || !IsLocalConsole() || !IsDefaultInputDesktop() || QueryActive(ActivePaths) is not { } config)
            return null;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in config.Paths)
        {
            if (ReadSourceName(path.Source) is not string name)
                return null;
            names.Add(name);
        }
        return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? ReadSourceName(SourcePath source)
    {
        SourceName name = new() { Header = new(1, (uint)sizeof(SourceName), source.Adapter, source.Id) };
        return DisplayConfigGetDeviceInfo(&name.Header) == 0 && name.Name[0] != '\0'
            ? new string(name.Name) : null;
    }

    private static IGammaEndpoint? OpenSource(string source, ReadOnlySpan<DisplayPath> paths, ReadOnlySpan<Mode> modes)
    {
        DisplayPath? selected = null;
        foreach (var path in paths)
        {
            if (ReadSourceName(path.Source) is not string name)
                return null;

            if (!string.Equals(source, name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (selected is not null)
                return IneligibleEndpoint.Instance;
            selected = path;
        }

        if (selected is not DisplayPath output)
            return IneligibleEndpoint.Instance;

        var from = output.Source;
        var to = output.Target;
        int sourcePaths = 0;
        foreach (var path in paths)
        {
            if (path.Source.Adapter == from.Adapter && path.Source.Id == from.Id)
                sourcePaths++;
        }

        if (!IsEligiblePath(sourcePaths, to.Available != 0, to.Technology, to.Status))
            return IneligibleEndpoint.Instance;

        var color = GetColor(to);
        if (color is null)
            return null;
        if (!IsConfirmedSdr(color.Value.Mode, color.Value.Flags))
            return IneligibleEndpoint.Instance;

        TargetName target = new() { Header = new(2, (uint)sizeof(TargetName), to.Adapter, to.Id) };
        if (DisplayConfigGetDeviceInfo(&target.Header) != 0 || target.MonitorPath[0] == '\0')
            return null;

        var adapter = new AdapterName { Header = new(4, (uint)sizeof(AdapterName), to.Adapter, 0) };
        if (DisplayConfigGetDeviceInfo(&adapter.Header) != 0 || adapter.DevicePath[0] == '\0')
            return null;

        bool virtualMode = (output.Flags & VirtualMode) != 0;
        uint fromIndex = virtualMode ? from.ModeIndex >> 16 : from.ModeIndex;
        uint toIndex = virtualMode ? to.ModeIndex >> 16 : to.ModeIndex;
        if (!FindMode(modes, fromIndex, 1, from.Adapter, from.Id, out var sourceMode) ||
            !FindMode(modes, toIndex, 2, to.Adapter, to.Id, out var targetMode))
            return null;

        nint dc = CreateDC(source, null, null, 0);
        if (dc == 0)
            return null;

        var profile = GetProfile(dc);
        if (profile is null)
        {
            DeleteDC(dc);
            return null;
        }

        string monitorPath = new(target.MonitorPath);
        var key = new ContextKey(from.Adapter, from.Id, to.Adapter, to.Id, new string(adapter.DevicePath),
            monitorPath, target.ConnectorInstance, target.Manufacturer, target.Product,
            to.Technology, to.Rotation, to.Scaling, to.RefreshNumerator, to.RefreshDenominator, to.Scanline,
            sourceMode, targetMode, color.Value.Encoding, color.Value.Bits, profile);
        var calibration = new CalibrationKey(key.Adapter, monitorPath, key.Connector, key.Manufacturer, key.Product, profile);
        return new GammaWindowsEndpoint(dc, HashContext(key), monitorPath, HashContext(calibration));
    }

    private static string HashContext<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static bool FindMode(ReadOnlySpan<Mode> modes, uint index, uint type, Luid adapter, uint id,
        out ModeKey key)
    {
        key = default;
        if (index >= modes.Length)
            return false;

        var mode = modes[(int)index];
        if (mode.Type != type || mode.Adapter != adapter || mode.Id != id)
            return false;

        // The native union holds five words for the source and twelve for the target signal.
        key = type == 1
            ? new(mode.Data[0], mode.Data[1], mode.Data[2], mode.Data[3], mode.Data[4])
            : new(mode.Data[0], mode.Data[1], mode.Data[2], mode.Data[3], mode.Data[4], mode.Data[5],
                mode.Data[6], mode.Data[7], mode.Data[8], mode.Data[9], mode.Data[10], mode.Data[11]);
        return true;
    }

    private static ColorInfo? GetColor(TargetPath target)
    {
        ColorInfo color = new() { Header = new(GetAdvancedColorInfo2, (uint)sizeof(ColorInfo), target.Adapter, target.Id) };
        if (DisplayConfigGetDeviceInfo(&color.Header) == 0)
            return color;

        // The older query lacks the mode enum. An inactive flag still confirms SDR.
        color.Header = new(9, (uint)sizeof(ColorInfo) - sizeof(uint), target.Adapter, target.Id);
        if (DisplayConfigGetDeviceInfo(&color.Header) != 0)
            return null;

        color.Mode = 0;
        if ((color.Flags & 4) != 0) // wideColorEnforced on the legacy request
            color.Mode = 1;
        return color;
    }

    internal static bool IsEligiblePath(int sourcePaths, bool available, uint technology, uint status) =>
        sourcePaths == 1 && available && (status & 0x20) == 0 &&
        technology is <= 6 or >= 8 and <= 14 or 18 or 0x80000000;

    internal static bool IsConfirmedSdr(uint mode, uint flags) =>
        mode == 0 && (flags & AdvancedColorActive) == 0;

    private static bool IsLocalConsole() =>
        GetSystemMetrics(RemoteSession) == 0 &&
        ProcessIdToSessionId(GetCurrentProcessId(), out uint session) &&
        session == WTSGetActiveConsoleSessionId();

    private static bool IsDefaultInputDesktop()
    {
        nint threadDesktop = GetThreadDesktop(GetCurrentThreadId());
        int receivesInput = 0;
        if (threadDesktop == 0 || !GetUserObjectInformation(threadDesktop, 6, &receivesInput, sizeof(int), out _) ||
            receivesInput == 0)
            return false;

        nint desktop = OpenInputDesktop(0, false, 1);
        if (desktop == 0)
            return false;

        try
        {
            char* name = stackalloc char[32];
            return GetUserObjectInformation(desktop, 2, name, 32 * sizeof(char), out _) &&
                string.Equals(new string(name), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    private static Profile? GetProfile(nint dc)
    {
        uint length = 260;
        var path = new StringBuilder((int)length);
        if (!GetICMProfile(dc, ref length, path))
        {
            if (Marshal.GetLastPInvokeError() != InsufficientBuffer || length <= path.Capacity || length > 32768)
                return null;

            path.EnsureCapacity((int)length);
            if (!GetICMProfile(dc, ref length, path))
                return null;
        }

        try
        {
            var file = new FileInfo(path.ToString());
            return new(file.FullName, file.Length, file.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public ushort[]? Read()
    {
        var ramp = new ushort[GammaRamp.Words];
        fixed (ushort* words = ramp)
            return GetDeviceGammaRamp(dc, words) ? ramp : null;
    }

    public bool Write(ushort[] ramp)
    {
        fixed (ushort* words = ramp)
            return SetDeviceGammaRamp(dc, words);
    }

    public void Dispose() => DeleteDC(dc);

    private sealed class IneligibleEndpoint : IGammaEndpoint
    {
        internal static readonly IneligibleEndpoint Instance = new();
        public string Context => "";
        public bool Eligible => false;
        public ushort[]? Read() => null;
        public bool Write(ushort[] ramp) => false;
        public void Dispose() { }
    }

    private sealed class GammaGuard(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    private sealed record Profile(string Path, long Length, DateTime Modified);
    private sealed record CalibrationKey(string Adapter, string Monitor, uint Connector, ushort Manufacturer,
        ushort Product, Profile Calibration);
    private sealed record ContextKey(Luid SourceAdapter, uint Source, Luid TargetAdapter, uint Target, string Adapter,
        string Monitor, uint Connector, ushort Manufacturer, ushort Product, uint Technology, uint Rotation,
        uint Scaling, uint RefreshNumerator, uint RefreshDenominator, uint Scanline, ModeKey SourceMode,
        ModeKey TargetMode, uint ColorEncoding, uint ColorBits, Profile Calibration);

    private readonly record struct ModeKey(uint A, uint B, uint C, uint D, uint E, uint F = 0, uint G = 0, uint H = 0,
        uint I = 0, uint J = 0, uint K = 0, uint L = 0);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int metric);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, void* info, uint size, out uint returned);

    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(nint token, int informationClass, void* info, uint size, out uint returned);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint process, out uint session);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint thread);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", ExactSpelling = true)]
    private static extern bool GetUserObjectInformation(nint handle, int index, void* output, uint length, out uint required);

    [DllImport("user32.dll")]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);

    [DllImport("gdi32.dll", EntryPoint = "CreateDCW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateDC(string driver, string? device, string? output, nint mode);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);

    [DllImport("gdi32.dll", EntryPoint = "GetICMProfileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetICMProfile(nint dc, ref uint length, StringBuilder path);

    [DllImport("gdi32.dll")]
    private static extern bool GetDeviceGammaRamp(nint dc, ushort* ramp);

    [DllImport("gdi32.dll")]
    private static extern bool SetDeviceGammaRamp(nint dc, ushort* ramp);
}
