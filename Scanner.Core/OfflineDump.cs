using System.Buffers.Binary;
using System.Globalization;

namespace MemoryScanner.Core;

public sealed record DumpSummary(string Format, long FileSize, string Architecture, uint? Processors,
    uint? BugCheck, ulong[] Parameters, uint? HeaderVersion, uint? HeaderRevision, uint? Streams);

/// <summary>Reads Windows dump metadata and raw file ranges without mapping virtual addresses.</summary>
public static class OfflineDump
{
    private const int MaxHeaderSize = 0x2000;
    public const int MaxPreviewBytes = 256;

    public static async Task<DumpSummary> ReadSummaryAsync(string path)
    {
        await using var file = File.OpenRead(path);
        var header = new byte[(int)Math.Min(file.Length, MaxHeaderSize)];
        await file.ReadExactlyAsync(header);
        return Parse(header, file.Length);
    }

    public static DumpSummary Parse(ReadOnlySpan<byte> header, long fileSize)
    {
        if (header.StartsWith("MDMP"u8))
        {
            Require(header, fileSize, 32);
            return new("Windows minidump", fileSize, "", null, null, [], U32(header, 4) & 0xffff, null, U32(header, 8));
        }

        var is64 = header.StartsWith("PAGEDU64"u8);
        if (!is64 && !header.StartsWith("PAGEDUMP"u8))
            throw new InvalidDataException("Expected a Windows kernel dump or minidump signature.");

        Require(header, fileSize, is64 ? MaxHeaderSize : 0x1000);
        var machine = U32(header, is64 ? 0x30 : 0x20);
        var architecture = machine switch
        {
            0x014c => "x86",
            0x8664 => "x64",
            0xaa64 => "ARM64",
            _ => $"Machine 0x{machine:X4}"
        };
        var parameters = new ulong[4];
        for (var i = 0; i < parameters.Length; i++)
            parameters[i] = is64 ? BinaryPrimitives.ReadUInt64LittleEndian(header[(0x40 + i * 8)..])
                                 : U32(header, 0x2c + i * 4);

        return new(is64 ? "Windows 64-bit kernel dump" : "Windows 32-bit kernel dump", fileSize, architecture,
            U32(header, is64 ? 0x34 : 0x24), U32(header, is64 ? 0x38 : 0x28), parameters,
            U32(header, 0x08), U32(header, 0x0c), null);
    }

    public static async Task<string> ReadPreviewAsync(string path, ulong offset)
    {
        await using var file = File.OpenRead(path);
        if (offset >= (ulong)file.Length) throw new ArgumentException("The file offset is outside the dump.");
        file.Position = (long)offset;
        var bytes = new byte[(int)Math.Min(MaxPreviewBytes, file.Length - file.Position)];
        await file.ReadExactlyAsync(bytes);
        var lines = new List<string>();
        for (var index = 0; index < bytes.Length; index += 16)
        {
            var line = bytes.Skip(index).Take(16).Select(value => value.ToString("X2", CultureInfo.InvariantCulture));
            lines.Add($"{offset + (ulong)index:X12}  {string.Join(' ', line)}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static uint U32(ReadOnlySpan<byte> header, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(header[offset..]);

    private static void Require(ReadOnlySpan<byte> header, long fileSize, int minimum)
    {
        if (header.Length < minimum || fileSize < minimum)
            throw new InvalidDataException("The dump header is truncated.");
    }
}
