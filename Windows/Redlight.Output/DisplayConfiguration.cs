using System.Runtime.InteropServices;

namespace Redlight.Output;

internal sealed record HdrProfileTarget(string MonitorPath, DisplayConfiguration.Luid TargetAdapter, uint SourceId);

internal static unsafe partial class DisplayConfiguration
{
    internal const uint OnlyActivePaths = 2;
    internal const uint GetAdvancedColorInfo2 = 15;
    internal const uint AdvancedColorActive = 2;
    private const int InsufficientBuffer = 122;

    internal static (Path[] Paths, Mode[] Modes)? QueryActive(uint flags, uint maxPaths = uint.MaxValue,
        uint maxModes = uint.MaxValue)
    {
        flags |= OnlyActivePaths;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount) != 0 ||
                pathCount == 0 || pathCount > maxPaths || modeCount > maxModes)
                return null;

            var paths = new Path[pathCount];
            var modes = new Mode[modeCount];
            int result = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, 0);
            if (result == InsufficientBuffer)
                continue;
            if (result != 0)
                return null;

            if (pathCount != paths.Length)
                Array.Resize(ref paths, (int)pathCount);
            if (modeCount != modes.Length)
                Array.Resize(ref modes, (int)modeCount);
            return (paths, modes);
        }
        return null;
    }

    internal enum ColorMode { Unknown, Sdr, AdvancedColor, Hdr }

    internal sealed record Output(string MonitorPath, string FriendlyName, ColorMode Mode, bool? InternalPanel,
        Luid SourceAdapter, uint SourceId, Luid TargetAdapter, uint TargetId);

    internal static ColorMode ClassifyColorMode(uint mode, uint flags) => (mode, flags & AdvancedColorActive) switch
    {
        (0, 0) => ColorMode.Sdr,
        (1, AdvancedColorActive) => ColorMode.AdvancedColor,
        (2, AdvancedColorActive) => ColorMode.Hdr,
        _ => ColorMode.Unknown
    };

    // DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY. Indirect, wireless, and unknown
    // targets have no physical connector from which to identify a built-in panel.
    internal static bool? InternalPanel(uint technology) => technology switch
    {
        6 or 11 or 13 or 0x80000000 => true, // LVDS, embedded DisplayPort, embedded UDI, internal
        <= 5 or 8 or 9 or 10 or 12 or 14 or 18 => false, // external physical connectors
        _ => null,
    };

    internal static IReadOnlyDictionary<string, List<Output>> ActiveOutputs() =>
        TryActiveOutputs() ?? new Dictionary<string, List<Output>>(StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyDictionary<string, List<Output>>? TryActiveOutputs()
    {
        if (QueryActive(OnlyActivePaths, 128, 512) is not { } configuration || configuration.Paths.Length == 0)
            return null;
        var outputs = new Dictionary<string, List<Output>>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in configuration.Paths)
        {
            var source = new SourceName { Header = new(1, (uint)sizeof(SourceName), path.Source.Adapter, path.Source.Id) };
            if (DisplayConfigGetDeviceInfo(&source.Header) != 0 || ReadName(source.Name, 32) is not { } sourceName)
                return null;

            var target = new TargetName { Header = new(2, (uint)sizeof(TargetName), path.Target.Adapter, path.Target.Id) };
            bool knownTarget = DisplayConfigGetDeviceInfo(&target.Header) == 0;
            var mode = path.Target.Available != 0 ? ReadColorMode(path.Target) : ColorMode.Unknown;
            if (!outputs.TryGetValue(sourceName, out var targets))
            {
                targets = [];
                outputs.Add(sourceName, targets);
            }
            targets.Add(new(knownTarget ? ReadName(target.MonitorPath, 128) ?? "" : "",
                knownTarget ? ReadName(target.Friendly, 64) ?? "" : "", mode,
                path.Target.Available != 0 ? InternalPanel(path.Target.Technology) : null,
                path.Source.Adapter, path.Source.Id, path.Target.Adapter, path.Target.Id));
        }
        return outputs;
    }

    internal static bool InventorySourcesChanged(IReadOnlySet<string>? previous,
        IReadOnlyDictionary<string, List<Output>>? current) =>
        current is null ? previous is not null : previous is null || !previous.SetEquals(current.Keys);

    internal static bool HasSourceMode(Mode[] modes, SourcePath source, uint flags)
    {
        // On a virtual-mode-aware query Windows can return a packed source index for
        // an independent monitor with PATH_ACTIVE alone and INVALID_CLONE_GROUP_ID
        // in the low word. Treat only that sentinel as packed without the support flag.
        bool packed = (flags & 8 /* DISPLAYCONFIG_PATH_SUPPORT_VIRTUAL_MODE */) != 0 ||
            (source.ModeIndex & 0xffff) == 0xffff;
        uint index = packed ? source.ModeIndex >> 16 : source.ModeIndex;
        return index < modes.Length && modes[index].Type == 1 && modes[index].Adapter == source.Adapter &&
            modes[index].Id == source.Id;
    }

    internal static string? ReadName(char* buffer, int capacity)
    {
        var chars = new ReadOnlySpan<char>(buffer, capacity);
        int end = chars.IndexOf('\0');
        return end > 0 ? new string(chars[..end]) : null;
    }

    // Matrix identities describe physical coverage, independently of the UI's logical source key.
    // Singleton keys retain the v1 journal format. A clone binds the source and every physical member.
    internal static string? MatrixKey(IReadOnlyList<Output>? targets, IReadOnlyCollection<string>? gdiPaths = null)
    {
        if (targets is not { Count: > 0 } || targets.Count > 32)
            return null;
        var first = targets[0];
        if (targets.Count == 1)
        {
            // Some drivers supply no monitor interface through legacy GDI. Preserve the
            // independently confirmed CCD singleton unless GDI reports a contradictory path.
            if (first.Mode != ColorMode.Sdr || string.IsNullOrWhiteSpace(first.MonitorPath) || gdiPaths?.Count > 1)
                return null;
            if (gdiPaths is { Count: 1 } && gdiPaths.First() is { Length: > 0 } path &&
                !path.Equals(first.MonitorPath, StringComparison.OrdinalIgnoreCase))
                return null;
            return "windows:monitor:" + first.MonitorPath.ToUpperInvariant();
        }

        var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetIds = new HashSet<(Luid, uint)>();
        foreach (var target in targets)
        {
            if (target.Mode != ColorMode.Sdr || target.SourceAdapter != first.SourceAdapter ||
                target.SourceId != first.SourceId || string.IsNullOrWhiteSpace(target.MonitorPath) ||
                !paths.Add(target.MonitorPath.ToUpperInvariant()) || !targetIds.Add((target.TargetAdapter, target.TargetId)))
                return null;
        }
        if (gdiPaths is not null && (paths.Count != gdiPaths.Count || !paths.SetEquals(gdiPaths)))
            return null;

        var membership = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(paths);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(membership));
        return $"windows:clone:{first.SourceAdapter.High:X8}{first.SourceAdapter.Low:X8}:{first.SourceId:X8}:{hash}";
    }

    internal static ColorMode ReadColorMode(TargetPath target)
    {
        var color = new ColorInfo { Header = new(GetAdvancedColorInfo2, (uint)sizeof(ColorInfo), target.Adapter, target.Id) };
        if (DisplayConfigGetDeviceInfo(&color.Header) == 0)
            return ClassifyColorMode(color.Mode, color.Flags);

        // Legacy APIs can confirm SDR only when advanced and wide color are both inactive.
        color.Header = new(9, (uint)sizeof(ColorInfo) - sizeof(uint), target.Adapter, target.Id);
        return DisplayConfigGetDeviceInfo(&color.Header) == 0 && (color.Flags & (AdvancedColorActive | 4)) == 0
            ? ColorMode.Sdr : ColorMode.Unknown;
    }

    internal static ColorMode SourceColorMode(IReadOnlyList<Output>? targets)
    {
        if (targets is not { Count: > 0 })
            return ColorMode.Unknown;

        ColorMode mode = targets[0].Mode;
        return targets.All(target => target.Mode == mode) ? mode :
            targets.Any(target => target.Mode is ColorMode.AdvancedColor or ColorMode.Hdr)
                ? ColorMode.AdvancedColor : ColorMode.Unknown;
    }

    internal static HdrProfileTarget? FindProfileTarget(string monitorPath) => FindProfileTarget(monitorPath, false);

    internal static HdrProfileTarget? FindHdrProfileTarget(string monitorPath) => FindProfileTarget(monitorPath, true);

    private static HdrProfileTarget? FindProfileTarget(string monitorPath, bool requireHdr) =>
        ResolveProfileTarget(ActiveOutputs(), monitorPath, requireHdr);

    internal static HdrProfileTarget? ResolveProfileTarget(IReadOnlyDictionary<string, List<Output>> sources,
        string monitorPath, bool requireHdr)
    {
        if (string.IsNullOrWhiteSpace(monitorPath))
            return null;

        var matches = sources.Values.Where(targets =>
            targets.Any(output => string.Equals(output.MonitorPath, monitorPath, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matches is not [[var target]] || target.InternalPanel is null || (requireHdr && target.Mode != ColorMode.Hdr))
            return null;

        // WCS indexes a display by the target adapter and source ID. Reject layouts where this pair is ambiguous.
        if (sources.Values.SelectMany(targets => targets).Count(output =>
            output.TargetAdapter == target.TargetAdapter && output.SourceId == target.SourceId) != 1)
            return null;
        return ProfileTarget(target);
    }

    internal static HdrProfileTarget ProfileTarget(Output output) =>
        new(output.MonitorPath, output.TargetAdapter, output.SourceId);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Luid(uint Low, int High);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct DeviceHeader(uint Type, uint Size, Luid Adapter, uint Id);

    [StructLayout(LayoutKind.Sequential)]
    internal struct ColorInfo
    {
        internal DeviceHeader Header;
        internal uint Flags, Encoding, Bits, Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SourceName
    {
        internal DeviceHeader Header;
        internal fixed char Name[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TargetName
    {
        internal DeviceHeader Header;
        internal uint Flags, Technology;
        internal ushort Manufacturer, Product;
        internal uint ConnectorInstance;
        internal fixed char Friendly[64];
        internal fixed char MonitorPath[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterName
    {
        internal DeviceHeader Header;
        internal fixed char DevicePath[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SourcePath
    {
        internal Luid Adapter;
        internal uint Id, ModeIndex, Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TargetPath
    {
        internal Luid Adapter;
        internal uint Id, ModeIndex, Technology, Rotation, Scaling, RefreshNumerator, RefreshDenominator, Scanline;
        internal int Available;
        internal uint Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Path
    {
        internal SourcePath Source;
        internal TargetPath Target;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Mode
    {
        internal uint Type, Id;
        internal Luid Adapter;
        internal fixed uint Data[12];
    }

    [DllImport("user32.dll")]
    internal static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32.dll")]
    internal static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] Path[] paths,
        ref uint modeCount, [Out] Mode[] modes, nint topology);

    [DllImport("user32.dll")]
    internal static extern int DisplayConfigGetDeviceInfo(DeviceHeader* request);
}
