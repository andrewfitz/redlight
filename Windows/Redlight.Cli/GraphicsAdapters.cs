using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Redlight.Cli;

internal static class GraphicsAdapters
{
    private const uint AttachedToDesktop = 1;
    private const string MachineKeyPrefix = @"\Registry\Machine\";

    internal sealed record Adapter(string Name, string? DriverVersion);

    [SupportedOSPlatform("windows")]
    internal static Adapter[] Read()
    {
        var adapters = new List<Adapter>();
        for (uint index = 0; index < 128; index++)
        {
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(null, index, ref device, 0))
                break;
            if ((device.Flags & AttachedToDesktop) != 0 && !string.IsNullOrWhiteSpace(device.Description))
                adapters.Add(new(device.Description, GetDriverVersion(device.Key)));
        }
        return adapters.Distinct().ToArray();
    }

    [SupportedOSPlatform("windows")]
    private static string? GetDriverVersion(string deviceKey)
    {
        if (!deviceKey.StartsWith(MachineKeyPrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(deviceKey[MachineKeyPrefix.Length..]);
            return key?.GetValue("DriverVersion") as string;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        internal int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Description;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Key;
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice displayDevice, uint flags);
}
