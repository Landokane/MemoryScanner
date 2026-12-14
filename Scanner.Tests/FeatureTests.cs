using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MemoryScanner.Core;
using MemoryScanner.Core.Disassembly;
using MemoryScanner.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScanType = MemoryScanner.Core.ValueType;

namespace MemoryScanner.Tests;

[TestClass]
public sealed class FeatureTests
{
    private static readonly ScanOptions Int32 = new(ScanType.Int32);

    // ---------- Main scanner: comparisons ----------

    [TestMethod]
    public async Task BiggerSmallerAndBetweenStartAScan()
    {
        var capture = await new DemoSource(false).ReadAsync();
        Assert.AreEqual(3, new ScanSession().First(capture, Int32, CompareMode.BiggerThan, "99").Count);
        Assert.AreEqual(0, new ScanSession().First(capture, Int32, CompareMode.BiggerThan, "100").Count, "Bigger than is strict.");
        Assert.AreEqual(4096 / 4 - 3, new ScanSession().First(capture, Int32, CompareMode.SmallerThan, "1").Count);
        Assert.AreEqual(3, new ScanSession().First(capture, Int32, CompareMode.Between, "50..150").Count);
        Assert.AreEqual(3, new ScanSession().First(capture, Int32, CompareMode.Between, "150..50").Count, "A reversed range is swapped.");
        Assert.AreEqual(3, new ScanSession().First(capture, Int32, CompareMode.Between, "100..100").Count, "Both ends are included.");
        Assert.ThrowsExactly<ArgumentException>(() => new ScanSession().First(capture, Int32, CompareMode.Between, "50"));
        Assert.ThrowsExactly<ArgumentException>(() => new ScanSession().First(capture, Int32, CompareMode.IncreasedBy, "5"));
    }

    [TestMethod]
    public async Task IncreasedByAndDecreasedByNeedTheExactAmount()
    {
        var session = new ScanSession();
        session.First(await new DemoSource(false).ReadAsync(), Int32, CompareMode.Exact, "100");
        var second = await new DemoSource(true).ReadAsync(); // 0x40: 100→75, 0x120: 100→110, 0x200 unchanged
        Assert.AreEqual("0x40", session.Next(second, Int32, CompareMode.DecreasedBy, "25").Matches.Single().FileOffset);
        session.Undo();
        Assert.AreEqual("0x120", session.Next(second, Int32, CompareMode.IncreasedBy, "0xA").Matches.Single().FileOffset);
        session.Undo();
        Assert.AreEqual(0, session.Next(second, Int32, CompareMode.IncreasedBy, "11").Count);
        session.Undo();
        Assert.ThrowsExactly<ArgumentException>(() => session.Next(second, Int32, CompareMode.IncreasedBy, "-5"));
        Assert.AreEqual("0x200", session.Next(second, Int32, CompareMode.Between, "90..105").Matches.Single().FileOffset);
    }

    [TestMethod]
    public void ChangedByAllowsForHowDecimalsAreStored()
    {
        static Snapshot Floats(string name, float value)
        {
            var bytes = new byte[8];
            BinaryPrimitives.WriteSingleLittleEndian(bytes, value);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4), 7f);
            return new(name, bytes);
        }
        var options = new ScanOptions(ScanType.Float32);
        var session = new ScanSession();
        session.First(Floats("a", 1.1f), options, CompareMode.Unknown);
        var result = session.Next(Floats("b", 1.2f), options, CompareMode.IncreasedBy, "0.1");
        Assert.AreEqual("0x0", result.Matches.Single().FileOffset, "1.1 → 1.2 counts as +0.1 even though floats round.");
        Assert.AreEqual(1, session.Next(Floats("c", 1.2f), options, CompareMode.Between, "1.19..1.21").Count);
    }

    [TestMethod]
    public async Task HistoryListsStepsAndRestoresAnyOfThem()
    {
        var session = new ScanSession();
        var first = session.First(await new DemoSource(false).ReadAsync(), Int32, CompareMode.Exact, "100");
        var second = await new DemoSource(true).ReadAsync();
        session.Next(second, Int32, CompareMode.Changed);
        session.Next(second, Int32, CompareMode.SmallerThan, "100");
        var steps = session.History;
        Assert.AreEqual(3, steps.Count);
        Assert.AreEqual("1. First · Exact 100 · Demo capture 1 → 3 matches", steps[0].Display);
        Assert.AreEqual("2. Next · Changed · Demo capture 2 → 2 matches", steps[1].Display);
        Assert.AreEqual("3. Next · Smaller than 100 · Demo capture 2 → 1 match", steps[2].Display);
        Assert.AreSame(first, session.RestoreTo(1));
        Assert.AreEqual(1, session.History.Count);
        Assert.IsFalse(session.CanUndo);
        Assert.ThrowsExactly<ArgumentException>(() => session.RestoreTo(3));

        for (var index = 0; index < 10; index++) session.Next(second, Int32, CompareMode.Unchanged);
        Assert.AreEqual(ScanSession.MaxHistory, session.History.Count, "Old steps are dropped to bound memory.");
        Assert.AreEqual(13, session.History[^1].Number, "Numbers keep counting after a restore, so each step stays unique.");
    }

    // ---------- Main scanner: saved addresses ----------

    [TestMethod]
    public async Task SavedAddressesReadEachCaptureAndRoundTrip()
    {
        var session = new ScanSession();
        var result = session.First(await new DemoSource(false).ReadAsync(), Int32, CompareMode.Exact, "100");
        var entry = SavedAddresses.FromMatch(result.Matches[0], Int32, "  Player   health ");
        Assert.AreEqual("Player health", entry.Description);
        Assert.AreEqual(0x40UL, entry.FileOffset);
        var second = await new DemoSource(true).ReadAsync();
        Assert.AreEqual("75", SavedAddresses.ReadValue(second, entry));
        Assert.AreEqual("0x140001040", SavedAddresses.AddressText(second, entry));
        Assert.AreEqual("outside this capture", SavedAddresses.ReadValue(new("tiny", new byte[2]), entry));
        Assert.AreEqual("", SavedAddresses.ReadValue(null, entry));

        var json = SavedAddresses.Save([entry, entry with { Description = "Big", Type = ScanType.UInt64, LittleEndian = false }]);
        var loaded = SavedAddresses.Load(json);
        CollectionAssert.AreEqual(new[] { entry, entry with { Description = "Big", Type = ScanType.UInt64, LittleEndian = false } }, loaded.ToArray());
        Assert.ThrowsExactly<ArgumentException>(() => SavedAddresses.Load("{\"Version\":1,\"Addresses\":[{\"Description\":\"x\",\"FileOffset\":\"0x0\",\"Type\":\"Int128\"}]}"));
        Assert.ThrowsExactly<ArgumentException>(() => SavedAddresses.Load("not json"));
        Assert.ThrowsExactly<ArgumentException>(() => SavedAddresses.Load("{\"Version\":9,\"Addresses\":[]}"));
    }

    [TestMethod]
    public async Task SmartScanAcceptsTheNewComparisons()
    {
        GuidedStep[] plan = [
            new(new GuidedDemoSource(1), "between 50 and 150"),
            new(new GuidedDemoSource(2), "decreased by 25"),
            new(new GuidedDemoSource(3), "<70")
        ];
        var result = await GuidedScan.RunAsync(plan, Int32);
        CollectionAssert.AreEqual(new[] { 3, 1, 1 }, result.Steps.Select(step => step.Remaining).ToArray());
        Assert.AreEqual("62", result.Result.Matches.Single().Current);

        GuidedStep[] invalid = [new(new GuidedDemoSource(1), "increased by 5"), new(new GuidedDemoSource(2), "Changed")];
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => GuidedScan.RunAsync(invalid, Int32));
    }

    // ---------- Disassembly: overview and hashes ----------

    [TestMethod]
    public void OverviewExplainsTheDemoProgram()
    {
        var image = DemoProgram.Open();
        var overview = PeOverview.Build(image);
        Assert.AreEqual("64-bit console program", overview.Facts.Single(f => f.Label == "Kind").Value);
        Assert.AreEqual("Not recorded", overview.Facts.Single(f => f.Label == "Built").Value);
        Assert.IsFalse(overview.Security.Single(s => s.Name == "ASLR").Enabled);
        Assert.IsFalse(overview.Security.Single(s => s.Name == "DEP").Enabled);
        Assert.IsTrue(overview.Highlights.Any(h => h.StartsWith("ASLR and DEP are off")));
        Assert.IsFalse(overview.IsSigned);
        Assert.IsFalse(overview.IsDotNet);
        Assert.AreEqual(0, overview.OverlaySize);
        CollectionAssert.AreEqual(new[] { ".text", ".rdata" }, overview.Sections.Select(s => s.Name).ToArray());
        StringAssert.Contains(overview.Sections[0].Note, "entry point");
        Assert.IsTrue(overview.Sections[0].Entropy is > 0 and < 8);
        CollectionAssert.AreEqual(new[] { "Export table", "Import table", "Import address table" }, overview.Directories.Select(d => d.Name).ToArray());

        Assert.AreEqual(image.Fingerprint.ToLowerInvariant(), overview.Hashes.Sha256);
        var expected = Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes("kernel32.exitprocess"))).ToLowerInvariant();
        Assert.AreEqual(expected, overview.Hashes.ImpHash);
        Assert.AreEqual(32, overview.Hashes.Md5.Length);
        Assert.AreEqual(40, overview.Hashes.Sha1.Length);
        CollectionAssert.AreEqual(new[] { "SHA-256", "SHA-1", "MD5", "imphash" }, overview.Hashes.Rows.Select(r => r.Name).ToArray());
    }

    [TestMethod]
    public void ImpHashFollowsPefileRules()
    {
        PeImport[] imports = [new("KERNEL32.dll", "ExitProcess", 0), new("WS2_32.dll", "#23", 0), new("user32.DRV", "MessageBoxW", 0)];
        var expected = Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes("kernel32.exitprocess,ws2_32.ord23,user32.drv.messageboxw"))).ToLowerInvariant();
        Assert.AreEqual(expected, PeOverview.ImpHash(imports));
        Assert.AreEqual("", PeOverview.ImpHash([]));
    }

    [TestMethod]
    public void EntropyRangesFromZeroToEight()
    {
        Assert.AreEqual(0, PeOverview.Entropy(new byte[100]));
        Assert.AreEqual(0, PeOverview.Entropy([]));
        Assert.AreEqual(8, PeOverview.Entropy(Enumerable.Range(0, 256 * 4).Select(i => (byte)i).ToArray()), 1e-9);
        Assert.AreEqual(1, PeOverview.Entropy([0, 1, 0, 1]), 1e-9);
    }

    [TestMethod]
    public void OverviewOfARealSystemDll()
    {
        var path = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        if (!File.Exists(path)) Assert.Inconclusive("kernel32.dll is not available on this machine.");
        var overview = PeOverview.Build(PeImage.Parse("kernel32.dll", File.ReadAllBytes(path)));
        StringAssert.EndsWith(overview.Facts.Single(f => f.Label == "Header checksum").Value, "(matches)", "Windows' own DLLs carry correct checksums.");
        StringAssert.Contains(overview.Facts.Single(f => f.Label == "Kind").Value, "DLL");
        Assert.IsTrue(overview.Security.Single(s => s.Name == "ASLR").Enabled);
        Assert.IsTrue(overview.Security.Single(s => s.Name == "DEP").Enabled);
        Assert.IsTrue(overview.Security.Single(s => s.Name == "Control Flow Guard").Enabled);
        StringAssert.EndsWith(overview.PdbPath ?? "", "kernel32.pdb", StringComparison.OrdinalIgnoreCase);
        Assert.AreNotEqual("", overview.Hashes.ImpHash);
    }

    // ---------- Disassembly: function graph ----------

    [TestMethod]
    public void GraphSplitsABranchIntoThreeBlocks()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        var graph = analysis.Graph(DemoProgram.CheckValue + 3); // any address inside the function works
        Assert.AreEqual(DemoProgram.CheckValue, graph.Function);
        CollectionAssert.AreEqual(new[] { DemoProgram.CheckValue, DemoProgram.CheckValue + 5, DemoProgram.CheckValueZero },
            graph.Blocks.Select(b => b.Start).Order().ToArray());
        var entry = graph.Blocks.Single(b => b.IsEntry);
        Assert.AreEqual(0, entry.Layer);
        Assert.AreEqual("branches on a condition", entry.Exit);
        Assert.IsTrue(graph.Blocks.Where(b => !b.IsEntry).All(b => b.Layer == 1 && b.Exit == "returns to the caller"));
        Assert.AreEqual((DemoProgram.CheckValueZero, EdgeKind.Taken), (graph.Edges.Single(e => e.Kind == EdgeKind.Taken).To, EdgeKind.Taken));
        Assert.AreEqual(DemoProgram.CheckValue + 5, graph.Edges.Single(e => e.Kind == EdgeKind.NotTaken).To);
        Assert.AreEqual(0, graph.LoopCount);
        Assert.IsTrue(graph.Blocks.All(b => b.Width > 0 && b.Height > 0 && b.X >= 0 && b.Y >= 0));
        Assert.IsTrue(graph.Blocks.All(b => b.X + b.Width <= graph.Width && b.Y + b.Height <= graph.Height), "Blocks fit inside the canvas.");
        Assert.IsTrue(graph.Edges.All(e => e.Points.Count >= 2 && e.Points[^1].Y == graph.Blocks.Single(b => b.Start == e.To).Y), "Arrows end on the target's top edge.");
        StringAssert.Contains(graph.Summary, "3 blocks");
        Assert.AreSame(entry, graph.BlockContaining(DemoProgram.CheckValue + 3));
    }

    [TestMethod]
    public void GraphKeepsCallsInOneBlockAndFindsLoops()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        var start = analysis.Graph(DemoProgram.Start);
        Assert.AreEqual(1, start.Blocks.Count, "Calls return, so they don't end a block.");
        Assert.AreEqual(7, start.Blocks[0].Lines.Count);
        Assert.AreEqual("start", start.Blocks[0].Title);
        Assert.IsTrue(start.Blocks[0].Lines.Any(line => line.Comment == "\"Hello from the demo program\""));

        // Patch AddNumbers into a countdown loop: dec ecx; jnz back; ret
        var bytes = DemoProgram.Build();
        byte[] loop = [0xFF, 0xC9, 0x75, 0xFC, 0xC3];
        loop.CopyTo(bytes, 0x220);
        var looped = CodeAnalysis.Analyze(PeImage.Parse("loop.exe", bytes)).Graph(DemoProgram.AddNumbers);
        Assert.AreEqual(2, looped.Blocks.Count);
        Assert.AreEqual(1, looped.LoopCount);
        var back = looped.Edges.Single(e => e.IsLoop);
        Assert.AreEqual((DemoProgram.AddNumbers, DemoProgram.AddNumbers, EdgeKind.Taken), (back.From, back.To, back.Kind));
        Assert.IsTrue(back.Points.Max(p => p.X) > looped.Blocks.Max(b => b.X + b.Width), "Loops route around the right side.");

        Assert.ThrowsExactly<ArgumentException>(() => analysis.Graph(DemoProgram.Message));
    }

    // ---------- Scan assistant: your own question ----------

    [TestMethod]
    public async Task TypedQuestionsGoIntoThePromptAndBrief()
    {
        var session = new ScanSession();
        var result = session.First(await new DemoSource(false).ReadAsync(), new ScanOptions(ScanType.Int32), CompareMode.Exact, "100");
        var prompt = ScanAdvice.ModelPrompt(result, focus: CoachingFocus.Question, question: "  Why are there   3 matches? ");
        StringAssert.StartsWith(prompt, "The user's question: Why are there 3 matches?");
        StringAssert.Contains(prompt, "Matched: 3.");
        StringAssert.Contains(prompt, "Byte order: little endian.");
        var brief = ScanAdvice.Brief(null, focus: CoachingFocus.Question, question: "What is alignment?");
        StringAssert.StartsWith(brief, "You are the built-in coach");
        StringAssert.Contains(brief, "Decline help with cheating in online games");
        StringAssert.Contains(brief, "They haven't run a scan yet.");
        Assert.ThrowsExactly<ArgumentException>(() => ScanAdvice.CleanQuestion("   "));
        Assert.ThrowsExactly<ArgumentException>(() => ScanAdvice.CleanQuestion(new string('a', ScanAdvice.MaxQuestion + 1)));
    }

    [TestMethod]
    public void BuiltInCoachAnswersCommonQuestions()
    {
        StringAssert.Contains(ScanAdvice.AnswerOffline("What does byte order mean?", null), "Byte order determines");
        StringAssert.Contains(ScanAdvice.AnswerOffline("Why did I get zero matches?", null), "same layout");
        Assert.IsNull(ScanAdvice.AnswerOffline("What's the weather like?", null));
    }

    // ---------- Disassembly: commands, tutorial, AI ----------

    [TestMethod]
    public void CommandBarOpensTheNewViews()
    {
        Assert.AreEqual(new DisasmCommand(CommandAction.Graph, ""), DisasmCommand.Parse("graph"));
        Assert.AreEqual(new DisasmCommand(CommandAction.Graph, "AddNumbers"), DisasmCommand.Parse("gr AddNumbers"));
        Assert.AreEqual(CommandAction.Overview, DisasmCommand.Parse("overview").Action);
        Assert.AreEqual(CommandAction.Report, DisasmCommand.Parse("report").Action);
        StringAssert.Contains(DisasmCommand.HelpText, "graph [address|name]");
    }

    [TestMethod]
    public void TutorialCoversGraphAndOverviewAndHelpExists()
    {
        var steps = InstructionGuide.Tutorial;
        Assert.AreEqual(10, steps.Count);
        CollectionAssert.AreEqual(new[] { "Graph", "FileOverview", "AI" }, steps.Skip(7).Select(s => s.Focus).ToArray());
        Assert.IsTrue(steps.Select(s => s.Title).Select((title, index) => title.StartsWith($"{index + 1} · ")).All(ok => ok), "Steps are numbered in order.");
        foreach (var topic in new[] { "Graph", "FileOverview", "Security", "Hashes", "Entropy", "ImportHints", "Report" })
            Assert.AreNotEqual("Disassembly", InstructionGuide.Help(topic).Title, $"{topic} needs its own help text.");
    }

    [TestMethod]
    public void FileQuestionIncludesTheOverviewWhenGiven()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        var plain = DisassemblyAdvice.Prompt(analysis, DemoProgram.Start, DisassemblyQuestion.File);
        var rich = DisassemblyAdvice.Prompt(analysis, DemoProgram.Start, DisassemblyQuestion.File, overview: PeOverview.Build(analysis.Image));
        Assert.IsFalse(plain.Contains("Header overview:"));
        StringAssert.Contains(rich, "Header overview:");
        StringAssert.Contains(rich, "- ASLR and DEP are off.");
        StringAssert.Contains(rich, ".text R-X");
    }

    // ---------- Disassembly: report ----------

    [TestMethod]
    public void ReportCoversTheFileAndEscapesUserText()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        analysis.Rename(DemoProgram.CheckValue, "IsHundred");
        analysis.SetComment(DemoProgram.Start, "a | pipe and <script>");
        analysis.FreeNotes = "Line one\n<b>bold?</b>";
        var overview = PeOverview.Build(analysis.Image);
        var when = new DateTime(2026, 12, 12, 9, 30, 0, DateTimeKind.Utc);

        var markdown = AnalysisReport.Create(analysis, overview, ReportFormat.Markdown, when);
        StringAssert.StartsWith(markdown, "# demo.exe (built-in): static analysis report");
        StringAssert.Contains(markdown, "Generated 2026-12-12 09:30 UTC");
        foreach (var heading in new[] { "## Summary", "## File facts", "## Fingerprints", "## Security features", "## Sections",
                     "## Imports (1 from 1 libraries)", "## Exports (1)", "## Functions", "## Your notes" })
            StringAssert.Contains(markdown, heading);
        StringAssert.Contains(markdown, $"`{overview.Hashes.Sha256}`");
        StringAssert.Contains(markdown, "| kernel32.dll | 1 | ExitProcess |");
        StringAssert.Contains(markdown, "a \\| pipe and <script>");
        StringAssert.Contains(markdown, "| IsHundred |");

        var html = AnalysisReport.Create(analysis, overview, ReportFormat.Html, when);
        StringAssert.StartsWith(html, "<!DOCTYPE html>");
        StringAssert.Contains(html, "a | pipe and &lt;script&gt;");
        StringAssert.Contains(html, "&lt;b&gt;bold?&lt;/b&gt;");
        Assert.IsFalse(html.Contains("<script>"), "User text must never become markup.");
        StringAssert.Contains(html, "<h2>Fingerprints</h2>");
    }
}
