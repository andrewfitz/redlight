using System;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

public static class PackageSymbols
{
    public static string Match(string modulePath, string pdbPath, bool native)
    {
        using var module = new PEReader(File.OpenRead(modulePath));
        var entry = module.ReadDebugDirectory().Single(item => item.Type == DebugDirectoryEntryType.CodeView);
        var codeView = module.ReadCodeViewDebugDirectoryData(entry);
        string expectedName = codeView.Path.Split('/', '\\').Last();
        if (!string.Equals(expectedName, Path.GetFileName(pdbPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unexpected PDB name for {modulePath}: {expectedName}");

        using var pdb = File.OpenRead(pdbPath);
        if (native)
        {
            var (guid, age) = ReadNativeId(pdb);
            if (entry.IsPortableCodeView || codeView.Guid != guid || codeView.Age != age)
                throw new InvalidDataException($"Native PDB does not match {modulePath}: {pdbPath}");
            return guid.ToString("N").ToUpperInvariant() + age.ToString("X");
        }

        using var provider = MetadataReaderProvider.FromPortablePdbStream(pdb);
        var id = new BlobContentId(provider.GetMetadataReader().DebugMetadataHeader.Id);
        if (!entry.IsPortableCodeView || codeView.Age != 1 || codeView.Guid != id.Guid || entry.Stamp != id.Stamp)
            throw new InvalidDataException($"Portable PDB does not match {modulePath}: {pdbPath}");
        return id.Guid.ToString("N").ToUpperInvariant() + id.Stamp.ToString("X8");
    }

    // Native PDB 7.0 stores its CodeView GUID and age in MSF stream 1.
    private static (Guid, int) ReadNativeId(Stream stream)
    {
        using var reader = new BinaryReader(stream);
        if (Encoding.ASCII.GetString(reader.ReadBytes(32)) != "Microsoft C/C++ MSF 7.00\r\n\u001aDS\0\0\0")
            throw new InvalidDataException("Expected an MSF 7.0 native PDB.");
        uint blockSize = reader.ReadUInt32();
        reader.ReadUInt32(); // free block map
        uint blockCount = reader.ReadUInt32();
        uint directorySize = reader.ReadUInt32();
        reader.ReadUInt32(); // reserved
        uint blockMap = reader.ReadUInt32();

        if (blockSize < 512 || blockSize > 32768 || (blockSize & (blockSize - 1)) != 0 ||
            (long)blockCount * blockSize > stream.Length || directorySize < 12)
            throw new InvalidDataException("Invalid native PDB superblock.");

        long BlockOffset(uint block)
        {
            if (block >= blockCount)
                throw new InvalidDataException("Invalid native PDB block index.");
            return (long)block * blockSize;
        }

        uint directoryBlocks = 1 + (directorySize - 1) / blockSize;
        if (directoryBlocks > blockSize / sizeof(uint))
            throw new InvalidDataException("Unsupported native PDB directory map size.");

        using var directory = new MemoryStream();
        for (uint index = 0; index < directoryBlocks; index++)
        {
            stream.Position = BlockOffset(blockMap) + index * sizeof(uint);
            stream.Position = BlockOffset(reader.ReadUInt32());
            byte[] bytes = reader.ReadBytes((int)Math.Min(blockSize, directorySize - index * blockSize));
            directory.Write(bytes, 0, bytes.Length);
        }
        directory.Position = 0;
        using var streams = new BinaryReader(directory);
        uint count = streams.ReadUInt32();
        if (count < 2 || count > (directorySize - sizeof(uint)) / sizeof(uint))
            throw new InvalidDataException("Invalid native PDB stream directory.");
        uint streamZeroSize = streams.ReadUInt32();
        uint infoSize = streams.ReadUInt32();
        if (infoSize < 28 || infoSize == uint.MaxValue)
            throw new InvalidDataException("Missing native PDB information stream.");

        uint streamZeroBlocks = streamZeroSize == uint.MaxValue || streamZeroSize == 0
            ? 0 : 1 + (streamZeroSize - 1) / blockSize;
        directory.Position = sizeof(uint) * (1L + count + streamZeroBlocks);
        stream.Position = BlockOffset(streams.ReadUInt32());
        reader.ReadUInt32(); // version
        reader.ReadUInt32(); // signature
        int age = reader.ReadInt32();
        return (new Guid(reader.ReadBytes(16)), age);
    }
}
