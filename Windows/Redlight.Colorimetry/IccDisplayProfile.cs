using System.Buffers.Binary;

namespace Redlight.Colorimetry;

internal static class IccDisplayProfile
{
    private static readonly Tristimulus D50 = new(.9642, 1, .8249);
    private static readonly Matrix3 Bradford = new(new(.8951, -.7502, .0389),
        new(.2664, 1.7135, -.0685), new(-.1614, .0367, 1.0296));

    internal static KelvinScale? Read(ReadOnlySpan<byte> profile)
    {
        if (profile.Length < 132 || !Signature(profile[36..], "acsp") ||
            !Signature(profile[12..], "mntr") || !Signature(profile[16..], "RGB ") ||
            !Signature(profile[20..], "XYZ ") || profile[8] is not (2 or 4))
            return null;

        var declaredSize = UInt(profile);
        if (declaredSize < 132 || declaredSize > profile.Length)
            return null;
        profile = profile[..(int)declaredSize];
        var count = UInt(profile[128..]);
        if (count > (profile.Length - 132) / 12)
            return null;

        var red = ReadXyz(Tag(profile, count, "rXYZ"));
        var green = ReadXyz(Tag(profile, count, "gXYZ"));
        var blue = ReadXyz(Tag(profile, count, "bXYZ"));
        var mediaWhite = ReadXyz(Tag(profile, count, "wtpt"));
        var redCurve = ReadCurve(Tag(profile, count, "rTRC"));
        var greenCurve = ReadCurve(Tag(profile, count, "gTRC"));
        var blueCurve = ReadCurve(Tag(profile, count, "bTRC"));
        if (red is null || green is null || blue is null || mediaWhite is null ||
            redCurve is null || greenCurve is null || blueCurve is null)
            return null;

        var pcs = new Matrix3(red.Value, green.Value, blue.Value);
        if (!pcs.TryInverse(out _))
            return null;

        // Display-profile colorants are in the adopted D50 PCS. Undo that adaptation
        // to model the display's actual white and tinted colors.
        var chad = Tag(profile, count, "chad");
        Matrix3 native;
        if (!chad.IsEmpty)
        {
            if (chad.Length < 44 || !Signature(chad, "sf32"))
                return null;
            var adaptation = new Matrix3(
                new(Fixed(chad[8..]), Fixed(chad[20..]), Fixed(chad[32..])),
                new(Fixed(chad[12..]), Fixed(chad[24..]), Fixed(chad[36..])),
                new(Fixed(chad[16..]), Fixed(chad[28..]), Fixed(chad[40..])));
            if (!adaptation.TryInverse(out native))
                return null;
        }
        else if (profile[8] == 2)
        {
            // Legacy v2 profiles can report the unadapted media white directly.
            if (!TryLegacyAdaptation(mediaWhite.Value, out native))
                return null;
        }
        else
        {
            // v4 uses the PCS illuminant for its media white. Without a chad tag,
            // the measured white can only be assumed when it is already D50.
            if (Math.Abs(mediaWhite.Value.X - D50.X) > .005 || Math.Abs(mediaWhite.Value.Y - D50.Y) > .005 ||
                Math.Abs(mediaWhite.Value.Z - D50.Z) > .005)
                return null;
            native = new(new(1, 0, 0), new(0, 1, 0), new(0, 0, 1));
        }

        var matrix = new Matrix3(native.Apply(pcs.Red), native.Apply(pcs.Green), native.Apply(pcs.Blue));
        var white = matrix.Red + matrix.Green + matrix.Blue;
        if (white is not { X: > 0, Y: > 0, Z: > 0 } ||
            Math.Abs(white.Y - 1) > .2 || matrix.Red.Y <= 0 || matrix.Green.Y <= 0 || matrix.Blue.Y <= 0)
            return null;

        return KelvinScale.Build(KelvinScale.Icc, (r, g, b) => matrix.Apply(
            new(redCurve(r), greenCurve(g), blueCurve(b))));
    }

    private static bool TryLegacyAdaptation(Tristimulus white, out Matrix3 xyzToNative)
    {
        xyzToNative = default;
        if (white is not { X: > 0, Y: > 0, Z: > 0 } || !Bradford.TryInverse(out var inverse))
            return false;

        var target = Bradford.Apply((1 / white.Y) * white);
        var source = Bradford.Apply(D50);
        var gains = new Tristimulus(target.X / source.X, target.Y / source.Y, target.Z / source.Z);
        if (gains is not { X: > 0, Y: > 0, Z: > 0 })
            return false;

        Tristimulus Convert(Tristimulus cone) => inverse.Apply(new(cone.X * gains.X, cone.Y * gains.Y, cone.Z * gains.Z));
        xyzToNative = new(Convert(Bradford.Red), Convert(Bradford.Green), Convert(Bradford.Blue));
        return true;
    }

    private static ReadOnlySpan<byte> Tag(ReadOnlySpan<byte> profile, uint count, string signature)
    {
        for (var index = 0; index < count; index++)
        {
            var entry = profile[(132 + 12 * index)..];
            if (!Signature(entry, signature))
                continue;

            var offset = UInt(entry[4..]);
            var length = UInt(entry[8..]);
            return offset >= 132 + 12 * count && offset <= profile.Length && length <= profile.Length - offset
                ? profile.Slice((int)offset, (int)length)
                : default;
        }
        return default;
    }

    private static Tristimulus? ReadXyz(ReadOnlySpan<byte> tag) => tag.Length >= 20 && Signature(tag, "XYZ ")
        ? new(Fixed(tag[8..]), Fixed(tag[12..]), Fixed(tag[16..]))
        : null;

    private static Func<double, double>? ReadCurve(ReadOnlySpan<byte> tag)
    {
        if (tag.Length < 12)
            return null;

        Func<double, double>? curve = null;
        if (Signature(tag, "curv"))
        {
            var count = UInt(tag[8..]);
            if (count == 0)
                curve = value => value;
            else if (count <= (tag.Length - 12) / 2)
            {
                if (count == 1)
                {
                    var gamma = BinaryPrimitives.ReadUInt16BigEndian(tag[12..]) / 256d;
                    if (gamma <= 0)
                        return null;
                    curve = value => Math.Pow(value, gamma);
                }
                else
                {
                    var samples = new ushort[count];
                    for (var index = 0; index < samples.Length; index++)
                    {
                        samples[index] = BinaryPrimitives.ReadUInt16BigEndian(tag[(12 + index * 2)..]);
                        if (index > 0 && samples[index] < samples[index - 1])
                            return null;
                    }
                    curve = value =>
                    {
                        var position = value * (samples.Length - 1);
                        var lower = (int)position;
                        var upper = Math.Min(lower + 1, samples.Length - 1);
                        return (samples[lower] + (samples[upper] - samples[lower]) * (position - lower)) / ushort.MaxValue;
                    };
                }
            }
        }
        else if (Signature(tag, "para"))
        {
            curve = ReadParametricCurve(tag);
        }

        if (curve is null || curve(1) < .9)
            return null;

        var previous = -0.0001;
        for (var index = 0; index <= 100; index++)
        {
            var value = curve(index / 100d);
            if (!double.IsFinite(value) || value > 1.001 || value < previous - .0001)
                return null;
            previous = value;
        }

        return curve;
    }

    private static Func<double, double>? ReadParametricCurve(ReadOnlySpan<byte> tag)
    {
        var type = BinaryPrimitives.ReadUInt16BigEndian(tag[8..]);
        ReadOnlySpan<int> counts = [1, 3, 4, 5, 7];
        if (type >= counts.Length || tag.Length < 12 + counts[type] * 4)
            return null;

        var values = new double[7];
        for (var index = 0; index < counts[type]; index++)
            values[index] = Fixed(tag[(12 + index * 4)..]);

        var (g, a, b, c, d, e, f) = (values[0], values[1], values[2], values[3], values[4], values[5], values[6]);
        if (g <= 0 || (type != 0 && a <= 0))
            return null;

        return type switch
        {
            0 => x => Math.Pow(x, g),
            1 => x => x >= -b / a ? Math.Pow(Math.Max(0, a * x + b), g) : 0,
            2 => x => x >= -b / a ? Math.Pow(Math.Max(0, a * x + b), g) + c : c,
            3 => x => x >= d ? Math.Pow(a * x + b, g) : c * x,
            4 => x => x >= d ? Math.Pow(a * x + b, g) + e : c * x + f,
            _ => null
        };
    }

    private static bool Signature(ReadOnlySpan<byte> bytes, string code) => bytes.Length >= 4 &&
        bytes[0] == code[0] && bytes[1] == code[1] && bytes[2] == code[2] && bytes[3] == code[3];
    private static uint UInt(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
    private static double Fixed(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadInt32BigEndian(bytes) / 65536d;
}
