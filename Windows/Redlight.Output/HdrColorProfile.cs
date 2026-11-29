using System.Buffers.Binary;
using Redlight.Colorimetry;
using Redlight.Engine;

namespace Redlight.Output;

// Microsoft hardware color calibration (MHC2). The programmable matrix operates
// on linear XYZ. The per-channel LUTs operate later, on PQ-encoded BT.2020 RGB.
internal sealed class HdrColorProfile
{
    private const int HeaderSize = 36;
    private const int MatrixSize = 48;
    private const int Samples = 4096;
    private const int One = 65536;
    private const double PqMaximumNits = 10000;

    // XYZ with Y = 1 for the neutral axis of BT.2020.
    private static readonly Tristimulus D65 = new(.950455927, 1, 1.089057751);
    private static readonly Matrix3 Identity = new(new(1, 0, 0), new(0, 1, 0), new(0, 0, 1));
    private static readonly int[] MatrixPositions = [0, 4, 8, 16, 20, 24, 32, 36, 40];

    private readonly IccDisplayEnvelope envelope;
    private readonly int minimum;
    private readonly int peak;
    private readonly Matrix3? matrix;
    private readonly double[]?[] curves;

    private HdrColorProfile(IccDisplayEnvelope envelope, int minimum, int peak, Matrix3? matrix, double[]?[] curves)
    {
        this.envelope = envelope;
        this.minimum = minimum;
        this.peak = peak;
        this.matrix = matrix;
        this.curves = curves;
    }

    internal static HdrColorProfile Parse(byte[] data)
    {
        var envelope = IccDisplayEnvelope.Parse(data);
        Require(envelope.HasTag("MHC2"), "The selected HDR profile does not contain MHC2 calibration.");
        var mhc = envelope.Tag("MHC2");
        Require(mhc.Length >= HeaderSize && mhc[..4].SequenceEqual("MHC2"u8) && Read(mhc, 4) == 0,
            "The selected HDR profile has an invalid MHC2 header.");
        foreach (string tag in new[] { "rXYZ", "gXYZ", "bXYZ", "wtpt", "lumi" })
        {
            var xyz = envelope.Tag(tag);
            Require(xyz.Length == 20 && xyz[..4].SequenceEqual("XYZ "u8) && Read(xyz, 4) == 0 &&
                (long)Read(xyz, 8) + Read(xyz, 12) + Read(xyz, 16) > 0,
                $"The selected HDR profile has an invalid {tag} tag.");
        }
        var description = envelope.Tag("desc");
        Require(description[..4].SequenceEqual("desc"u8) || description[..4].SequenceEqual("mluc"u8),
            "The selected HDR profile has an invalid description tag.");
        var minimum = Read(mhc, 12);
        var peak = Read(mhc, 16);
        var fullFrame = Read(envelope.Tag("lumi"), 12);
        Require(minimum >= 0 && minimum < fullFrame && fullFrame <= peak && peak <= PqMaximumNits * One,
            "The selected HDR profile has invalid PQ luminance metadata.");

        var matrixOffset = Read(mhc, 20);
        Matrix3? matrix = null;
        if (matrixOffset != 0)
        {
            Require(ValidOffset(mhc, matrixOffset, MatrixSize), "The HDR calibration matrix has an invalid offset.");
            var values = new double[MatrixPositions.Length];
            for (int index = 0; index < values.Length; index++)
                values[index] = (double)Read(mhc, matrixOffset + MatrixPositions[index]) / One;
            matrix = new(new(values[0], values[3], values[6]), new(values[1], values[4], values[7]),
                new(values[2], values[5], values[8]));
        }

        int count = Read(mhc, 8);
        Require(count == 0 || count is >= 2 and <= Samples, "The HDR calibration has an invalid LUT sample count.");
        var offsets = new int[3];
        var curves = new double[]?[3];
        int size = 8 + count * 4;
        for (int channel = 0; channel < curves.Length; channel++)
        {
            int offset = Read(mhc, 24 + channel * 4);
            if (offset == 0)
                continue;
            Require(count != 0 && ValidOffset(mhc, offset, size) &&
                (matrixOffset == 0 || Separate(offset, size, matrixOffset, MatrixSize)),
                "The HDR calibration has an invalid LUT offset.");
            for (int previous = 0; previous < channel; previous++)
                Require(offsets[previous] == 0 || offsets[previous] == offset || Separate(offset, size, offsets[previous], size),
                    "The HDR calibration LUTs overlap.");
            offsets[channel] = offset;

            var lut = mhc.Slice(offset, size);
            Require(lut[..4].SequenceEqual("sf32"u8) && Read(lut, 4) == 0, "The HDR calibration has an invalid LUT header.");
            var curve = new double[count];
            for (int sample = 0; sample < count; sample++)
            {
                int value = Read(lut, 8 + sample * 4);
                Require(value is >= 0 and <= One, "The HDR calibration has an out-of-range LUT value.");
                curve[sample] = (double)value / One;
            }
            curves[channel] = curve;
        }
        return new(envelope, minimum, peak, matrix, curves);
    }

    internal byte[] WithEffect(DisplayEffect effect, string name)
    {
        double color = effect.Enabled ? Math.Clamp(effect.Color, 0, 100) / 100d : 1;
        double dimming = effect.Enabled ? .25 + .75 * Math.Clamp(effect.Whitepoint, 0, 100) / 100d : 1;
        double saturation = effect.Enabled ? Math.Clamp(effect.Saturation, 0, 100) / 100d : 1;
        bool invert = effect.Enabled && effect.Inverted;
        bool adjustCurves = color != 1 || dimming != 1 || invert;
        int count = adjustCurves ? Samples : curves.FirstOrDefault(curve => curve is not null)?.Length ?? 0;
        Matrix3? composed = matrix;
        if (saturation != 1)
        {
            var baseline = matrix ?? Identity;
            var gray = (1 - saturation) * D65;
            // With column vectors, desaturate the original XYZ before applying the calibrated matrix.
            composed = new(
                baseline.Apply(new(saturation, 0, 0)),
                baseline.Apply(new(gray.X, saturation + gray.Y, gray.Z)),
                baseline.Apply(new(0, 0, saturation)));
        }

        const int lutHeaderSize = 8;
        int matrixBytes = composed.HasValue ? MatrixSize : 0;
        int lutBytes = count == 0 ? 0 : lutHeaderSize + count * 4;
        int curveCount = adjustCurves ? 3 : curves.Count(curve => curve is not null);
        var mhc = new byte[HeaderSize + matrixBytes + curveCount * lutBytes];
        "MHC2"u8.CopyTo(mhc);
        Store(mhc, 8, count);
        Store(mhc, 12, minimum);
        Store(mhc, 16, peak);
        if (composed is { } value)
        {
            Store(mhc, 20, HeaderSize);
            double[] values = [
                value.Red.X, value.Green.X, value.Blue.X,
                value.Red.Y, value.Green.Y, value.Blue.Y,
                value.Red.Z, value.Green.Z, value.Blue.Z
            ];
            for (int index = 0; index < values.Length; index++)
                StoreFixed(mhc, HeaderSize + MatrixPositions[index], values[index]);
        }

        double[] gains = [dimming, dimming * LinearGain(color), dimming * LinearGain(Math.Max(0, 2 * color - 1))];
        double pqBlack = EncodePq((double)minimum / One);
        double pqWhite = EncodePq((double)peak / One);
        int cursor = HeaderSize + matrixBytes;
        for (int channel = 0; channel < curves.Length; channel++)
        {
            if (!adjustCurves && curves[channel] is null)
                continue;

            Store(mhc, 24 + channel * 4, cursor);
            "sf32"u8.CopyTo(mhc.AsSpan(cursor));
            var baseline = curves[channel];
            for (int sample = 0; sample < count; sample++)
            {
                double code = adjustCurves ? Interpolate(baseline, sample / (double)(count - 1)) : baseline![sample];
                if (invert)
                    code = pqWhite + pqBlack - Math.Clamp(code, pqBlack, pqWhite);
                if (gains[channel] != 1)
                    code = EncodePq(DecodePq(code) * gains[channel]);
                StoreFixed(mhc, cursor + lutHeaderSize + sample * 4, code);
            }
            cursor += lutBytes;
        }
        return envelope.WithMhc(mhc, name);
    }

    private static double Interpolate(double[]? curve, double code)
    {
        if (curve is null)
            return code;
        double position = code * (curve.Length - 1);
        int index = Math.Min((int)position, curve.Length - 2);
        return curve[index] + (curve[index + 1] - curve[index]) * (position - index);
    }

    private static double LinearGain(double level) =>
        level <= .04045 ? level / 12.92 : Math.Pow((level + .055) / 1.055, 2.4);

    // SMPTE ST 2084. Only the requested adjustment crosses between code values and nits.
    private const double M1 = 2610d / 16384;
    private const double M2 = 2523d / 32;
    private const double C1 = 3424d / 4096;
    private const double C2 = 2413d / 128;
    private const double C3 = 2392d / 128;

    internal static double EncodePq(double nits)
    {
        if (nits <= 0)
            return 0;
        double value = Math.Pow(Math.Min(nits, PqMaximumNits) / PqMaximumNits, M1);
        return Math.Pow((C1 + C2 * value) / (1 + C3 * value), M2);
    }

    internal static double DecodePq(double code)
    {
        double value = Math.Pow(Math.Clamp(code, 0, 1), 1 / M2);
        return PqMaximumNits * Math.Pow(Math.Max(0, value - C1) / (C2 - C3 * value), 1 / M1);
    }

    private static bool ValidOffset(ReadOnlySpan<byte> data, int offset, int length) =>
        offset >= HeaderSize && offset % 4 == 0 && offset <= data.Length - length;

    private static bool Separate(int offset, int size, int otherOffset, int otherSize) =>
        offset + size <= otherOffset || otherOffset + otherSize <= offset;

    private static int Read(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32BigEndian(data[offset..]);
    private static void Store(Span<byte> data, int offset, int value) => BinaryPrimitives.WriteInt32BigEndian(data[offset..], value);

    private static void StoreFixed(Span<byte> data, int offset, double value)
    {
        double fixedValue = Math.Round(value * One, MidpointRounding.AwayFromZero);
        Require(fixedValue is >= int.MinValue and <= int.MaxValue, "The composite HDR calibration matrix exceeds ICC precision.");
        Store(data, offset, (int)fixedValue);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}
