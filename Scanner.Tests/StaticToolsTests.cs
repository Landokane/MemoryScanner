using System.Buffers.Binary;
using MemoryScanner.Core;
using ValueType = MemoryScanner.Core.ValueType;

namespace MemoryScanner.Tests;

[TestClass]
public sealed class StaticToolsTests
{
    // ---------- Pointer-path finder ----------

    [TestMethod]
    public void PointerScanFindsAChainThroughAStaticBase()
    {
        const ulong start = 0x10000;
        var bytes = new byte[0x200];
        // base (static) at 0x10000 points to 0x10078; 0x10078 + 0x8 = 0x10080
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x00), 0x10078);
        // link at 0x10080 points to 0x100F8; 0x100F8 + 0x8 = 0x10100 = target
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x80), 0x100F8);
        var snapshot = new Snapshot("test", bytes, start);
        const ulong target = 0x10100;

        // Restrict the static base to the first 8 bytes, so only 0x10000 can anchor a chain.
        // A small max offset rules out base 0x10000's own pointer (0x88 below the target), forcing the two-hop chain.
        var options = new PointerScanOptions(PointerSize: 8, MaxOffset: 0x10, MaxDepth: 4, Alignment: 8,
            StaticStart: start, StaticEnd: start + 8);
        var paths = PointerScan.Find(snapshot, target, options);

        Assert.IsGreaterThan(0, paths.Count);
        foreach (var path in paths)
            Assert.AreEqual(target, PointerScan.Evaluate(snapshot, path, 8), $"Every path must land on the target: {path.Expression}");
        var anchored = paths.First(p => p.Base == start);
        Assert.AreEqual(2, anchored.Depth);
        CollectionAssert.AreEqual(new[] { 0x8, 0x8 }, anchored.Offsets.ToArray());
    }

    [TestMethod]
    public void PointerScanPrefersShorterChainsAndRejectsTargetsOutsideTheSnapshot()
    {
        const ulong start = 0x20000;
        var bytes = new byte[0x200];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x80), 0x200F8); // 0x200F8 + 0x8 = 0x20100
        var snapshot = new Snapshot("test", bytes, start);
        const ulong target = 0x20100;

        var paths = PointerScan.Find(snapshot, target, new PointerScanOptions(MaxOffset: 0x100, Alignment: 8));
        Assert.IsGreaterThan(0, paths.Count);
        Assert.AreEqual(1, paths[0].Depth, "A direct one-hop chain should come first.");
        Assert.AreEqual(target, PointerScan.Evaluate(snapshot, paths[0], 8));

        Assert.ThrowsExactly<ArgumentException>(() => PointerScan.Find(snapshot, 0x999, new PointerScanOptions()));
        Assert.ThrowsExactly<ArgumentException>(() => PointerScan.Find(snapshot, target, new PointerScanOptions(PointerSize: 5)));
    }

    [TestMethod]
    public void PointerPathExpressionReadsLikeCheatEngine()
    {
        var path = new PointerPath(0x40000, new[] { 0x18, 0x8, 0x0 });
        Assert.AreEqual("[[[0x40000]+0x18]+0x8]+0x0", path.Expression);
        Assert.AreEqual(3, path.Depth);
    }

    // ---------- Structure dissect (reusing the existing StructureView engine) ----------

    [TestMethod]
    public void StructureViewGuessesPointersAndTextAndReadsThem()
    {
        const ulong start = 0x3000;
        var bytes = new byte[64];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0), 0x3020); // pointer into the snapshot
        "player one"u8.CopyTo(bytes.AsSpan(8));
        var snapshot = new Snapshot("live", bytes, start);

        var fields = StructureView.Guess(snapshot, 0, 40);
        Assert.AreEqual(0, fields[0].Offset);
        Assert.AreEqual(ValueType.UInt64, fields[0].Type);
        Assert.IsTrue(fields.Any(f => f.Type == ValueType.Text), "The text should be guessed as a string.");

        Assert.Contains("3020", StructureView.Read(snapshot, 0, fields[0], true));
        Assert.Contains("points inside this capture", StructureView.Note(snapshot, 0, fields[0], true));
    }
}
