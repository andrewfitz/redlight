using System.Buffers.Binary;
using Redlight.Engine;
using Redlight.Output;

internal static class HdrColorProfileTests
{
    internal static void Run()
    {
        var neutral = new DisplayEffect("hdr", true, 100, 100, 100, false);
        Near(HdrColorProfile.EncodePq(100), .5080784, 1e-7, "100-nit PQ code");
        Near(HdrColorProfile.EncodePq(1000), .7518271, 1e-7, "1000-nit PQ code");
        Near(HdrColorProfile.DecodePq(.7518271), 1000, .001, "1000-nit PQ decode");

        foreach (int version in new[] { 2, 4 })
        {
            var inputs = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", $"offline-icc-v{version}.icc"));
            var baseline = HdrColorProfile.Parse(inputs);
            var dim = baseline.WithEffect(neutral with { Whitepoint = 0 }, "Redlight HDR");
            foreach (string tag in new[] { "rXYZ", "gXYZ", "bXYZ", "wtpt", "lumi", "rTRC", "gTRC", "bTRC" })
            {
                if (!Tag(inputs, tag).SequenceEqual(Tag(dim, tag)))
                    throw new Exception($"HDR dimming changed the baseline ICC {tag} tag.");
            }
            var dimTag = Tag(dim, "MHC2");
            if (!Tag(inputs, "MHC2")[12..20].SequenceEqual(dimTag[12..20]))
                throw new Exception("HDR dimming changed the baseline PQ luminance metadata.");

            // At quarter luminance 4000 nits become 1000, preserving HDR headroom.
            for (int channel = 0; channel < 3; channel++)
            {
                Near(Nits(dimTag, channel, 4000), 1000, .2, "HDR headroom");
                Near(Nits(dimTag, channel, 100), 25, .02, "HDR dimming in linear light");
            }

            var change = baseline.WithEffect(neutral with { Color = 65, Saturation = 0, Inverted = true }, "Redlight HDR");
            var adjusted = Tag(change, "MHC2");
            Near(Nits(adjusted, 0, 0), 880, .15, "inverted PQ black to display peak");
            Near(Nits(adjusted, 0, 2000), .125, .01, "inverted highlights bounded at display minimum");
            var matrix = Read(adjusted, 20);
            Near(Fixed(adjusted, matrix + 4), .950456, 2e-5, "grayscale neutral X");
            Near(Fixed(adjusted, matrix + 20), 1, 1e-8, "grayscale preserves luminance");
            Near(Fixed(adjusted, matrix + 36), 1.089058, 2e-5, "grayscale neutral Z");
            Near(Fixed(adjusted, matrix + 16), 0, 1e-8, "XYZ matrix byte layout");
            if (!(Nits(adjusted, 0, 100) > Nits(adjusted, 1, 100) &&
                Nits(adjusted, 1, 100) > Nits(adjusted, 2, 100)))
                throw new Exception("HDR inversion and warmth did not compose in channel order.");
            HdrColorProfile.Parse(change);
        }

        // Dimming first generates a nonidentity calibration LUT. Composition must
        // retain that curve instead of silently replacing it with Redlight's LUT.
        var identity = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "offline-icc-v2.icc"));
        var tinted = HdrColorProfile.Parse(identity).WithEffect(neutral with { Color = 75 }, "Calibrated HDR");
        var disabled = HdrColorProfile.Parse(tinted).WithEffect(neutral with { Enabled = false, Inverted = true }, "Redlight HDR");
        if (!Tag(tinted, "MHC2").SequenceEqual(Tag(disabled, "MHC2")))
            throw new Exception("A disabled display changed the baseline HDR LUT.");

        var composed = HdrColorProfile.Parse(tinted).WithEffect(neutral with { Whitepoint = 0 }, "Redlight HDR");
        var tintedTag = Tag(tinted, "MHC2");
        var composedTag = Tag(composed, "MHC2");
        for (int channel = 0; channel < 3; channel++)
            Near(Nits(composedTag, channel, 800), Nits(tintedTag, channel, 800) / 4, .05, "existing HDR LUT composition");

        var grayed = HdrColorProfile.Parse(identity).WithEffect(neutral with { Saturation = 0 }, "Calibrated HDR");
        var overGray = HdrColorProfile.Parse(grayed).WithEffect(neutral with { Saturation = 50 }, "Redlight HDR");
        if (!Tag(grayed, "MHC2").SequenceEqual(Tag(overGray, "MHC2")))
            throw new Exception("HDR saturation did not preserve the existing XYZ calibration matrix.");

        // Use a noncommuting baseline to distinguish the order of the two
        // matrices. A baseline with half X scales desaturated X but not Y/Z.
        var halfX = Tag(grayed, "MHC2");
        var baselineMatrix = halfX.Slice(Read(halfX, 20), 48);
        baselineMatrix.Clear();
        BinaryPrimitives.WriteInt32BigEndian(baselineMatrix, 32768);
        BinaryPrimitives.WriteInt32BigEndian(baselineMatrix[20..], 65536);
        BinaryPrimitives.WriteInt32BigEndian(baselineMatrix[40..], 65536);
        var grayWithHalfX = HdrColorProfile.Parse(grayed).WithEffect(neutral with { Saturation = 0 }, "Redlight HDR");
        var grayWithHalfXTag = Tag(grayWithHalfX, "MHC2");
        var resultMatrix = grayWithHalfXTag[Read(grayWithHalfXTag, 20)..];
        Near(Fixed(resultMatrix, 4), .475228, 2e-5, "existing calibration follows desaturation");
        Near(Fixed(resultMatrix, 20), 1, 1e-8, "existing calibration preserves Y");
        Near(Fixed(resultMatrix, 36), 1.089058, 2e-5, "existing calibration preserves Z");

        var corrupt = (byte[])composed.Clone();
        var badTag = Tag(corrupt, "MHC2");
        BinaryPrimitives.WriteInt32BigEndian(badTag[28..], Read(badTag, 24) + 4);
        try
        {
            HdrColorProfile.Parse(corrupt);
            throw new Exception("An overlapping HDR LUT was accepted.");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("HDR color profiles verified PQ luminance, saturation, inversion, calibration composition, and ICC metadata.");
    }

    private static double Nits(ReadOnlySpan<byte> mhc, int channel, double input)
    {
        int count = Read(mhc, 8);
        var lut = mhc[(Read(mhc, 24 + channel * 4) + 8)..];
        double position = HdrColorProfile.EncodePq(input) * (count - 1);
        int lower = Math.Min((int)position, count - 2);
        double low = Fixed(lut, lower * 4);
        double high = Fixed(lut, (lower + 1) * 4);
        return HdrColorProfile.DecodePq(low + (position - lower) * (high - low));
    }

    private static Span<byte> Tag(byte[] profile, string signature)
    {
        for (int index = 0; index < Read(profile, 128); index++)
        {
            int entry = 132 + 12 * index;
            if (System.Text.Encoding.ASCII.GetString(profile, entry, 4) == signature)
                return profile.AsSpan(Read(profile, entry + 4), Read(profile, entry + 8));
        }
        throw new Exception($"Fixture is missing {signature}.");
    }

    private static int Read(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32BigEndian(data[offset..]);
    private static double Fixed(ReadOnlySpan<byte> data, int offset) => Read(data, offset) / 65536d;

    private static void Near(double actual, double expected, double tolerance, string reason)
    {
        if (Math.Abs(actual - expected) > tolerance)
            throw new Exception($"{reason}. Expected {expected} ± {tolerance}, got {actual}.");
    }
}
