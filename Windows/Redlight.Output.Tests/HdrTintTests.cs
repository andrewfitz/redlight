using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Redlight.Engine;
using Redlight.Output;
using static Redlight.Output.NativeMethods;

internal static class HdrTintTests
{
    private static readonly DisplayEffect Neutral = new("test", true, 100, 100, 100, false);

    internal static void Run()
    {
        Require(Marshal.SizeOf<HdrTint>() == 8, "The swap-chain pixel must be four contiguous half floats.");
        Require(HdrTint.For(Neutral, 1000).IsTransparent, "Neutral HDR must remove the overlay.");
        var warm = Neutral with { Color = 60 };
        Require(HdrTint.For(warm with { Enabled = false }, 1000).IsTransparent &&
            HdrTint.For(warm, 0).IsTransparent && HdrTint.For(warm, uint.MaxValue).IsTransparent,
            "An inactive tint or invalid SDR white must produce no overlay.");
        Require(HdrTint.For(Neutral with { Inverted = true, Saturation = 0 }, 1000).IsTransparent,
            "Unsupported requests must produce no unrelated overlay.");

        var reference = HdrTint.For(warm, 1000);
        var boosted = HdrTint.For(warm, 2500);
        Require(boosted.Alpha == reference.Alpha && (float)boosted.Red > 1 &&
            Near((float)boosted.Red, (float)reference.Red * 2.5f) &&
            Near((float)boosted.Green, (float)reference.Green * 2.5f),
            "The scRGB pixel must scale linear RGB with SDR white, retain values over one, and leave alpha unchanged.");
        Require(Near(Composite(boosted.Red, 2.5f, boosted.Alpha), 2.5f) &&
            Near(Composite(boosted.Green, 2.5f, boosted.Alpha), 0.796f) &&
            Near(Composite(boosted.Blue, 2.5f, boosted.Alpha), 2.5f * 38 / 255),
            "Source-over must approximate the SDR-white patch in linear light, with the contrast floor applied.");
        Require(Composite(boosted.Blue, 12.5f, boosted.Alpha) > 1 &&
            Composite(boosted.Red, 20, boosted.Alpha) > Composite(boosted.Red, 12.5f, boosted.Alpha),
            "Source-over must preserve highlight headroom and ordering above SDR white.");

        var dim = HdrTint.For(Neutral with { Whitepoint = 70 }, 2500);
        Require(!dim.IsTransparent && dim.Red == (Half)0 && dim.Green == (Half)0 && dim.Blue == (Half)0,
            "Neutral dimming must use black, preserve black, and attenuate highlights uniformly.");
        Console.WriteLine("HDR tint verified linear scRGB encoding, reference white scaling, alpha, and highlight headroom.");
    }

    [SupportedOSPlatform("windows10.0.15063")]
    internal static void RunWarp()
    {
        const int origin = 48, size = 32;
        using var swatch = new DesktopSwatch(originX: origin, originY: origin);
        Console.WriteLine("Checking the white-patch baseline before creating the FP16 overlay.");
        swatch.WaitFor(pixel => pixel == 0xffffff);
        using var tint = new DirectCompositionTint(useWarp: true);
        var window = CreateWindowEx(OverlayStyle | NoRedirectionBitmap, "Static", "Redlight FP16 test tint",
            Popup, origin, origin, size, size, 0, 0, GetModuleHandle(0), 0);
        if (window == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            Require(SetLayeredWindowAttributes(window, 0, byte.MaxValue, 2), "The FP16 test could not initialize the overlay window.");
            using var surface = tint.CreateHdr(window);
            var bounds = new Rect(origin, origin, origin + size, origin + size);
            surface.UpdateHdr(bounds, HdrTint.For(Neutral with { Color = 60 }, 1000), resized: true, recolored: true);
            Require(SetWindowPos(window, Topmost, origin, origin, size, size, ShowWithoutActivating),
                "The FP16 test could not show the overlay window.");
            uint warm = swatch.WaitFor(pixel => (pixel & 255) > ((pixel >> 8) & 255) + 10 &&
                ((pixel >> 8) & 255) > ((pixel >> 16) & 255) + 10);
            Console.WriteLine($"Warm overlay COLORREF 0x{warm:X8}.");

            surface.UpdateHdr(bounds, new HdrTint((Half)0, (Half)0, (Half)0, (Half)0.5f),
                resized: false, recolored: true);
            uint dim = swatch.WaitFor(pixel => (pixel & 255) is > 90 and < 225 &&
                (pixel & 255) == ((pixel >> 8) & 255) && (pixel & 255) == ((pixel >> 16) & 255));
            Console.WriteLine($"Dim overlay COLORREF 0x{dim:X8}.");

            surface.UpdateHdr(bounds, default, resized: false, recolored: true);
            swatch.WaitFor(pixel => pixel == 0xffffff);
            Console.WriteLine("Native WARP FP16 scRGB composition showed warmth, dimming, and restored the source patch.");
        }
        finally { DestroyWindow(window); }
    }

    private static float Composite(Half source, float backdrop, Half alpha) =>
        (float)source + backdrop * (1 - (float)alpha);

    private static bool Near(float left, float right) => Math.Abs(left - right) < 0.002f;

    private static void Require(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }
}
