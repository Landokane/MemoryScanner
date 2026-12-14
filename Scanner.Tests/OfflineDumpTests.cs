using System.Buffers.Binary;
using MemoryScanner.Core;

namespace MemoryScanner.Tests;

[TestClass]
public sealed class OfflineDumpTests
{
    [TestMethod]
    [DataRow(false, 0x1000, 0x20, 0x28, 0x2c)]
    [DataRow(true, 0x2000, 0x30, 0x38, 0x40)]
    public void ReadsBugCheckInBothHeaderLayouts(bool wide, int length, int machine, int bugCheck, int parameters)
    {
        var header = new byte[length];
        (wide ? "PAGEDU64"u8 : "PAGEDUMP"u8).CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(machine), wide ? 0x8664u : 0x014cu);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(bugCheck), 0x9fu);
        if (wide) BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(parameters), 0x123456789ABCDEF0);
        else BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(parameters), 0x12345678);
        var dump = OfflineDump.Parse(header, length);
        Assert.AreEqual(wide ? "x64" : "x86", dump.Architecture);
        Assert.AreEqual(0x9fu, dump.BugCheck);
        Assert.AreEqual(wide ? 0x123456789ABCDEF0ul : 0x12345678ul, dump.Parameters[0]);
    }

    [TestMethod]
    public void RejectsTruncatedHeadersAndDistinguishesMinidumps()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => OfflineDump.Parse("PAGEDU64"u8, 8));
        var header = new byte[32];
        "MDMP"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 3);
        var summary = OfflineDump.Parse(header, header.Length);
        Assert.AreEqual(3u, summary.Streams);
        Assert.IsNull(summary.BugCheck);
    }

    [TestMethod]
    public async Task PreviewStopsAtEndOfFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, [0x01, 0xaa, 0xfe]);
            Assert.AreEqual("000000000001  AA FE", await OfflineDump.ReadPreviewAsync(path, 1));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => OfflineDump.ReadPreviewAsync(path, 3));
        }
        finally { File.Delete(path); }
    }
}
