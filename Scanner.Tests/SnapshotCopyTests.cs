using MemoryScanner.Core;

namespace MemoryScanner.Tests;

[TestClass]
public sealed class SnapshotCopyTests
{
    [TestMethod]
    public async Task FillRepeatsAcrossWriteBoundaryAndAppendsZeros()
    {
        var source = Enumerable.Repeat((byte)0x7E, 70_000).ToArray();
        var snapshot = new Snapshot("test.bin", source);
        var path = Path.Combine(Path.GetTempPath(), $"scanner-copy-{Guid.NewGuid():N}.bin");
        try
        {
            var edit = new SnapshotCopyEdit(snapshot, 2, 69_995, "AA BB CC", 1);
            await edit.SaveNewAsync(path);
            var result = await File.ReadAllBytesAsync(path);
            Assert.AreEqual(71_024, result.Length);
            CollectionAssert.AreEqual(new byte[] { 0x7E, 0x7E }, result[..2]);
            CollectionAssert.AreEqual(new byte[] { 0xAA, 0xBB, 0xCC, 0xAA, 0xBB, 0xCC }, result[65_534..65_540]);
            CollectionAssert.AreEqual(new byte[] { 0x7E, 0x7E, 0x7E }, result[69_997..70_000]);
            Assert.IsTrue(result[70_000..].All(value => value == 0));
            Assert.IsTrue(source.All(value => value == 0x7E));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task EditsRejectInvalidRangesAndDoNotReplaceExistingFiles()
    {
        var snapshot = new Snapshot("test.bin", new byte[] { 0xAA, 0xBB });
        Assert.ThrowsExactly<ArgumentException>(() => new SnapshotCopyEdit(snapshot, 1, 2, "00", 0));
        Assert.ThrowsExactly<ArgumentException>(() => new SnapshotCopyEdit(snapshot, 0, 1, "??", 0));
        Assert.ThrowsExactly<ArgumentException>(() => new SnapshotCopyEdit(snapshot, 0, 0, "", ulong.MaxValue));

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, [0x11]);
            var edit = new SnapshotCopyEdit(snapshot, 0, 1, "00", 0);
            await Assert.ThrowsExactlyAsync<IOException>(() => edit.SaveNewAsync(path));
            CollectionAssert.AreEqual(new byte[] { 0x11 }, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
