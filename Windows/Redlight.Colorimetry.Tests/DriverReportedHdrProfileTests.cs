using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Redlight.Colorimetry;

internal static class DriverReportedHdrProfileTests
{
    internal static void Run(DisplayChromaticities p3, DisplayChromaticities srgb)
    {
        const double minimum = .005;
        const double peak = 802.625;
        const double fullFrame = 365.5;
        var colors = p3 with { White = new(.316, .331) };
        var profile = DriverReportedHdrProfile.TryCreate(colors, minimum, peak, fullFrame)
            ?? throw new InvalidOperationException("Expected a driver-reported HDR baseline.");

        Require(profile[8] == 4 && ReadInt(profile, 0) == profile.Length, "ICC version and size");
        var originalId = profile.AsSpan(84, 16).ToArray();
        var hashInput = (byte[])profile.Clone();
        hashInput.AsSpan(84, 16).Clear();
        Require(originalId.SequenceEqual(MD5.HashData(hashInput)), "ICC profile ID");
        Require(Encoding.BigEndianUnicode.GetString(Tag(profile, "desc")[28..]).Contains("driver-reported"),
            "HDR provenance in the profile name");

        foreach (var (name, color) in new[]
        {
            ("rXYZ", colors.Red), ("gXYZ", colors.Green), ("bXYZ", colors.Blue), ("wtpt", colors.White)
        })
        {
            var tag = Tag(profile, name);
            var x = Fixed(tag, 8);
            var y = Fixed(tag, 12);
            var sum = x + y + Fixed(tag, 16);
            Require(Near(x / sum, color.X) && Near(y / sum, color.Y), $"Native {name} chromaticity");
        }

        var adaptation = Tag(profile, "chad");
        Require(adaptation.Length == 44 && adaptation[..4].SequenceEqual("sf32"u8), "ICC adaptation tag");
        for (var index = 0; index < 9; index++)
            Require(Fixed(adaptation, 8 + 4 * index) == (index % 4 == 0 ? 1 : 0), "Identity adaptation");

        var mhc = Tag(profile, "MHC2");
        Require(mhc[..4].SequenceEqual("MHC2"u8) && mhc.Length == 36 &&
            ReadInt(mhc, 8) == 0 && mhc[20..].SequenceEqual(new byte[16]), "Identity MHC2 stages");
        Require(Near(Fixed(mhc, 12), minimum) && Fixed(mhc, 16) == peak &&
            Fixed(Tag(profile, "lumi"), 12) == fullFrame, "Original HDR luminances");

        Require(DriverReportedHdrProfile.TryCreate(p3, 0, peak, fullFrame) is not null, "Zero OLED black");
        Require(DriverReportedHdrProfile.TryCreate(srgb, minimum, peak, fullFrame) is not null, "HDR sRGB gamut");
        Require(DriverReportedHdrProfile.TryCreate(srgb, minimum, 80, 80) is null, "Possible DXGI SDR defaults");
        Require(DriverReportedHdrProfile.TryCreate(p3, minimum, 0, 0) is null, "Missing luminance");
        Require(DriverReportedHdrProfile.TryCreate(p3, minimum, fullFrame, peak) is null, "Invalid luminance order");
        Require(DriverReportedHdrProfile.TryCreate(p3, double.NaN, peak, fullFrame) is null, "Nonfinite minimum");
        Require(DriverReportedHdrProfile.TryCreate(p3, minimum, 10001, fullFrame) is null, "Outside PQ range");
        Require(DriverReportedHdrProfile.TryCreate(p3 with { Red = default }, minimum, peak, fullFrame) is null,
            "Missing primaries");
        Require(DriverReportedHdrProfile.TryCreate(p3 with { Red = p3.Blue }, minimum, peak, fullFrame) is null,
            "Singular primaries");
        Require(DriverReportedHdrProfile.TryCreate(p3 with { White = new(.3457, .3585) }, minimum, peak, fullFrame) is null,
            "Reported white outside the supported D65 region");
        Require(DriverReportedHdrProfile.TryCreate(p3 with { Blue = new(.4, .35) }, minimum, peak, fullFrame) is null,
            "Reported white outside the gamut");
    }

    private static ReadOnlySpan<byte> Tag(byte[] profile, string name)
    {
        var count = ReadInt(profile, 128);
        for (var index = 0; index < count; index++)
        {
            var entry = 132 + 12 * index;
            if (Encoding.ASCII.GetString(profile, entry, 4) == name)
                return profile.AsSpan(ReadInt(profile, entry + 4), ReadInt(profile, entry + 8));
        }
        throw new InvalidOperationException($"Missing {name} ICC tag.");
    }

    private static int ReadInt(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadInt32BigEndian(bytes[offset..]);

    private static double Fixed(ReadOnlySpan<byte> bytes, int offset) => ReadInt(bytes, offset) / 65536d;
    private static bool Near(double actual, double expected) => Math.Abs(actual - expected) < .00005;

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
