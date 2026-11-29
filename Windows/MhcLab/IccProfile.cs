using System.Buffers.Binary;
using Redlight.Colorimetry;
using System.Text;

namespace Redlight.MhcLab;

internal sealed class IccProfile
{
    private const int MhcHeaderSize = 36;
    private const int One = 65536;
    private const int MaximumProfileBytes = 16 * 1024 * 1024;

    private readonly IccDisplayEnvelope envelope;

    private IccProfile(IccDisplayEnvelope envelope) => this.envelope = envelope;

    internal static IccProfile Read(string path)
    {
        using var stream = File.OpenRead(path);
        Require(stream.Length is >= 132 and <= MaximumProfileBytes, "ICC size is outside the lab parser's bounds.");
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        Require(stream.ReadByte() == -1, "ICC changed while it was being read.");
        return Parse(data);
    }

    internal static IccProfile Parse(byte[] data) => new(IccDisplayEnvelope.Parse(data));

    internal byte[] WithRamp(IReadOnlyList<double> samples, string name)
    {
        var original = ReadMhc();
        ValidateMetadata(original);
        var previous = 0d;
        Require(samples.Count is >= 2 and <= 4096 && samples[0] == 0 && samples[^1] == 1,
            "A ramp needs 2 to 4096 samples, starting at 0 and ending at 1.");
        foreach (var sample in samples)
        {
            Require(double.IsFinite(sample) && sample >= previous && sample <= 1, "The ramp must be monotonic in [0, 1].");
            previous = sample;
        }

        // Accept metadata-only or explicit identity templates. A display with a
        // nonidentity baseline needs a separate characterization, since this
        // lab does not model composition with an existing hardware transform.
        ReadLuts(original, requireIdentity: true);

        var lutSize = 8 + samples.Count * sizeof(int);
        var mhc = new byte[MhcHeaderSize + 3 * lutSize];
        "MHC2"u8.CopyTo(mhc);
        Store(mhc, 8, samples.Count);
        original[12..20].CopyTo(mhc.AsSpan(12));
        for (var channel = 0; channel < 3; channel++)
        {
            var offset = MhcHeaderSize + channel * lutSize;
            Store(mhc, 24 + channel * 4, offset);
            "sf32"u8.CopyTo(mhc.AsSpan(offset));
            for (var index = 0; index < samples.Count; index++)
                Store(mhc, offset + 8 + 4 * index, (int)Math.Round(samples[index] * One));
        }

        var result = envelope.WithMhc(mhc, name);
        Parse(result).Validate();
        return result;
    }

    internal (int Count, double Minimum, double Peak, double FullFrame) Validate()
    {
        var mhc = ReadMhc();
        var (minimum, peak, fullFrame) = ValidateMetadata(mhc);
        var count = ReadLuts(mhc, requireIdentity: false);
        Require(envelope.HasValidProfileId, "Incorrect ICC v4 profile ID.");
        return (count, (double)minimum / One, (double)peak / One, (double)fullFrame / One);
    }

    private ReadOnlySpan<byte> ReadMhc()
    {
        var mhc = Tag("MHC2");
        Require(mhc.Length >= MhcHeaderSize && Code(mhc) == "MHC2" && UInt(mhc, 4) == 0,
            "Expected a Microsoft MHC2 tag with a zero reserved field.");
        return mhc;
    }

    private (int Minimum, int Peak, int FullFrame) ValidateMetadata(ReadOnlySpan<byte> mhc)
    {
        foreach (var name in new[] { "rXYZ", "gXYZ", "bXYZ", "wtpt", "lumi" })
        {
            var xyz = Tag(name);
            Require(xyz.Length == 20 && Code(xyz) == "XYZ " && UInt(xyz, 4) == 0, $"Invalid {name} XYZ tag.");
            Require((long)Int(xyz, 8) + Int(xyz, 12) + Int(xyz, 16) > 0, $"Invalid {name} tristimulus.");
        }

        // Colorants may be PCS-adapted and can contain a negative component.
        // Preserve the source tags and any chromatic-adaptation tag verbatim.
        foreach (var name in new[] { "rTRC", "gTRC", "bTRC" })
        {
            var curve = Tag(name);
            Require(curve.Length >= 12 && Code(curve) is "curv" or "para", $"Missing or invalid {name} curve.");
        }

        Require(Code(Tag("desc")) is "desc" or "mluc", "Missing ICC profile description.");
        Require(Code(Tag("cprt")) is "text" or "mluc", "Missing ICC copyright tag.");
        var min = Int(mhc, 12);
        var peak = Int(mhc, 16);
        var fullFrame = Int(Tag("lumi"), 12);
        Require(min >= 0 && min < fullFrame && fullFrame <= peak, "Invalid MHC2 luminance ordering.");
        return (min, peak, fullFrame);
    }

    private static int ReadLuts(ReadOnlySpan<byte> mhc, bool requireIdentity)
    {
        var count = UInt(mhc, 8);
        var matrix = UInt(mhc, 20);
        if (requireIdentity && matrix != 0)
        {
            Require(matrix >= MhcHeaderSize && matrix % 4 == 0 && matrix <= mhc.Length - 48, "Invalid MHC2 matrix offset.");
            for (var index = 0; index < 12; index++)
                Require(Int(mhc, (int)matrix + index * 4) == (index is 0 or 5 or 10 ? One : 0),
                    "The measured template contains a nonidentity matrix.");
        }
        else
        {
            Require(matrix == 0, "Expected an implicit identity MHC2 matrix.");
        }

        if (requireIdentity && count == 0)
        {
            Require(UInt(mhc, 24) == 0 && UInt(mhc, 28) == 0 && UInt(mhc, 32) == 0, "Invalid empty MHC2 LUT offsets.");
            return 0;
        }

        Require(count is >= 2 and <= 4096, "Invalid MHC2 LUT count.");
        var lutSize = 8 + (int)count * 4;
        var offsets = new int[3];
        for (var channel = 0; channel < 3; channel++)
        {
            var offset = UInt(mhc, 24 + channel * 4);
            Require(offset >= MhcHeaderSize && offset % 4 == 0 && offset <= mhc.Length - lutSize,
                "Invalid MHC2 LUT offset.");
            offsets[channel] = (int)offset;
            Require(matrix == 0 || offset + lutSize <= matrix || matrix + 48 <= offset, "MHC2 LUT overlaps the matrix.");
            var lut = mhc.Slice((int)offset, lutSize);
            Require(Code(lut) == "sf32" && UInt(lut, 4) == 0, "Invalid MHC2 LUT header.");
            var previous = 0;
            for (var index = 0; index < count; index++)
            {
                var value = Int(lut, 8 + index * 4);
                Require(value >= previous && value <= One, "MHC2 LUT is not monotonic in [0, 1].");
                if (requireIdentity)
                {
                    var ideal = (double)index * One / (count - 1);
                    Require(Math.Abs(value - ideal) <= 1, "The measured template contains a nonidentity LUT.");
                }
                previous = value;
            }
            Require(Int(lut, 8) == 0 && previous == One, "MHC2 LUT must preserve code black and white.");
            Require(lut.SequenceEqual(mhc.Slice(offsets[0], lutSize)), "MHC2 LUT channels are not identical.");
        }
        var ranges = offsets.Distinct().Order().ToArray();
        for (var index = 1; index < ranges.Length; index++)
            Require(ranges[index] >= ranges[index - 1] + lutSize, "Overlapping MHC2 LUTs.");
        return (int)count;
    }

    private ReadOnlySpan<byte> Tag(string name) => envelope.Tag(name);

    private static string Code(ReadOnlySpan<byte> data, int offset = 0) => Encoding.ASCII.GetString(data.Slice(offset, 4));
    private static uint UInt(ReadOnlySpan<byte> data, int offset = 0) => BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
    private static int Int(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32BigEndian(data[offset..]);
    private static void Store(Span<byte> data, int offset, int value) => BinaryPrimitives.WriteInt32BigEndian(data[offset..], value);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}
