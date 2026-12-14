using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MemoryScanner.Core.Disassembly;

public sealed record PeSection(string Name, ulong Address, uint VirtualSize, int FileOffset, int RawSize, uint Characteristics)
{
    public bool IsExecutable => (Characteristics & 0x20000020) != 0;
    public bool IsWritable => (Characteristics & 0x80000000) != 0;
    public bool IsReadable => (Characteristics & 0x40000000) != 0;
    public ulong End => Address + Math.Max(VirtualSize, (uint)RawSize);
    public string Permissions => $"{(IsReadable ? 'R' : '-')}{(IsWritable ? 'W' : '-')}{(IsExecutable ? 'X' : '-')}";
    public string AddressText => $"0x{Address:X}";
    public string SizeText => $"0x{Math.Max(VirtualSize, (uint)RawSize):X}";
    public string FileOffsetText => $"0x{FileOffset:X}";
    public string Kind => IsExecutable ? "Code" : IsWritable ? "Writable data" : "Read-only data";
}

public sealed record PeImport(string Library, string Function, ulong SlotAddress)
{
    public string SlotText => $"0x{SlotAddress:X}";
    public string Display => $"{Library}!{Function}";
}

public sealed record PeExport(string Name, int Ordinal, ulong Address, string? Forwarder)
{
    public string AddressText => Forwarder is null ? $"0x{Address:X}" : "forwarded";
}

/// <summary>Read-only parser for 32-bit and 64-bit Windows PE files (.exe and .dll) on disk.</summary>
public sealed class PeImage
{
    public const int MaxBytes = 256 * 1024 * 1024;
    private readonly byte[] _bytes;
    private string? _fingerprint;

    private PeImage(string name, byte[] bytes)
    {
        Name = name;
        _bytes = bytes;
    }

    public string Name { get; }
    public ReadOnlyMemory<byte> Bytes => _bytes;
    internal byte[] Raw => _bytes;
    public bool Is64Bit { get; private set; }
    public int Bitness => Is64Bit ? 64 : 32;
    public string Machine => Is64Bit ? "x64" : "x86";
    public bool IsDll { get; private set; }
    public ulong ImageBase { get; private set; }
    public ulong EntryPoint { get; private set; }
    public ulong ImageSize { get; private set; }
    public IReadOnlyList<PeSection> Sections { get; private set; } = [];
    public IReadOnlyList<PeImport> Imports { get; private set; } = [];
    public IReadOnlyList<PeExport> Exports { get; private set; } = [];
    /// <summary>Function starts listed in the x64 exception directory (.pdata).</summary>
    public IReadOnlyList<ulong> UnwindStarts { get; private set; } = [];
    public string Fingerprint => _fingerprint ??= Convert.ToHexString(SHA256.HashData(_bytes));

    public static async Task<PeImage> OpenAsync(string path, CancellationToken cancellation = default)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new ArgumentException("That file does not exist.");
        if (info.Length is < 64 or > MaxBytes) throw new ArgumentException("Choose a Windows .exe or .dll between 64 bytes and 256 MiB.");
        return Parse(info.Name, await File.ReadAllBytesAsync(path, cancellation));
    }

    public static PeImage Parse(string name, byte[] bytes)
    {
        var image = new PeImage(name, bytes);
        image.ReadHeaders();
        return image;
    }

    public PeSection? SectionAt(ulong address) =>
        Sections.FirstOrDefault(section => address >= section.Address && address < section.End);

    public bool IsCode(ulong address) => SectionAt(address)?.IsExecutable == true;

    /// <summary>Converts a virtual address to a file offset, or -1 when the address has no bytes in the file.</summary>
    public int FileOffset(ulong address)
    {
        if (address >= ImageBase && address - ImageBase < (ulong)HeaderSize) return (int)(address - ImageBase);
        var section = SectionAt(address);
        if (section is null) return -1;
        var delta = address - section.Address;
        return delta < (ulong)section.RawSize ? section.FileOffset + (int)delta : -1;
    }

    /// <summary>Number of file-backed bytes available from the address to the end of its section.</summary>
    public int Available(ulong address)
    {
        var section = SectionAt(address);
        if (section is null) return 0;
        var delta = address - section.Address;
        return delta < (ulong)section.RawSize ? section.RawSize - (int)delta : 0;
    }

    public ReadOnlySpan<byte> Read(ulong address, int count)
    {
        var offset = FileOffset(address);
        if (offset < 0 || count <= 0) return default;
        var left = SectionAt(address) is null ? HeaderSize - offset : Available(address);
        return _bytes.AsSpan(offset, Math.Max(0, Math.Min(count, Math.Min(left, _bytes.Length - offset))));
    }

    public ulong? ReadPointer(ulong address)
    {
        var bytes = Read(address, Is64Bit ? 8 : 4);
        if (bytes.Length < (Is64Bit ? 8 : 4)) return null;
        return Is64Bit ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    private int HeaderSize { get; set; }

    private void ReadHeaders()
    {
        var span = _bytes.AsSpan();
        if (span.Length < 64 || span[0] != 'M' || span[1] != 'Z')
            throw new ArgumentException("This is not a Windows program file. It does not start with the MZ signature.");
        var peOffset = BinaryPrimitives.ReadInt32LittleEndian(span[0x3C..]);
        if (peOffset < 0x40 || peOffset > span.Length - 24 || BinaryPrimitives.ReadUInt32LittleEndian(span[peOffset..]) != 0x00004550)
            throw new ArgumentException("The PE header is missing or damaged.");
        var coff = peOffset + 4;
        var machine = BinaryPrimitives.ReadUInt16LittleEndian(span[coff..]);
        if (machine is not (0x8664 or 0x14C))
            throw new ArgumentException($"Machine type 0x{machine:X4} is not supported. Choose an x86 or x64 program.");
        var sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(span[(coff + 2)..]);
        var optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(span[(coff + 16)..]);
        IsDll = (BinaryPrimitives.ReadUInt16LittleEndian(span[(coff + 18)..]) & 0x2000) != 0;
        var optional = coff + 20;
        if (optional + optionalSize > span.Length || optionalSize < 96) throw new ArgumentException("The optional header is damaged.");
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(span[optional..]);
        if (magic is not (0x20B or 0x10B)) throw new ArgumentException("The optional header has an unknown format.");
        Is64Bit = magic == 0x20B;
        if (Is64Bit != (machine == 0x8664)) throw new ArgumentException("The machine type and header format disagree.");
        var entryRva = BinaryPrimitives.ReadUInt32LittleEndian(span[(optional + 16)..]);
        ImageBase = Is64Bit ? BinaryPrimitives.ReadUInt64LittleEndian(span[(optional + 24)..]) : BinaryPrimitives.ReadUInt32LittleEndian(span[(optional + 28)..]);
        ImageSize = BinaryPrimitives.ReadUInt32LittleEndian(span[(optional + 56)..]);
        HeaderSize = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(span[(optional + 60)..]), (uint)span.Length);
        var directoryStart = optional + (Is64Bit ? 112 : 96);
        var directoryCount = (int)Math.Min(16, BinaryPrimitives.ReadUInt32LittleEndian(span[(optional + (Is64Bit ? 108 : 92))..]));
        var directories = new (uint Rva, uint Size)[16];
        for (var index = 0; index < directoryCount && directoryStart + index * 8 + 8 <= optional + optionalSize; index++)
            directories[index] = (BinaryPrimitives.ReadUInt32LittleEndian(span[(directoryStart + index * 8)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(span[(directoryStart + index * 8 + 4)..]));

        var sections = new List<PeSection>();
        var table = optional + optionalSize;
        for (var index = 0; index < sectionCount; index++)
        {
            var at = table + index * 40;
            if (at + 40 > span.Length) throw new ArgumentException("The section table is cut off.");
            var name = Encoding.ASCII.GetString(span.Slice(at, 8)).TrimEnd('\0');
            var virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 8)..]);
            var rva = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 12)..]);
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 16)..]);
            var rawPointer = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 20)..]);
            var characteristics = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 36)..]);
            if (rawPointer >= span.Length) rawSize = 0;
            var size = (int)Math.Min(rawSize, (uint)(span.Length - Math.Min(rawPointer, (uint)span.Length)));
            if (virtualSize != 0) size = (int)Math.Min((uint)size, virtualSize);
            sections.Add(new(name, ImageBase + rva, virtualSize, (int)Math.Min(rawPointer, (uint)span.Length), size, characteristics));
        }
        Sections = sections;
        EntryPoint = entryRva == 0 ? 0 : ImageBase + entryRva;
        Imports = ReadImports(directories[1]);
        Exports = ReadExports(directories[0]);
        UnwindStarts = Is64Bit ? ReadUnwind(directories[3]) : [];
    }

    private List<PeImport> ReadImports((uint Rva, uint Size) directory)
    {
        var imports = new List<PeImport>();
        if (directory.Rva == 0) return imports;
        var width = Is64Bit ? 8 : 4;
        for (var descriptor = ImageBase + directory.Rva; imports.Count < 100_000; descriptor += 20)
        {
            var bytes = Read(descriptor, 20);
            if (bytes.Length < 20) break;
            var lookup = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            var nameRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
            var thunk = BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]);
            if (nameRva == 0 && thunk == 0) break;
            var library = ReadAscii(ImageBase + nameRva, 256) ?? "?";
            var names = ImageBase + (lookup != 0 ? lookup : thunk);
            for (var index = 0; index < 65_536; index++)
            {
                var entry = ReadPointer(names + (ulong)(index * width));
                if (entry is null or 0) break;
                var byOrdinal = Is64Bit ? (entry.Value & 0x8000000000000000) != 0 : (entry.Value & 0x80000000) != 0;
                var function = byOrdinal ? $"#{entry.Value & 0xFFFF}" : ReadAscii(ImageBase + (uint)entry.Value + 2, 512) ?? "?";
                imports.Add(new(library, function, ImageBase + thunk + (ulong)(index * width)));
            }
        }
        return imports;
    }

    private List<PeExport> ReadExports((uint Rva, uint Size) directory)
    {
        var exports = new List<PeExport>();
        if (directory.Rva == 0) return exports;
        var header = Read(ImageBase + directory.Rva, 40);
        if (header.Length < 40) return exports;
        var ordinalBase = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        var functionCount = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(header[20..]), 100_000u);
        var nameCount = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(header[24..]), 100_000u);
        var functions = ImageBase + BinaryPrimitives.ReadUInt32LittleEndian(header[28..]);
        var namePointers = ImageBase + BinaryPrimitives.ReadUInt32LittleEndian(header[32..]);
        var ordinals = ImageBase + BinaryPrimitives.ReadUInt32LittleEndian(header[36..]);
        var names = new Dictionary<int, string>();
        for (var index = 0; index < nameCount; index++)
        {
            var ordinal = Read(ordinals + (ulong)(index * 2), 2);
            var pointer = Read(namePointers + (ulong)(index * 4), 4);
            if (ordinal.Length < 2 || pointer.Length < 4) break;
            names.TryAdd(BinaryPrimitives.ReadUInt16LittleEndian(ordinal),
                ReadAscii(ImageBase + BinaryPrimitives.ReadUInt32LittleEndian(pointer), 512) ?? "?");
        }
        for (var index = 0; index < functionCount; index++)
        {
            var slot = Read(functions + (ulong)(index * 4), 4);
            if (slot.Length < 4) break;
            var rva = BinaryPrimitives.ReadUInt32LittleEndian(slot);
            if (rva == 0) continue;
            var forwarded = rva >= directory.Rva && rva < directory.Rva + directory.Size;
            var name = names.GetValueOrDefault(index) ?? $"Ordinal_{ordinalBase + index}";
            exports.Add(new(name, ordinalBase + index, ImageBase + rva, forwarded ? ReadAscii(ImageBase + rva, 512) : null));
        }
        return exports;
    }

    private List<ulong> ReadUnwind((uint Rva, uint Size) directory)
    {
        var starts = new List<ulong>();
        for (uint at = 0; at + 12 <= directory.Size && starts.Count < 2_000_000; at += 12)
        {
            var entry = Read(ImageBase + directory.Rva + at, 12);
            if (entry.Length < 12) break;
            var begin = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            if (begin != 0) starts.Add(ImageBase + begin);
        }
        return starts;
    }

    public string? ReadAscii(ulong address, int limit)
    {
        var bytes = Read(address, limit);
        var end = bytes.IndexOf((byte)0);
        return end <= 0 ? null : Encoding.ASCII.GetString(bytes[..end]);
    }
}
