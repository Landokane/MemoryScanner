using MemoryScanner.Core.Disassembly;

namespace MemoryScanner.Tests;

[TestClass]
public sealed class DebuggerFeatureTests
{
    private static Task<CodeAnalysis> Demo() => CodeAnalysis.AnalyzeAsync(DemoProgram.Open());

    [TestMethod]
    public void CalculatorFollowsPrecedenceHexAndWraparound()
    {
        ulong NoNames(string name) => throw new ArgumentException($"No name {name}");
        Assert.AreEqual(14UL, ExpressionCalculator.Evaluate("2 + 3 * 4", NoNames));
        Assert.AreEqual(20UL, ExpressionCalculator.Evaluate("(2 + 3) * 4", NoNames));
        Assert.AreEqual(0x40UL, ExpressionCalculator.Evaluate("0x1040 - 0x1000", NoNames));
        Assert.AreEqual(104UL, ExpressionCalculator.Evaluate("1Ah * 4", NoNames));
        Assert.AreEqual(0x10UL, ExpressionCalculator.Evaluate("1 << 4", NoNames));
        Assert.AreEqual(0xF0UL, ExpressionCalculator.Evaluate("0xFF & ~0xF", NoNames));
        Assert.AreEqual(ulong.MaxValue, ExpressionCalculator.Evaluate("0 - 1", NoNames), "Math wraps like a 64-bit register.");
        Assert.AreEqual(5UL, ExpressionCalculator.Evaluate("start + 5", name => name == "start" ? 0UL : NoNames(name)));
        Assert.ThrowsExactly<ArgumentException>(() => ExpressionCalculator.Evaluate("1 / 0", NoNames));
        Assert.ThrowsExactly<ArgumentException>(() => ExpressionCalculator.Evaluate("(1 + 2", NoNames));
        Assert.ThrowsExactly<ArgumentException>(() => ExpressionCalculator.Evaluate("12ab", NoNames));
        Assert.ThrowsExactly<ArgumentException>(() => ExpressionCalculator.Evaluate(new string('(', 200) + "1" + new string(')', 200), NoNames));
    }

    [TestMethod]
    public async Task CalculatorExplainsWhereAnAddressIsInTheFile()
    {
        var analysis = await Demo();
        var entry = analysis.Image.EntryPoint;
        var lines = string.Join("\n", ExpressionCalculator.Explain(entry, analysis));
        Assert.Contains($"0x{entry:X}", lines);
        Assert.Contains("RVA", lines);
        Assert.Contains("file offset", lines);
        var asRva = string.Join("\n", ExpressionCalculator.Explain(entry - analysis.Image.ImageBase, analysis));
        Assert.Contains("As RVA", asRva);
        Assert.Contains("\"ABCD\"", string.Join("\n", ExpressionCalculator.Explain(0x44434241, null)));
    }

    [TestMethod]
    public async Task BookmarksToggleListAndSurviveSaving()
    {
        var analysis = await Demo();
        var entry = analysis.Image.EntryPoint;
        var before = analysis.Revision;
        Assert.IsTrue(analysis.ToggleBookmark(entry, "start here"));
        Assert.IsGreaterThan(before, analysis.Revision);
        Assert.HasCount(1, analysis.BookmarkRows());
        Assert.AreEqual("start here", analysis.BookmarkRows()[0].Note);
        Assert.IsTrue(analysis.Symbols().Any(row => row.Address == entry));
        var json = analysis.SaveNotes();

        var other = await Demo();
        other.LoadNotes(json);
        Assert.AreEqual("start here", other.Bookmarks[entry]);
        Assert.IsFalse(analysis.ToggleBookmark(entry), "A second toggle removes it.");
        Assert.HasCount(0, analysis.BookmarkRows());
        Assert.ThrowsExactly<ArgumentException>(() => analysis.ToggleBookmark(1));
    }

    [TestMethod]
    public async Task DatabaseSavesReloadsKeepsABackupAndClears()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"scanner-db-{Guid.NewGuid():N}");
        try
        {
            var database = new NotesDatabase(folder);
            var analysis = await Demo();
            var entry = analysis.Image.EntryPoint;
            Assert.AreEqual(-1, database.Reload(analysis), "No database before the first save.");

            analysis.Rename(entry, "FirstName");
            database.Save(analysis);
            Assert.IsTrue(database.Exists(analysis));
            Assert.IsFalse(database.HasBackup(analysis));

            analysis.Rename(entry, "SecondName");
            analysis.ToggleBookmark(entry);
            analysis.FreeNotes = "remember this";
            database.Save(analysis);
            Assert.IsTrue(database.HasBackup(analysis));

            var reopened = await Demo();
            database.Reload(reopened);
            Assert.AreEqual("SecondName", reopened.UserNames[entry]);
            Assert.IsTrue(reopened.Bookmarks.ContainsKey(entry));
            Assert.AreEqual("remember this", reopened.FreeNotes);

            database.RestoreBackup(reopened);
            Assert.AreEqual("FirstName", reopened.UserNames[entry]);
            Assert.AreEqual(0, reopened.Bookmarks.Count, "The backup is from before the bookmark.");
            database.RestoreBackup(reopened);
            Assert.AreEqual("SecondName", reopened.UserNames[entry], "Restoring twice undoes the restore.");

            database.Clear(reopened);
            Assert.AreEqual(0, reopened.UserNames.Count);
            Assert.AreEqual("", reopened.FreeNotes);
            database.RestoreBackup(reopened);
            Assert.AreEqual("SecondName", reopened.UserNames[entry], "Clear keeps the old copy as the backup.");

            File.WriteAllText(database.PathFor(reopened.Image.Fingerprint), "{ not json");
            Assert.ThrowsExactly<System.Text.Json.JsonException>(() => database.Reload(reopened));
            Assert.AreEqual("SecondName", reopened.UserNames[entry], "A broken database doesn't wipe what is open.");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    [TestMethod]
    public void CommandBarParsesCalculatorBookmarksAndDatabase()
    {
        Assert.AreEqual(CommandAction.Calc, DisasmCommand.Parse("? start + 0x20").Action);
        Assert.AreEqual("start + 0x20", DisasmCommand.Parse("? start + 0x20").Argument);
        Assert.AreEqual(CommandAction.Help, DisasmCommand.Parse("?").Action, "A bare ? still shows help.");
        Assert.AreEqual(CommandAction.Calc, DisasmCommand.Parse("calc 1+1").Action);
        Assert.AreEqual(CommandAction.Bookmark, DisasmCommand.Parse("bm").Action);
        Assert.AreEqual("0x1040", DisasmCommand.Parse("bm 0x1040").Argument);
        Assert.AreEqual(CommandAction.Bookmarks, DisasmCommand.Parse("bookmarks").Action);
        Assert.AreEqual("restore", DisasmCommand.Parse("db restore").Argument);
        Assert.AreEqual("save", DisasmCommand.Parse("db").Argument);
        Assert.ThrowsExactly<ArgumentException>(() => DisasmCommand.Parse("db wipe"));
    }
}
