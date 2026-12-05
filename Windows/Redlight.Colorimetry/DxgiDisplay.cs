using System.Runtime.InteropServices;

namespace Redlight.Colorimetry;

internal static unsafe class DxgiDisplay
{
    private static readonly Guid FactoryId = new("7b7166ec-21c7-44ae-b21a-c9ae321ae369");
    private static readonly Guid Output6Id = new("068346e8-aaec-4b84-add7-137f513f77a1");
    private const int EnumAdaptersSlot = 7;
    private const int EnumOutputsSlot = 7;
    private const int GetDesc1Slot = 27;
    private const uint SdrRgb = 0; // DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709

    private const uint PqRgb = 12; // DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020

    internal readonly record struct Description(DisplayChromaticities Colors, bool Sdr, uint ColorSpace,
        (int Left, int Top, int Right, int Bottom) Bounds, double MinimumLuminance, double PeakLuminance,
        double FullFrameLuminance);

    internal static bool IsPq(string deviceName, int left, int top, int right, int bottom) =>
        FindPq(deviceName, left, top, right, bottom).HasValue;

    internal static Description? FindPq(string deviceName, int left, int top, int right, int bottom)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(deviceName) || left >= right || top >= bottom)
            return null;

        Description? match = null;
        bool ambiguous = false;
        Scan((name, description) =>
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(name, deviceName) ||
                description.Bounds != (left, top, right, bottom))
                return false;

            ambiguous = match.HasValue;
            match = description;
            return ambiguous;
        });
        return !ambiguous && match is { ColorSpace: PqRgb } ? match : null;
    }

    internal static Description? Find(string deviceName)
    {
        Description? match = null;
        Scan((name, description) =>
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(name, deviceName))
                return false;
            match = description;
            return true;
        });
        return match;
    }

    internal static Dictionary<string, Description> ReadOutputs(HashSet<string> devices)
    {
        var outputs = new Dictionary<string, Description>(devices.Count, StringComparer.OrdinalIgnoreCase);
        if (devices.Count != 0)
            Scan((name, description) =>
            {
                if (devices.Contains(name))
                    outputs.TryAdd(name, description);
                return outputs.Count == devices.Count;
            });
        return outputs;
    }

    private static void Scan(Func<string, Description, bool> stopAfterOutput)
    {
        var id = FactoryId;
        if (CreateDXGIFactory(ref id, out var factory) < 0)
            return;

        try
        {
            for (uint adapterIndex = 0; Enumerate(factory, EnumAdaptersSlot, adapterIndex, out var adapter); adapterIndex++)
            {
                try
                {
                    for (uint outputIndex = 0; Enumerate(adapter, EnumOutputsSlot, outputIndex, out var output); outputIndex++)
                    {
                        try
                        {
                            if (Describe(output) is { } result && stopAfterOutput(result.Name, result.Value))
                                return;
                        }
                        finally
                        {
                            Release(output);
                        }
                    }
                }
                finally
                {
                    Release(adapter);
                }
            }
        }
        finally
        {
            Release(factory);
        }
    }

    internal static bool IsDefaultSrgb(this DisplayChromaticities colors) =>
        Near(colors.Red, .64, .33) && Near(colors.Green, .30, .60) &&
        Near(colors.Blue, .15, .06) && Near(colors.White, .3127, .3290);

    private static bool Near(Chromaticity point, double x, double y) =>
        Math.Abs(point.X - x) < .0005 && Math.Abs(point.Y - y) < .0005;

    private static bool Enumerate(nint instance, int slot, uint index, out nint result)
    {
        nint value;
        var call = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Method(instance, slot);
        var status = call(instance, index, &value);
        result = value;
        return status >= 0 && result != 0;
    }

    private static (string Name, Description Value)? Describe(nint output)
    {
        nint output6;
        var id = Output6Id;
        var query = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Method(output, 0);
        if (query(output, &id, &output6) < 0 || output6 == 0)
            return null;

        try
        {
            OutputDesc1 desc;
            var getDesc = (delegate* unmanaged[Stdcall]<nint, OutputDesc1*, int>)Method(output6, GetDesc1Slot);
            if (getDesc(output6, &desc) < 0 || desc.Attached == 0)
                return null;

            return (new string(desc.DeviceName), new(new(new(desc.Red[0], desc.Red[1]), new(desc.Green[0], desc.Green[1]),
                new(desc.Blue[0], desc.Blue[1]), new(desc.White[0], desc.White[1])), desc.ColorSpace == SdrRgb, desc.ColorSpace,
                (desc.DesktopRect[0], desc.DesktopRect[1], desc.DesktopRect[2], desc.DesktopRect[3]),
                desc.MinLuminance, desc.MaxLuminance, desc.MaxFullFrameLuminance));
        }
        finally
        {
            Release(output6);
        }
    }

    private static nint Method(nint instance, int index) => (*(nint**)instance)[index];

    private static void Release(nint instance) =>
        ((delegate* unmanaged[Stdcall]<nint, uint>)Method(instance, 2))(instance);

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDesc1
    {
        internal fixed char DeviceName[32];
        internal fixed int DesktopRect[4];
        internal int Attached;
        internal uint Rotation;
        internal nint Monitor;
        internal uint BitsPerColor;
        internal uint ColorSpace;
        internal fixed float Red[2];
        internal fixed float Green[2];
        internal fixed float Blue[2];
        internal fixed float White[2];
        internal float MinLuminance;
        internal float MaxLuminance;
        internal float MaxFullFrameLuminance;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory(ref Guid iid, out nint factory);
}
