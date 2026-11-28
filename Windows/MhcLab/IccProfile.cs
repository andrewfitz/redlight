using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Redlight.MhcLab;

internal sealed class IccProfile
{
    private const int HeaderSize = 128;
    private const int MhcHeaderSize = 36;
    private const int One = 65536;
    private const int MaximumProfileBytes = 16 * 1024 * 1024;
    private readonly byte[] bytes;
    private readonly Dictionary<string, (int Offset, int Size)> tags;

    private IccProfile(byte[] bytes, Dictionary<string, (int Offset, int Size)> tags)
    {
        this.bytes = bytes;
        this.tags = tags;
    }

    internal static IccProfile Read(string path)
    {
        using var stream = File.OpenRead(path);
        Require(stream.Length is >= 132 and <= MaximumProfileBytes, "ICC size is outside the lab parser's bounds.");
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        Require(stream.ReadByte() == -1, "ICC changed while it was being read.");
        return Parse(data);
    }

    internal static IccProfile Parse(byte[] data)
    {
        Require(data.Length is >= 132 and <= MaximumProfileBytes && UInt(data) == data.Length &&
            Code(data, 36) == "acsp" && Code(data, 12) == "mntr" && Code(data, 16) == "RGB " &&
            Code(data, 20) == "XYZ " && data[8] is 2 or 4, "Expected a complete RGB/XYZ ICC v2 or v4 display profile.");
        var count = UInt(data, HeaderSize);
        Require(count <= 1024 && count <= (data.Length - 132) / 12, "Invalid ICC tag count.");

        var directory = new Dictionary<string, (int Offset, int Size)>();
        var dataStart = 132 + 12 * (int)count;
        for (var index = 0; index < count; index++)
        {
            var entry = 132 + 12 * index;
            var offset = UInt(data, entry + 4);
            var length = UInt(data, entry + 8);
            Require(offset >= dataStart && offset % 4 == 0 && offset <= data.Length &&
                length >= 8 && length <= data.Length - offset &&
                directory.TryAdd(Code(data, entry), ((int)offset, (int)length)), "Invalid or duplicate ICC tag.");
        }

        var end = dataStart;
        foreach (var (offset, length) in directory.Values.Distinct().OrderBy(item => item.Offset))
        {
            Require(offset >= end, "Overlapping ICC tag data.");
            end = offset + length;
        }

        return new IccProfile(data, directory);
    }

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

        var result = Rebuild(mhc, Description(name));
        Parse(result).Validate();
        return result;
    }

    internal (int Count, double Minimum, double Peak, double FullFrame) Validate()
    {
        var mhc = ReadMhc();
        var (minimum, peak, fullFrame) = ValidateMetadata(mhc);
        var count = ReadLuts(mhc, requireIdentity: false);
        if (bytes[8] == 4)
            Require(bytes.AsSpan(84, 16).SequenceEqual(ProfileId(bytes)), "Incorrect ICC v4 profile ID.");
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

    private byte[] Description(string name)
    {
        if (bytes[8] == 4)
        {
            var label = Encoding.BigEndianUnicode.GetBytes(name);
            var description = new byte[28 + label.Length];
            "mluc"u8.CopyTo(description);
            Store(description, 8, 1);
            Store(description, 12, 12);
            "enUS"u8.CopyTo(description.AsSpan(16));
            Store(description, 20, label.Length);
            Store(description, 24, 28);
            label.CopyTo(description, 28);
            return description;
        }

        var ascii = Encoding.ASCII.GetBytes(name);
        var legacy = new byte[12 + ascii.Length + 1 + 8 + 70];
        "desc"u8.CopyTo(legacy);
        Store(legacy, 8, ascii.Length + 1);
        ascii.CopyTo(legacy, 12);
        return legacy;
    }

    private byte[] Rebuild(byte[] mhc, byte[] description)
    {
        using var output = new MemoryStream();
        var directory = new byte[132 + tags.Count * 12];
        bytes.AsSpan(0, HeaderSize).CopyTo(directory);
        Store(directory, HeaderSize, tags.Count);
        output.Write(directory);
        var copied = new Dictionary<(int Offset, int Size), int>();
        var index = 0;
        foreach (var (code, original) in tags)
        {
            var entry = 132 + 12 * index++;
            Encoding.ASCII.GetBytes(code, directory.AsSpan(entry, 4));
            var payload = code switch
            {
                "MHC2" => mhc.AsSpan(),
                "desc" => description.AsSpan(),
                _ => bytes.AsSpan(original.Offset, original.Size)
            };
            if (code is "MHC2" or "desc" || !copied.TryGetValue(original, out var offset))
            {
                offset = (int)output.Position;
                output.Write(payload);
                while (output.Position % 4 != 0)
                    output.WriteByte(0);
                if (code is not ("MHC2" or "desc"))
                    copied.Add(original, offset);
            }
            Store(directory, entry + 4, offset);
            Store(directory, entry + 8, payload.Length);
        }

        var result = output.ToArray();
        Store(directory, 0, result.Length);
        directory.CopyTo(result, 0);
        if (result[8] == 4)
            ProfileId(result).CopyTo(result, 84);
        return result;
    }

    private static byte[] ProfileId(byte[] data)
    {
        // ICC v4 profile ID hashes the complete file with flags, intent and ID zeroed.
        var hashInput = (byte[])data.Clone();
        hashInput.AsSpan(44, 4).Clear();
        hashInput.AsSpan(64, 4).Clear();
        hashInput.AsSpan(84, 16).Clear();
        return MD5.HashData(hashInput);
    }

    private ReadOnlySpan<byte> Tag(string name) => tags.TryGetValue(name, out var entry)
        ? bytes.AsSpan(entry.Offset, entry.Size)
        : throw new InvalidDataException($"Missing {name} tag.");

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
