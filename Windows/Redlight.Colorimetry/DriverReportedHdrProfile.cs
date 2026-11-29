using System.Buffers.Binary;
using System.Text;

namespace Redlight.Colorimetry;

internal static class DriverReportedHdrProfile
{
    private const int FixedOne = 65536;
    private const byte ProfileVersion = 4;
    private const double PqMaximumLuminance = 10000;
    private const double D65X = .3127;
    private const double D65Y = .3290;
    private const double D65Tolerance = .005;
    private const string Description = "Redlight HDR baseline (driver-reported)";

    internal static byte[]? TryCreate(
        DisplayChromaticities colors, double minimumLuminance, double peakLuminance, double fullFrameLuminance)
    {
        // DXGI can substitute standard SDR values for missing or invalid EDID metadata.
        // Canonical sRGB with a single luminance ceiling can be that substitution.
        if ((colors.IsDefaultSrgb() && peakLuminance == fullFrameLuminance) ||
            !Valid(colors.Red) || !Valid(colors.Green) ||
            !Valid(colors.Blue) || !NearD65(colors.White) ||
            !double.IsFinite(minimumLuminance) || !double.IsFinite(peakLuminance) ||
            !double.IsFinite(fullFrameLuminance) || minimumLuminance < 0 ||
            fullFrameLuminance <= minimumLuminance || peakLuminance < fullFrameLuminance ||
            peakLuminance > PqMaximumLuminance ||
            Fixed(fullFrameLuminance) <= Fixed(minimumLuminance))
            return null;

        var primaries = new Matrix3(NormalizedXyz(colors.Red), NormalizedXyz(colors.Green), NormalizedXyz(colors.Blue));
        var white = NormalizedXyz(colors.White);
        if (!primaries.TryInverse(out var inverse))
            return null;
        var gains = inverse.Apply(white);
        if (gains is not { X: > 0, Y: > 0, Z: > 0 })
            return null;

        var red = gains.X * primaries.Red;
        var green = gains.Y * primaries.Green;
        var blue = gains.Z * primaries.Blue;
        if (Fixed(red.Y) <= 0 || Fixed(green.Y) <= 0 || Fixed(blue.Y) <= 0)
            return null;

        var mhc = new byte[36];
        "MHC2"u8.CopyTo(mhc);
        Store(mhc, 12, Fixed(minimumLuminance));
        Store(mhc, 16, Fixed(peakLuminance));

        // The MHC convention stores native xy here and uses an identity chad.
        // The D50 header illuminant still identifies the ICC PCS. Keep the
        // reported white in the tag, even when it differs slightly from D65.
        // Identity TRCs serve as structural tags. Windows controls HDR encoding.
        var curve = new byte[12];
        "curv"u8.CopyTo(curve);
        var adaptation = new byte[44];
        "sf32"u8.CopyTo(adaptation);
        Store(adaptation, 8, FixedOne);
        Store(adaptation, 24, FixedOne);
        Store(adaptation, 40, FixedOne);
        return WriteProfile([
            ("desc", IccDisplayEnvelope.Description(ProfileVersion, Description)),
            ("cprt", IccDisplayEnvelope.Description(ProfileVersion, "Created by Redlight")),
            ("rXYZ", Xyz(red)), ("gXYZ", Xyz(green)), ("bXYZ", Xyz(blue)), ("wtpt", Xyz(white)),
            ("rTRC", curve), ("gTRC", curve), ("bTRC", curve), ("chad", adaptation),
            ("lumi", Xyz(new(0, fullFrameLuminance, 0))), ("MHC2", mhc)
        ]);
    }

    private static bool Valid(Chromaticity xy) =>
        xy.X > 0 && xy.Y >= 1d / FixedOne && xy.X + xy.Y <= 1 + 1e-7;

    // Use this Windows HDR profile convention only around its nominal D65 white.
    private static bool NearD65(Chromaticity white)
    {
        double x = white.X - D65X;
        double y = white.Y - D65Y;
        return x * x + y * y <= D65Tolerance * D65Tolerance;
    }

    private static Tristimulus NormalizedXyz(Chromaticity xy) =>
        new(xy.X / xy.Y, 1, Math.Max(0, 1 - xy.X - xy.Y) / xy.Y);

    private static byte[] WriteProfile((string Name, byte[] Bytes)[] tags)
    {
        var offset = 132 + 12 * tags.Length;
        var bytes = new byte[offset + tags.Sum(tag => Align(tag.Bytes.Length))];
        Store(bytes, 0, bytes.Length);
        bytes[8] = ProfileVersion;
        bytes[9] = 0x30;
        "mntrRGB XYZ "u8.CopyTo(bytes.AsSpan(12));
        // A fixed creation date makes the same driver metadata produce the same ICC.
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(24), 2026);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(28), 1);
        "acspMSFT"u8.CopyTo(bytes.AsSpan(36));
        Store(bytes, 68, Fixed(.9642));
        Store(bytes, 72, Fixed(1));
        Store(bytes, 76, Fixed(.8249));
        Store(bytes, 128, tags.Length);

        for (var index = 0; index < tags.Length; index++)
        {
            var (name, tag) = tags[index];
            var entry = 132 + 12 * index;
            Encoding.ASCII.GetBytes(name, bytes.AsSpan(entry, 4));
            Store(bytes, entry + 4, offset);
            Store(bytes, entry + 8, tag.Length);
            tag.CopyTo(bytes, offset);
            offset += Align(tag.Length);
        }

        IccDisplayEnvelope.ProfileId(bytes).CopyTo(bytes, 84);
        return bytes;
    }

    private static byte[] Xyz(Tristimulus xyz)
    {
        var tag = new byte[20];
        "XYZ "u8.CopyTo(tag);
        Store(tag, 8, Fixed(xyz.X));
        Store(tag, 12, Fixed(xyz.Y));
        Store(tag, 16, Fixed(xyz.Z));
        return tag;
    }

    private static int Align(int size) => (size + 3) & ~3;
    private static int Fixed(double value) => checked((int)Math.Round(value * FixedOne));
    private static void Store(Span<byte> bytes, int offset, int value) =>
        BinaryPrimitives.WriteInt32BigEndian(bytes[offset..], value);
}
