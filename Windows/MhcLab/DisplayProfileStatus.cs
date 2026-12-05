using System.Globalization;
using System.Runtime.InteropServices;

namespace Redlight.MhcLab;

internal static class DisplayProfileStatus
{
    private const int IccType = 0;
    private const int StandardDisplayColorMode = 7;
    private const int ExtendedDisplayColorMode = 8;

    internal static int Print(string targetAdapterLuid, string sourceId)
    {
        var parts = targetAdapterLuid.Split(':');
        if (parts is not [var highPart, var lowPart] || highPart.Length != 8 || lowPart.Length != 8 ||
            !int.TryParse(highPart, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var high) ||
            !uint.TryParse(lowPart, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var low) ||
            !uint.TryParse(sourceId, NumberStyles.None, CultureInfo.InvariantCulture, out var source))
            throw new InvalidDataException("Use targetAdapterLuid and sourceId from a fresh DisplayLab inventory.");

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
        {
            Console.Error.WriteLine("Profile status requires Windows 11 24H2 or newer.");
            return 1;
        }

        var adapter = new Luid(low, high);
        var result = ColorProfileGetDisplayUserScope(adapter, source, out var scope);
        if (result != 0 || scope is < 0 or > 1)
        {
            Console.Error.WriteLine($"Could not query profile scope (HRESULT 0x{result:X8}, scope {scope}).");
            return 1;
        }

        Console.WriteLine($"Scope: {(scope == 0 ? "system-wide" : "current-user")}");
        PrintDefault("STANDARD", scope, adapter, source, StandardDisplayColorMode);
        PrintDefault("EXTENDED", scope, adapter, source, ExtendedDisplayColorMode);
        return 0;
    }

    private static void PrintDefault(string label, int scope, Luid adapter, uint source, int subtype)
    {
        var result = ColorProfileGetDisplayDefault(scope, adapter, source, IccType, subtype, out var name);
        try
        {
            var value = result == 0 ? Marshal.PtrToStringUni(name) : null;
            Console.WriteLine(!string.IsNullOrEmpty(value)
                ? $"{label}: {value}"
                : $"{label}: no named default returned (HRESULT 0x{result:X8})");
        }
        finally
        {
            if (name != IntPtr.Zero)
                LocalFree(name);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Luid(uint lowPart, int highPart)
    {
        private readonly uint low = lowPart;
        private readonly int high = highPart;
    }

    [DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDisplayUserScope(Luid targetAdapter, uint source, out int scope);

    [DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDisplayDefault(
        int scope, Luid targetAdapter, uint source, int type, int subtype, out IntPtr profileName);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
