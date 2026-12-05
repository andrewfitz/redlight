using System.Runtime.InteropServices;
using static Redlight.Output.NativeMethods;

namespace Redlight.Output;

/// <summary>A color-only composition tree. It never samples the desktop.</summary>
internal sealed unsafe partial class DirectCompositionTint : IDisposable
{
    private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid DxgiAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");
    private static readonly Guid DxgiSurface = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");
    private static readonly Guid DCompDevice = new("c37ea93a-e7aa-450d-b16f-9746cb0407f3");

    private nint d3d, context, composition;
    internal string Adapter { get; }

    internal DirectCompositionTint(bool useWarp = false)
    {
        try
        {
            const uint hardware = 1, warp = 5, bgraSupport = 0x20, sdkVersion = 7;
            Check(D3D11CreateDevice(0, useWarp ? warp : hardware, 0, bgraSupport, 0, 0, sdkVersion,
                out d3d, 0, out context), "Create D3D11 tint device");

            nint dxgi = Query(d3d, DxgiDevice);
            try
            {
                Adapter = ReadAdapter(dxgi, requireHardware: !useWarp);
                Check(DCompositionCreateDevice(dxgi, in DCompDevice, out composition),
                    "Create DirectComposition device");
            }
            finally { Release(ref dxgi); }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal bool IsValid()
    {
        int valid = 0;
        return ((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(composition, 26))(composition, &valid) >= 0
            && valid != 0;
    }

    internal Surface Create(nint window) => new(this, window);

    internal sealed partial class Surface : IDisposable
    {
        private readonly DirectCompositionTint device;
        private nint target, visual, pixels, opacity;

        internal Surface(DirectCompositionTint device, nint window, bool hdr = false)
        {
            this.device = device;
            nint composition = device.composition;
            try
            {
                nint result = 0;
                int hr = ((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)Slot(composition, 6))(
                    composition, window, 1, &result);
                target = result;
                Check(hr, "Create DirectComposition window target");
                result = 0;
                hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(composition, 7))(composition, &result);
                visual = result;
                Check(hr, "Create DirectComposition visual");
                if (hdr)
                {
                    pixels = device.CreateHdrSwapChain();
                }
                else
                {
                    const int bgra8 = 87, premultiplied = 1;
                    result = 0;
                    hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, int, int, nint*, int>)Slot(composition, 8))(
                        composition, 1, 1, bgra8, premultiplied, &result);
                    pixels = result;
                    Check(hr, "Create DirectComposition tint surface");
                    result = 0;
                    hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(composition, 23))(composition, &result);
                    opacity = result;
                    Check(hr, "Create DirectComposition opacity effect");
                    Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(visual, 10))(visual, opacity), "Set visual effect");
                }

                Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(visual, 15))(visual, pixels), "Set visual content");
                const int nearestNeighbor = 0, hardBorder = 1;
                Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(visual, 11))(visual, nearestNeighbor), "Set tint sampling");
                Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(visual, 12))(visual, hardBorder), "Set tint border");
                Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(target, 3))(target, visual), "Set DirectComposition root");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Update(Rect bounds, OverlayTint tint, bool resized, bool recolored, bool alphaChanged)
        {
            if (!device.IsValid())
                throw new COMException("Windows lost the DirectComposition device.");
            if (resized)
                Resize(bounds);
            if (recolored)
                WritePixel(tint.ColorRef);
            if (alphaChanged)
            {
                // Keep the RGB pixel opaque and apply global opacity separately to match the layered tint.
                Check(((delegate* unmanaged[Stdcall]<nint, float, int>)Slot(opacity, 4))(
                    opacity, tint.Alpha / (float)byte.MaxValue), "Set tint opacity");
            }
            if (resized || recolored || alphaChanged)
                Commit();
        }

        private void Resize(Rect bounds)
        {
            float* matrix = stackalloc float[6] { bounds.Width, 0, 0, bounds.Height, 0, 0 };
            // The constant matrix overload follows the IDCompositionTransform overload in the COM ABI.
            Check(((delegate* unmanaged[Stdcall]<nint, float*, int>)Slot(visual, 8))(visual, matrix), "Scale tint to monitor");
        }

        private void Commit() =>
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(device.composition, 3))(device.composition), "Commit tint");

        private void WritePixel(uint colorRef)
        {
            nint texture = 0, dxgiSurface = 0;
            Point offset = default;
            Guid iid = DxgiSurface;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, Point*, int>)Slot(pixels, 3))(
                pixels, 0, &iid, &dxgiSurface, &offset), "Begin tint surface draw");
            try
            {
                texture = Query(dxgiSurface, D3DTexture2D);
                uint bgra = OpaqueBgra(colorRef);
                var box = new Box((uint)offset.X, (uint)offset.Y, 0, (uint)offset.X + 1, (uint)offset.Y + 1, 1);
                nint context = device.context;
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, Box*, uint*, uint, uint, void>)Slot(context, 48))(
                    context, texture, 0, &box, &bgra, sizeof(uint), 0);
            }
            finally
            {
                Release(ref texture);
                Release(ref dxgiSurface);
                Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(pixels, 4))(pixels), "End tint surface draw");
            }
        }

        public void Dispose()
        {
            Release(ref target);
            Release(ref visual);
            Release(ref pixels);
            Release(ref opacity);
        }
    }

    internal static uint OpaqueBgra(uint colorRef) =>
        0xff000000 | ((colorRef & 0xff) << 16) | (colorRef & 0xff00) | ((colorRef >> 16) & 0xff);

    private static readonly Guid D3DTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private static string ReadAdapter(nint dxgi, bool requireHardware)
    {
        nint adapter = 0, adapter1 = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgi, 7))(dxgi, &adapter), "Get DXGI adapter");
            adapter1 = Query(adapter, DxgiAdapter1);
            var description = new AdapterDescription();
            Check(((delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)Slot(adapter1, 10))(
                adapter1, &description), "Get DXGI adapter description");
            string name = new string(description.Name, 0, 128).TrimEnd('\0', ' ');
            string identity = $"{name} ({description.VendorId:X4}:{description.DeviceId:X4}, flags 0x{description.Flags:X})";
            if (requireHardware && !IsHardwareAdapter(name, description.VendorId, description.DeviceId, description.Flags))
                throw new COMException($"The selected DXGI adapter is software or remote: {identity}.");
            return identity;
        }
        finally
        {
            Release(ref adapter1);
            Release(ref adapter);
        }
    }

    internal static bool IsHardwareAdapter(string name, uint vendorId, uint deviceId, uint flags)
    {
        const uint remoteOrSoftware = 0x3;
        // The primary Microsoft Basic Render Driver may have attached outputs and omit the SOFTWARE flag.
        const uint microsoft = 0x1414, basicRender = 0x008C;
        return (flags & remoteOrSoftware) == 0 && (vendorId != microsoft || deviceId != basicRender) &&
            !name.StartsWith("Microsoft Basic Render Driver", StringComparison.OrdinalIgnoreCase) &&
            !name.StartsWith("Microsoft Basic Display Adapter", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        Release(ref composition);
        Release(ref context);
        Release(ref d3d);
    }

    // Slots are from the Windows SDK interfaces, including their IUnknown/base methods.
    private static nint Slot(nint instance, int slot) => (*(nint**)instance)[slot];

    private static nint Query(nint instance, Guid iid)
    {
        nint result = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(instance, 0))(instance, &iid, &result),
            $"Query native rendering interface {iid}");
        return result;
    }

    private static void Release(ref nint instance)
    {
        nint pointer = instance;
        instance = 0;
        if (pointer != 0)
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(pointer, 2))(pointer);
    }

    private static void Check(int hr, string operation)
    {
        if (hr < 0)
            throw new COMException($"{operation} failed (0x{hr:X8}).", hr);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Box(uint Left, uint Top, uint Front, uint Right, uint Bottom, uint Back);
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDescription
    {
        internal fixed char Name[128];
        internal uint VendorId, DeviceId;
        private uint subSysId, revision;
        private nuint dedicatedVideoMemory, dedicatedSystemMemory, sharedSystemMemory;
        private uint adapterLuidLow;
        private int adapterLuidHigh;
        internal uint Flags;
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelsCount, uint sdkVersion, out nint device, nint featureLevel, out nint context);

    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern int DCompositionCreateDevice(nint dxgiDevice, in Guid iid, out nint device);
}
