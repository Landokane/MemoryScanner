using System.Text;
using MemoryScanner.Core;
using MemoryScanner.Sources;
using ScanType = MemoryScanner.Core.ValueType;

namespace MemoryScanner.Tests;

[TestClass]
public sealed class CaptureToolTests
{
    private static Snapshot Bytes(params byte[] bytes) => new("t.bin", bytes, 0x1000);

    [TestMethod]
    public async Task HexLinesShowBytesChangesAndSavedNames()
    {
        var first = await new DemoSource(false).ReadAsync();
        var second = await new DemoSource(true).ReadAsync();
        var saved = new[] { SavedAddresses.Create("Health", 0x40, ScanType.Int32) };
        var hex = new HexDocument(second, first, saved);
        Assert.AreEqual((second.Bytes.Length + 15) / 16, hex.Count);
        var line = hex[0x40 / 16];
        Assert.AreEqual("00000040", line.OffsetText);
        Assert.StartsWith("4B 00 00 00", line.Hex); // 75 after the change
        Assert.IsTrue(line.Changed);
        Assert.AreEqual("Health", line.Marks);
        Assert.IsFalse(hex[0x200 / 16].Changed);
        Assert.AreEqual(0x40 / 16, ((System.Collections.IList)hex).IndexOf(line));
    }

    [TestMethod]
    public void HexFindWrapsAndSupportsTextAndWildcards()
    {
        var data = Encoding.ASCII.GetBytes("..Hello..hello..").Concat(new byte[] { 0x48, 0x8B, 0x05, 0x10 }).ToArray();
        var hex = new HexDocument(Bytes(data));
        Assert.AreEqual(2, hex.Find(ScanType.Text, "Hello", true, -1));
        Assert.AreEqual(9, hex.Find(ScanType.Text, "Hello", false, 2));
        Assert.AreEqual(2, hex.Find(ScanType.Text, "Hello", true, 2)); // wraps around to the only exact match
        Assert.AreEqual(16, hex.Find(ScanType.ByteArray, "48 ?? 05", true, 0));
        Assert.AreEqual(9, hex.Find(ScanType.Text, "hello", true, 16, forward: false));
        Assert.IsNull(hex.Find(ScanType.Text, "missing", true, 0));
        Assert.AreEqual(0x10, hex.Resolve("0x1010", true));
        Assert.ThrowsExactly<ArgumentException>(() => hex.Resolve("0x999", false));
    }

    [TestMethod]
    public void ChangeMapMergesNearbyChangesIntoRegions()
    {
        var before = new byte[64];
        var after = (byte[])before.Clone();
        after[4] = 1; after[6] = 2;   // one region (gap of 1)
        after[40] = 9;                // another
        var map = ChangeMap.Build(Bytes(before), Bytes(after), buckets: 8);
        Assert.AreEqual(3, map.ChangedBytes);
        Assert.AreEqual(2, map.RegionCount);
        Assert.AreEqual(4, map.Regions[0].Offset);
        Assert.AreEqual(3, map.Regions[0].Length);
        Assert.AreEqual("01 00 02", map.Regions[0].After);
        Assert.AreEqual(8, map.BucketSize);
        Assert.AreEqual(2, map.Buckets[0]);
        Assert.AreEqual(1, map.Buckets[5]);
        Assert.Contains("3 bytes changed", map.Summary);
        Assert.IsFalse(ChangeMap.Build(Bytes(before), Bytes(before)).Regions.Any());
    }

    [TestMethod]
    public async Task TimelineFollowsSavedAddressesAcrossCaptures()
    {
        var captures = new[] { await new DemoSource(false).ReadAsync(), await new DemoSource(true).ReadAsync() };
        var entries = new[] { SavedAddresses.Create("Health", 0x40, ScanType.Int32), SavedAddresses.Create("Same", 0x200, ScanType.Int32) };
        var rows = ValueTimeline.Build(captures, entries);
        CollectionAssert.AreEqual(new[] { "100", "75" }, rows[0].Values.ToArray());
        Assert.AreEqual(1, rows[0].Changes);
        Assert.AreEqual(0, rows[1].Changes);
        Assert.AreEqual(75.0, rows[0].Numbers[1]);
        var csv = ValueTimeline.ToCsv(["a.bin", "b.bin"], rows);
        Assert.StartsWith("Description,File Offset,Type,a.bin,b.bin", csv);
        Assert.Contains("Health,0x40,Int32,100,75", csv);
        Assert.ThrowsExactly<ArgumentException>(() => ValueTimeline.Build(captures, []));
    }

    [TestMethod]
    public void StructureGuessFindsTextNumbersFloatsAndPointers()
    {
        var data = new byte[48];
        Encoding.ASCII.GetBytes("Hero").CopyTo(data, 0);
        BitConverter.GetBytes(250).CopyTo(data, 4);
        BitConverter.GetBytes(1.5f).CopyTo(data, 8);
        BitConverter.GetBytes(0x1000UL + 0x20).CopyTo(data, 16); // points inside the capture (start 0x1000)
        var snapshot = Bytes(data);
        var fields = StructureView.Guess(snapshot, 0, 24);
        Assert.AreEqual(ScanType.Text, fields[0].Type);
        Assert.AreEqual(4, fields[0].Length);
        Assert.AreEqual(ScanType.Int32, fields[1].Type);
        Assert.AreEqual("250", StructureView.Read(snapshot, 0, fields[1], true));
        Assert.AreEqual(ScanType.Float32, fields[2].Type);
        Assert.AreEqual("1.5", StructureView.Read(snapshot, 0, fields[2], true));
        var pointer = fields.Single(field => field.Offset == 16);
        Assert.AreEqual(ScanType.UInt64, pointer.Type);
        Assert.Contains("0x20", StructureView.Note(snapshot, 0, pointer, true));
        Assert.AreEqual("outside this capture", StructureView.Read(snapshot, 40, pointer, true));
    }

    [TestMethod]
    public void StructureLayoutsSaveAndLoad()
    {
        var layout = new StructLayout("Player", [new(0, "name", ScanType.Text, 12), new(12, "health", ScanType.Int32), new(16, "", ScanType.Float32)]);
        var loaded = StructureView.Load(StructureView.Save(layout));
        Assert.AreEqual("Player", loaded.Name);
        Assert.HasCount(3, loaded.Fields);
        Assert.AreEqual("health", loaded.Fields[1].Name);
        Assert.AreEqual("field_10", loaded.Fields[2].Name);
        Assert.ThrowsExactly<ArgumentException>(() => StructureView.Load("{\"version\":2}"));
        Assert.ThrowsExactly<ArgumentException>(() => StructureView.Load("not json"));
    }

    [TestMethod]
    public void ScriptWriterKeepsDataPrivateAndStripsFences()
    {
        var prompt = ScriptWriter.Prompt("  list values under 50 ", null);
        Assert.StartsWith("Write a script that does this: list values under 50", prompt);
        Assert.Contains(ScanCsv.Header, ScriptWriter.Instructions(ScriptLanguage.Python));
        Assert.Contains("anti-cheat", ScriptWriter.Instructions(ScriptLanguage.Lua));
        Assert.AreEqual("print(1)" + Environment.NewLine, ScriptWriter.Clean("```python\nprint(1)\n```"));
        Assert.AreEqual(".ps1", ScriptWriter.Extension(ScriptLanguage.PowerShell));
        Assert.ThrowsExactly<ArgumentException>(() => ScriptWriter.Prompt(" ", null));
    }

    [TestMethod]
    public async Task FilesBiggerThanSixteenMegabytesLoadAndScan()
    {
        var path = Path.Combine(Path.GetTempPath(), $"scanner-big-{Guid.NewGuid():N}.bin");
        try
        {
            var bytes = new byte[40 * 1024 * 1024];
            BitConverter.GetBytes(123456789).CopyTo(bytes, 0x2000000);
            await File.WriteAllBytesAsync(path, bytes);
            var capture = await new RawFileSource(path).ReadAsync();
            Assert.AreEqual(bytes.Length, capture.Bytes.Length);
            var result = new ScanSession().First(capture, new ScanOptions(ScanType.Int32), CompareMode.Exact, "123456789");
            Assert.AreEqual(1, result.Count);
        }
        finally { File.Delete(path); }
        Assert.AreEqual(ScanSession.MaxHistory, ScanSession.HistoryFor(16 * 1024 * 1024));
        Assert.AreEqual(4, ScanSession.HistoryFor(200 * 1024 * 1024));
        Assert.AreEqual(2, ScanSession.HistoryFor(Snapshot.MaxBytes));
    }
}
