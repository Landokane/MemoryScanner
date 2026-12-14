using System.Buffers.Binary;
using System.Text;
using MemoryScanner.Core;
using MemoryScanner.Sources;
using ScanType = MemoryScanner.Core.ValueType;

namespace MemoryScanner.Tests;

/// <summary>The Cheat Engine–style scan options: hex, Not, formula, ranges, last digits, compare to first, new types.</summary>
[TestClass]
public sealed class ScanOptionTests
{
    private static readonly ScanOptions Int32 = new(ScanType.Int32);

    // Demo capture 1 has Int32 100 at 0x40, 0x120, and 0x200 (addresses 0x140001040, …). Capture 2: 0x40→75, 0x120→110, 0x200 unchanged.
    private static async Task<(Snapshot First, Snapshot Second)> Demo() =>
        (await new DemoSource(false).ReadAsync(), await new DemoSource(true).ReadAsync());

    private static string[] Offsets(ScanResult result) => result.Matches.Select(m => m.FileOffset).ToArray();

    [TestMethod]
    public async Task HexInputReadsWholeNumbersAsHex()
    {
        var (first, _) = await Demo();
        Assert.AreEqual(3, new ScanSession().First(first, Int32, CompareMode.Exact, "64", new ScanExtras(HexInput: true)).Count);
        Assert.AreEqual(0, new ScanSession().First(first, Int32, CompareMode.Exact, "64").Count, "Without Hex, 64 is decimal.");
        var error = Assert.ThrowsExactly<ArgumentException>(() =>
            new ScanSession().First(first, new ScanOptions(ScanType.Float32), CompareMode.Exact, "1", new ScanExtras(HexInput: true)));
        StringAssert.Contains(error.Message, "whole-number");
    }

    [TestMethod]
    public async Task NotKeepsWhatDoesNotMatch()
    {
        var (first, second) = await Demo();
        var session = new ScanSession();
        session.First(first, Int32, CompareMode.Exact, "100");
        var result = session.Next(second, Int32, CompareMode.Unchanged, null, new ScanExtras(Not: true));
        CollectionAssert.AreEqual(new[] { "0x40", "0x120" }, Offsets(result));
        StringAssert.Contains(session.History[^1].Display, "Not Unchanged");
        Assert.ThrowsExactly<ArgumentException>(() => new ScanSession().First(first, Int32, CompareMode.Unknown, null, new ScanExtras(Not: true)));
    }

    [TestMethod]
    public async Task FormulaScansUseValueAndPrevious()
    {
        var (first, second) = await Demo();
        var session = new ScanSession();
        Assert.AreEqual(3, session.First(first, Int32, CompareMode.Formula, "value == 100 and value % 10 == 0").Count);
        var result = session.Next(second, Int32, CompareMode.Formula, "value < previous && previous - value == 25");
        CollectionAssert.AreEqual(new[] { "0x40" }, Offsets(result));
        var error = Assert.ThrowsExactly<ArgumentException>(() => new ScanSession().First(first, Int32, CompareMode.Formula, "value > previous"));
        StringAssert.Contains(error.Message, "Next Scan");
    }

    [TestMethod]
    public void FormulaFollowsArithmeticRules()
    {
        Assert.AreEqual(14, ScanFormula.Parse("2 + 3 * 4").Evaluate(0));
        Assert.AreEqual(20, ScanFormula.Parse("(2 + 3) * 4").Evaluate(0));
        Assert.AreEqual(1, ScanFormula.Parse("value % 10 == 0 or value < 0").Evaluate(30));
        Assert.AreEqual(0, ScanFormula.Parse("not (value >= 5)").Evaluate(7));
        Assert.AreEqual(5, ScanFormula.Parse("max(abs(-5), min(2, 3))").Evaluate(0));
        Assert.AreEqual(255, ScanFormula.Parse("0xFF").Evaluate(0));
        Assert.IsFalse(ScanFormula.Parse("value % 0 == 0").IsTrue(5, 0), "Dividing by zero never matches.");
        Assert.IsTrue(ScanFormula.Parse("previous * 2 = value").UsesPrevious);
        foreach (var bad in new[] { "", "value >", "valu == 1", "exec(1)", "(value", "value == 1)" })
            Assert.ThrowsExactly<ArgumentException>(() => ScanFormula.Parse(bad), bad);
    }

    [TestMethod]
    public async Task RangeAndLastDigitsLimitWhereItLooks()
    {
        var (first, _) = await Demo();
        CollectionAssert.AreEqual(new[] { "0x120", "0x200" },
            Offsets(new ScanSession().First(first, Int32, CompareMode.Exact, "100", new ScanExtras(FromOffset: 0x100))));
        CollectionAssert.AreEqual(new[] { "0x40", "0x120" },
            Offsets(new ScanSession().First(first, Int32, CompareMode.Exact, "100", new ScanExtras(ToOffset: 0x120))));
        // Last digits look at the address: 0x140001040, 0x140001120, 0x140001200.
        CollectionAssert.AreEqual(new[] { "0x120" },
            Offsets(new ScanSession().First(first, Int32, CompareMode.Exact, "100", new ScanExtras(LastDigits: "20"))));
        Assert.AreEqual(3, new ScanSession().First(first, Int32, CompareMode.Exact, "100", new ScanExtras(LastDigits: "0")).Count);
        Assert.ThrowsExactly<ArgumentException>(() => new ScanSession().First(first, Int32, CompareMode.Exact, "100", new ScanExtras(LastDigits: "XYZ")));
    }

    [TestMethod]
    public void CompareToFirstScanUsesTheOriginalCapture()
    {
        Snapshot Capture(string name, byte value) => new(name, new byte[] { value, 0, 0, 0 });
        var options = new ScanOptions(ScanType.UInt8);
        var session = new ScanSession();
        session.First(Capture("a", 10), options, CompareMode.Exact, "10");
        Assert.AreEqual(1, session.Next(Capture("b", 20), options, CompareMode.Changed).Count);
        Assert.AreEqual(0, session.Next(Capture("c", 10), options, CompareMode.Unchanged).Count, "10 differs from the previous 20.");
        session.Undo();
        Assert.AreEqual(1, session.Next(Capture("c", 10), options, CompareMode.Unchanged, null, new ScanExtras(CompareToFirst: true)).Count,
            "10 is the same as the first capture.");
        Assert.ThrowsExactly<ArgumentException>(() =>
            new ScanSession().First(Capture("a", 1), options, CompareMode.Exact, "1", new ScanExtras(CompareToFirst: true)));
    }

    [TestMethod]
    public void TextScansMatchCaseAndEncoding()
    {
        var bytes = Encoding.UTF8.GetBytes("xx Hello hello HELLO xx").Concat(Encoding.Unicode.GetBytes("Hello")).ToArray();
        var snapshot = new Snapshot("text", bytes);
        var exact = new ScanSession().First(snapshot, new ScanOptions(ScanType.Text), CompareMode.Exact, "hello");
        CollectionAssert.AreEqual(new[] { "0x9" }, Offsets(exact));
        Assert.AreEqual("hello", exact.Matches[0].Current);
        Assert.AreEqual(5, exact.PatternLength);
        Assert.AreEqual(3, new ScanSession().First(snapshot, new ScanOptions(ScanType.Text), CompareMode.Exact, "hello", new ScanExtras(CaseSensitive: false)).Count);
        var wide = new ScanSession().First(snapshot, new ScanOptions(ScanType.Utf16Text), CompareMode.Exact, "Hello");
        CollectionAssert.AreEqual(new[] { "0x17" }, Offsets(wide));
        Assert.AreEqual("Hello", wide.Matches[0].Current);
        Assert.ThrowsExactly<ArgumentException>(() => new ScanSession().First(snapshot, new ScanOptions(ScanType.Text), CompareMode.BiggerThan, "a"));
        Assert.ThrowsExactly<ArgumentException>(() => new ScanSession().First(snapshot, new ScanOptions(ScanType.Text), CompareMode.Unknown));
    }

    [TestMethod]
    public void TextNextScansKeepTheLength()
    {
        var options = new ScanOptions(ScanType.Text);
        var session = new ScanSession();
        session.First(new("a", Encoding.UTF8.GetBytes("name: Bob  name: Bob")), options, CompareMode.Exact, "Bob");
        var renamed = new Snapshot("b", Encoding.UTF8.GetBytes("name: Amy  name: Bob"));
        CollectionAssert.AreEqual(new[] { "0x6" }, Offsets(session.Next(renamed, options, CompareMode.Changed)));
        session.Undo();
        Assert.AreEqual(1, session.Next(renamed, options, CompareMode.Exact, "Amy").Count);
        session.Undo();
        var error = Assert.ThrowsExactly<ArgumentException>(() => session.Next(renamed, options, CompareMode.Exact, "Amelia"));
        StringAssert.Contains(error.Message, "3 bytes");
    }

    [TestMethod]
    public void ByteArraysSupportWildcards()
    {
        var snapshot = new Snapshot("code", new byte[] { 0x90, 0x48, 0x8B, 0x05, 0x10, 0x48, 0x8B, 0x0D, 0x48, 0x8B });
        var options = new ScanOptions(ScanType.ByteArray);
        CollectionAssert.AreEqual(new[] { "0x1", "0x5" }, Offsets(new ScanSession().First(snapshot, options, CompareMode.Exact, "48 8B ??")));
        CollectionAssert.AreEqual(new[] { "0x1" }, Offsets(new ScanSession().First(snapshot, options, CompareMode.Exact, "488B05")));
        Assert.AreEqual("48 8B 05", new ScanSession().First(snapshot, options, CompareMode.Exact, "48 8b 05").Matches[0].Current);
        foreach (var bad in new[] { "", "4", "GG", "?? ??" })
            Assert.ThrowsExactly<ArgumentException>(() => new ScanSession().First(snapshot, options, CompareMode.Exact, bad), bad);
    }

    [TestMethod]
    public void AllSearchesSeveralTypesAndLabelsEachRow()
    {
        var bytes = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 100);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4), 100f);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(8), 100.0);
        var snapshot = new Snapshot("mixed", bytes);
        var all = new ScanOptions(ScanType.All);
        var result = new ScanSession().First(snapshot, all, CompareMode.Exact, "100");
        CollectionAssert.AreEqual(new[] { "Int32", "Float32", "Float64" }, result.Matches.Select(m => m.Type).ToArray());
        CollectionAssert.AreEqual(new[] { "0x0", "0x4", "0x8" }, Offsets(result));
        Assert.AreEqual(0, new ScanSession().First(snapshot, all, CompareMode.Exact, "3.5").Count, "3.5 skips Int32 instead of failing.");
        var bytesOnly = new ScanOptions(ScanType.All, AllTypes: ValueTypes.MaskOf([ScanType.UInt8]));
        Assert.AreEqual(1, new ScanSession().First(snapshot, bytesOnly, CompareMode.Exact, "100").Count);
        Assert.ThrowsExactly<ArgumentException>(() => new ScanSession().First(snapshot, new ScanOptions(ScanType.All, AllTypes: 0), CompareMode.Exact, "1"));
        StringAssert.StartsWith(ScanCsv.Format(result), ScanCsv.Header + ",Type");
        var saved = SavedAddresses.FromMatch(result.Matches[1], result);
        Assert.AreEqual(ScanType.Float32, saved.Type);
    }

    [TestMethod]
    public void CsvQuotesTextThatHasCommas()
    {
        var result = new ScanSession().First(new("t", Encoding.UTF8.GetBytes("a,b")), new ScanOptions(ScanType.Text), CompareMode.Exact, "a,b");
        StringAssert.Contains(ScanCsv.Format(result), "0x0,0x0,,\"a,b\",");
    }

    [TestMethod]
    public void SavedListsKeepGroupsColorsDisplayAndNotes()
    {
        var entries = new[]
        {
            SavedAddresses.Create("Health", 0x40, ScanType.Int32, group: "Player") with { Color = "Green", Display = ValueDisplay.Hex, Watch = true },
            SavedAddresses.Create("Name", 0x80, ScanType.Text, length: 3, group: "Player"),
        };
        var json = SavedAddresses.Save(entries, "Found health on capture 3.");
        var loaded = SavedAddresses.LoadList(json);
        CollectionAssert.AreEqual(entries, loaded.Addresses.ToArray());
        Assert.AreEqual("Found health on capture 3.", loaded.Notes);

        var bytes = new byte[0x90];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x40), -2);
        Encoding.UTF8.GetBytes("Bob").CopyTo(bytes, 0x80);
        var snapshot = new Snapshot("s", bytes);
        Assert.AreEqual("0xFFFFFFFE", SavedAddresses.ReadValue(snapshot, entries[0]));
        Assert.AreEqual("4294967294", SavedAddresses.ReadValue(snapshot, entries[0] with { Display = ValueDisplay.Unsigned }));
        Assert.AreEqual("-2", SavedAddresses.ReadValue(snapshot, entries[0] with { Display = ValueDisplay.Signed }));
        Assert.AreEqual("Bob", SavedAddresses.ReadValue(snapshot, entries[1]));
        Assert.AreEqual("Text (3 bytes)", entries[1].TypeText);

        Assert.ThrowsExactly<ArgumentException>(() => SavedAddresses.Create("x", 0, ScanType.Text));
        Assert.ThrowsExactly<ArgumentException>(() => SavedAddresses.Create("x", 0, ScanType.All));
        var v1 = """{"Version":1,"Addresses":[{"Description":"Old","FileOffset":"0x10","Type":"Int16","LittleEndian":true}]}""";
        Assert.AreEqual(new SavedAddress("Old", 0x10, ScanType.Int16), SavedAddresses.Load(v1).Single());
    }
}
