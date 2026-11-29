using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Redlight.Colorimetry;

internal sealed class IccDisplayEnvelope
{
    private const int HeaderSize = 128;
    private const int MaximumProfileBytes = 16 * 1024 * 1024;
    private readonly byte[] bytes;
    private readonly Dictionary<string, (int Offset, int Size)> tags;

    private IccDisplayEnvelope(byte[] bytes, Dictionary<string, (int Offset, int Size)> tags)
    {
        this.bytes = bytes;
        this.tags = tags;
    }

    internal static IccDisplayEnvelope Parse(byte[] data)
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

        return new IccDisplayEnvelope(data, directory);
    }

    internal bool HasTag(string name) => tags.ContainsKey(name);

    internal bool HasValidProfileId => bytes[8] != 4 ||
        bytes.AsSpan(84, 16).SequenceEqual(ProfileId(bytes));

    internal static byte[] Description(byte majorVersion, string name)
    {
        if (majorVersion == 4)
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

    internal byte[] WithMhc(byte[] mhc, string name)
    {
        var description = Description(bytes[8], name);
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

    internal static byte[] ProfileId(byte[] data)
    {
        // ICC v4 profile ID hashes the complete file with flags, intent and ID zeroed.
        var hashInput = (byte[])data.Clone();
        hashInput.AsSpan(44, 4).Clear();
        hashInput.AsSpan(64, 4).Clear();
        hashInput.AsSpan(84, 16).Clear();
        return MD5.HashData(hashInput);
    }

    internal ReadOnlySpan<byte> Tag(string name) => tags.TryGetValue(name, out var entry)
        ? bytes.AsSpan(entry.Offset, entry.Size)
        : throw new InvalidDataException($"Missing {name} tag.");

    private static string Code(ReadOnlySpan<byte> data, int offset = 0) => Encoding.ASCII.GetString(data.Slice(offset, 4));
    private static uint UInt(ReadOnlySpan<byte> data, int offset = 0) => BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
    private static void Store(Span<byte> data, int offset, int value) => BinaryPrimitives.WriteInt32BigEndian(data[offset..], value);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}
