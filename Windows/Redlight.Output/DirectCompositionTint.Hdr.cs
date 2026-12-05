using System.Runtime.InteropServices;
using static Redlight.Output.NativeMethods;

namespace Redlight.Output;

internal sealed unsafe partial class DirectCompositionTint
{
    private static readonly Guid DxgiFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    private static readonly Guid DxgiSwapChain3 = new("94d99bdb-f1f8-4ab0-b236-7da0170edab1");

    internal Surface CreateHdr(nint window) => new(this, window, hdr: true);

    private nint CreateHdrSwapChain()
    {
        nint dxgi = 0, adapter = 0, factory = 0, swapChain = 0, swapChain3 = 0;
        try
        {
            dxgi = Query(d3d, DxgiDevice);
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgi, 7))(dxgi, &adapter), "Get HDR tint DXGI adapter");
            Guid iid = DxgiFactory2;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(adapter, 6))(
                adapter, &iid, &factory), "Get HDR tint DXGI factory");

            // DWM composes Advanced Color through a flip-model swap chain. The 1x1
            // texture is scaled by its DirectComposition visual to the monitor bounds.
            const uint fp16 = 10, renderTargetOutput = 0x20, stretch = 0, flipSequential = 3, premultiplied = 1;
            var description = new SwapChainDescription(1, 1, fp16, 0, 1, 0, renderTargetOutput, 2,
                stretch, flipSequential, premultiplied, 0);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, SwapChainDescription*, nint, nint*, int>)Slot(factory, 24))(
                factory, d3d, &description, 0, &swapChain), "Create FP16 composition tint swap chain");

            // Explicitly tag the FP16 content RGB_FULL_G10_NONE_P709 (linear scRGB).
            swapChain3 = Query(swapChain, DxgiSwapChain3);
            const int scRgb = 1;
            Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(swapChain3, 38))(
                swapChain3, scRgb), "Set HDR tint scRGB color space");
            nint result = swapChain;
            swapChain = 0;
            return result;
        }
        finally
        {
            Release(ref swapChain3);
            Release(ref swapChain);
            Release(ref factory);
            Release(ref adapter);
            Release(ref dxgi);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SwapChainDescription(uint Width, uint Height, uint Format, int Stereo,
        uint SampleCount, uint SampleQuality, uint BufferUsage, uint BufferCount, uint Scaling,
        uint SwapEffect, uint AlphaMode, uint Flags);

    internal sealed partial class Surface
    {
        internal void UpdateHdr(Rect bounds, HdrTint tint, bool resized, bool recolored)
        {
            if (!device.IsValid())
                throw new COMException("Windows lost the DirectComposition device.");
            if (resized)
                Resize(bounds);
            if (recolored)
                PresentHdrPixel(tint);
            if (resized)
                Commit();
        }

        private void PresentHdrPixel(HdrTint tint)
        {
            nint buffer = 0;
            Guid iid = D3DTexture2D;
            try
            {
                Check(((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)Slot(pixels, 9))(
                    pixels, 0, &iid, &buffer), "Get HDR tint back buffer");
                nint context = device.context;
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, HdrTint*, uint, uint, void>)Slot(context, 48))(
                    context, buffer, 0, 0, &tint, (uint)sizeof(HdrTint), 0);
                Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Slot(pixels, 8))(pixels, 0, 0), "Present HDR tint");
            }
            finally { Release(ref buffer); }
        }
    }
}
