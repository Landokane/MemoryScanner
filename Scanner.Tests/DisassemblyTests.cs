using MemoryScanner.Core.Disassembly;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MemoryScanner.Tests;

[TestClass]
public sealed class DisassemblyTests
{
    [TestMethod]
    public void DemoProgramHeadersImportsAndExportsParse()
    {
        var image = DemoProgram.Open();
        Assert.IsTrue(image.Is64Bit);
        Assert.AreEqual(DemoProgram.ImageBase, image.ImageBase);
        Assert.AreEqual(DemoProgram.Start, image.EntryPoint);
        CollectionAssert.AreEqual(new[] { ".text", ".rdata" }, image.Sections.Select(s => s.Name).ToArray());
        Assert.AreEqual("R-X", image.Sections[0].Permissions);
        Assert.AreEqual("kernel32.dll!ExitProcess", image.Imports.Single().Display);
        Assert.AreEqual(DemoProgram.ExitProcessSlot, image.Imports.Single().SlotAddress);
        Assert.AreEqual(("AddNumbers", DemoProgram.AddNumbers), (image.Exports.Single().Name, image.Exports.Single().Address));
        Assert.AreEqual(0x200, image.FileOffset(DemoProgram.Start));
    }

    [TestMethod]
    public void AnalysisFindsFunctionsXrefsAndStrings()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        var functions = analysis.FunctionRows();
        CollectionAssert.AreEqual(new[] { DemoProgram.Start, DemoProgram.AddNumbers, DemoProgram.CheckValue }, functions.Select(f => f.Address).ToArray());
        Assert.AreEqual("start", functions[0].Name);
        Assert.AreEqual("AddNumbers", functions[1].Name);
        Assert.AreEqual("sub_140001040", functions[2].Name);
        Assert.AreEqual(1, functions[2].CalledBy);

        var callers = analysis.XrefsTo(DemoProgram.CheckValue);
        Assert.AreEqual(XrefKind.Call, callers.Single().Kind);
        Assert.AreEqual("start+0x9", callers.Single().FromName);

        Assert.AreEqual(XrefKind.Jump, analysis.XrefsTo(DemoProgram.CheckValueZero).Single().Kind);
        Assert.AreEqual(XrefKind.Call, analysis.XrefsTo(DemoProgram.ExitProcessSlot).Single().Kind);

        var message = analysis.StringRows("hello").Single();
        Assert.AreEqual((DemoProgram.Message, DemoProgram.MessageText, 1), (message.Address, message.Text, message.References));
    }

    [TestMethod]
    public void ListingShowsNamedOperandsLabelsAndComments()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        var rows = analysis.Listing(DemoProgram.Start, 40);
        Assert.AreEqual(RowKind.Separator, rows[0].Kind);
        Assert.AreEqual("start proc", rows[1].Text);
        var texts = rows.Where(r => r.Kind == RowKind.Instruction).Select(r => r.Text).ToArray();
        CollectionAssert.Contains(texts, "call    AddNumbers");
        CollectionAssert.Contains(texts, "call    sub_140001040");
        Assert.IsTrue(texts.Any(t => t.StartsWith("lea     rcx, [str_140002000]")), string.Join("\n", texts));
        var exit = rows.Single(r => r.Text.Contains("ExitProcess"));
        Assert.AreEqual("call    qword ptr [kernel32.dll!ExitProcess]", exit.Text);
        Assert.AreEqual("\"" + DemoProgram.MessageText + "\"", rows.Single(r => r.Mnemonic == "lea").Comment);
        var jne = analysis.Listing(DemoProgram.CheckValue, 20).Single(r => r.Mnemonic == "jne");
        Assert.AreEqual(DemoProgram.CheckValueZero, jne.Target);
        Assert.IsTrue(analysis.Listing(DemoProgram.CheckValue, 20).Any(r => r.Text == "loc_14000104B:"));
        StringAssert.Contains(InstructionGuide.Explain(jne), "not equal");
    }

    [TestMethod]
    public void DataListingShowsStringsAndImportSlots()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        var rows = analysis.Listing(DemoProgram.Message, 80);
        StringAssert.StartsWith(rows[0].Text, "str_140002000 db \"Hello from the demo program\"");
        Assert.IsTrue(rows.Any(r => r.Address == DemoProgram.ExitProcessSlot && r.Text.Contains("kernel32.dll!ExitProcess")));
    }

    [TestMethod]
    public void ResolveAcceptsAddressesOffsetsAndNames()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        Assert.AreEqual(DemoProgram.CheckValue, analysis.Resolve("0x140001040"));
        Assert.AreEqual(DemoProgram.CheckValue, analysis.Resolve("0x1040"));
        Assert.AreEqual(DemoProgram.AddNumbers, analysis.Resolve("addnumbers"));
        Assert.AreEqual(DemoProgram.ExitProcessSlot, analysis.Resolve("ExitProcess"));
        Assert.ThrowsExactly<ArgumentException>(() => analysis.Resolve("0x900000000"));
        Assert.ThrowsExactly<ArgumentException>(() => analysis.Resolve("nothing_here"));
    }

    [TestMethod]
    public void RenamesAndCommentsRoundTripOnlyForTheSameFile()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        analysis.Rename(DemoProgram.CheckValue, "IsHundred");
        analysis.SetComment(DemoProgram.Start, "entry point");
        Assert.IsTrue(analysis.Listing(DemoProgram.Start, 40).Any(r => r.Text == "call    IsHundred"));
        Assert.ThrowsExactly<ArgumentException>(() => analysis.Rename(DemoProgram.Start, "has space"));
        Assert.ThrowsExactly<ArgumentException>(() => analysis.Rename(DemoProgram.Start, "AddNumbers"));
        var json = analysis.SaveNotes();

        var reopened = CodeAnalysis.Analyze(DemoProgram.Open());
        Assert.AreEqual(2, reopened.LoadNotes(json));
        Assert.AreEqual("IsHundred", reopened.NameOf(DemoProgram.CheckValue));
        Assert.AreEqual("entry point", reopened.Comments[DemoProgram.Start]);

        var changed = DemoProgram.Build();
        changed[^1] ^= 0xFF;
        var other = CodeAnalysis.Analyze(PeImage.Parse("changed.exe", changed));
        Assert.ThrowsExactly<ArgumentException>(() => other.LoadNotes(json));
    }

    [TestMethod]
    public void RejectsFilesThatAreNotX86OrX64Programs()
    {
        Assert.ThrowsExactly<ArgumentException>(() => PeImage.Parse("text", new byte[200]));
        var arm = DemoProgram.Build();
        arm[0x44] = 0x64; arm[0x45] = 0xAA;
        Assert.ThrowsExactly<ArgumentException>(() => PeImage.Parse("arm", arm));
        var truncated = DemoProgram.Build()[..0x150];
        Assert.ThrowsExactly<ArgumentException>(() => PeImage.Parse("cut", truncated));
    }

    [TestMethod]
    public void AiPromptsCarryTheFunctionContext()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        var function = DisassemblyAdvice.Prompt(analysis, DemoProgram.Start + 9, DisassemblyQuestion.Function);
        StringAssert.Contains(function, "Function start at 0x140001000", function);
        StringAssert.Contains(function, "call    AddNumbers");
        StringAssert.Contains(function, "Strings used: \"Hello from the demo program\"");
        StringAssert.Contains(function, "Imports called: kernel32.dll!ExitProcess");
        Assert.IsFalse(function.Contains("cmp     ecx"), "The prompt must stop at the end of the function.");

        var name = DisassemblyAdvice.Prompt(analysis, DemoProgram.CheckValue, DisassemblyQuestion.Name);
        StringAssert.Contains(name, "NAME: SuggestedName");
        StringAssert.Contains(name, "Called from: start+0x9");

        var instruction = DisassemblyAdvice.Prompt(analysis, DemoProgram.CheckValue + 3, DisassemblyQuestion.Instruction);
        StringAssert.Contains(instruction, ">> 0x140001043  jne     short loc_14000104B");

        StringAssert.Contains(DisassemblyAdvice.Prompt(analysis, 0, DisassemblyQuestion.File), "Imports from kernel32.dll: ExitProcess");
        Assert.ThrowsExactly<ArgumentException>(() => DisassemblyAdvice.Prompt(analysis, DemoProgram.Start, DisassemblyQuestion.Custom, " "));
        StringAssert.Contains(DisassemblyAdvice.Prompt(analysis, DemoProgram.Start, DisassemblyQuestion.Custom, "Why sub rsp?"), "Question: Why sub rsp?");
    }

    [TestMethod]
    public void AiRepliesYieldNamesAndComments()
    {
        Assert.AreEqual("IsHundred", DisassemblyAdvice.SuggestedName("NAME: IsHundred\nIt compares the argument with 100."));
        Assert.AreEqual("IsHundred", DisassemblyAdvice.SuggestedName("**NAME:** `IsHundred`\nBecause…"));
        Assert.IsNull(DisassemblyAdvice.SuggestedName("I think it checks a value."));
        Assert.IsNull(DisassemblyAdvice.SuggestedName("NAME: 9lives"));
        Assert.AreEqual("AI: Returns 1 when the argument is 100.",
            DisassemblyAdvice.CommentFrom("NAME: IsHundred\n\n**Returns 1 when the argument is 100.**\nOtherwise 0."));
        Assert.IsTrue(DisassemblyAdvice.CommentFrom(new string('x', 900)).Length <= CodeAnalysis.MaxCommentLength);
    }

    [TestMethod]
    public async Task CloudAskSendsTheDisassemblyPromptWithTheGivenInstructions()
    {
        string? sent = null;
        using var handler = new StubHttp(async request =>
        {
            sent = await request.Content!.ReadAsStringAsync();
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new System.Net.Http.StringContent("""{"content":[{"type":"text","text":"NAME: IsHundred"}]}""") };
        });
        using var client = new System.Net.Http.HttpClient(handler);
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        var prompt = DisassemblyAdvice.Prompt(analysis, DemoProgram.CheckValue, DisassemblyQuestion.Name);
        var answer = await new MemoryScanner.Core.CloudScanModel(client).AskAsync(MemoryScanner.Core.CloudProvider.Anthropic, "test-key",
            new("claude-test", "claude-test"), DisassemblyAdvice.Instructions, prompt, DisassemblyAdvice.MaxTokens(DisassemblyQuestion.Name));
        Assert.AreEqual("IsHundred", DisassemblyAdvice.SuggestedName(answer));
        StringAssert.Contains(sent!, "reverse-engineering tutor");
        StringAssert.Contains(sent, "cmp     ecx, 64h");
        StringAssert.Contains(sent, "\"max_tokens\":300");
        Assert.IsFalse(sent.Contains("test-key"));
    }

    private sealed class StubHttp(Func<System.Net.Http.HttpRequestMessage, Task<System.Net.Http.HttpResponseMessage>> reply) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) => reply(request);
    }

    [TestMethod]
    public void ByteSearchFindsPatternsTextAndIntegers()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());

        // sub rsp, 28h at the entry point: 48 83 EC 28
        var pattern = ByteSearch.Find(analysis, "48 83 EC 28", SearchKind.Bytes);
        Assert.AreEqual(DemoProgram.Start, pattern[0].Address);

        // A wildcard matches the two call instructions E8 ?? 00 00 00.
        var calls = ByteSearch.Find(analysis, "E8 ?? 00 00 00", SearchKind.Bytes);
        Assert.IsTrue(calls.Count >= 2, $"expected at least two calls, got {calls.Count}");

        var text = ByteSearch.Find(analysis, "Hello from", SearchKind.Ascii).Single();
        Assert.AreEqual(DemoProgram.Message, text.Address);
        StringAssert.Contains(text.Where, ".rdata");

        // cmp ecx, 64h compares with the integer 100.
        var number = ByteSearch.Find(analysis, "100", SearchKind.Integer);
        Assert.IsTrue(number.Any(hit => hit.Address == DemoProgram.CheckValue + 2));

        Assert.ThrowsExactly<ArgumentException>(() => ByteSearch.Find(analysis, "4G", SearchKind.Bytes));
        Assert.ThrowsExactly<ArgumentException>(() => ByteSearch.Find(analysis, "??", SearchKind.Bytes));
    }

    [TestMethod]
    public void CommandParserReadsEachVerb()
    {
        Assert.AreEqual(new DisasmCommand(CommandAction.Goto, "start"), DisasmCommand.Parse("g start"));
        Assert.AreEqual(new DisasmCommand(CommandAction.Goto, "0x1040"), DisasmCommand.Parse("0x1040"));
        Assert.AreEqual(new DisasmCommand(CommandAction.FindText, "Hello"), DisasmCommand.Parse("find \"Hello\""));
        Assert.AreEqual(new DisasmCommand(CommandAction.FindText, "Wide", "utf16"), DisasmCommand.Parse("findu \"Wide\""));
        Assert.AreEqual(new DisasmCommand(CommandAction.FindBytes, "48 8B ?? ??"), DisasmCommand.Parse("find 48 8B ?? ??"));
        Assert.AreEqual(new DisasmCommand(CommandAction.FindInteger, "100"), DisasmCommand.Parse("findint 100"));
        Assert.AreEqual(new DisasmCommand(CommandAction.Xref, "0x1040"), DisasmCommand.Parse("x 0x1040"));
        Assert.AreEqual(new DisasmCommand(CommandAction.Rename, "0x1040", "IsHundred"), DisasmCommand.Parse("rename 0x1040 IsHundred"));
        Assert.AreEqual(new DisasmCommand(CommandAction.Comment, "0x1040", "checks 100"), DisasmCommand.Parse("; 0x1040 checks 100"));
        Assert.AreEqual(CommandAction.ListSymbols, DisasmCommand.Parse("names cmp").Action);
        Assert.AreEqual(new DisasmCommand(CommandAction.Ai, "what does this do"), DisasmCommand.Parse("ai what does this do"));
        Assert.AreEqual(CommandAction.Help, DisasmCommand.Parse("help").Action);
        Assert.ThrowsExactly<ArgumentException>(() => DisasmCommand.Parse("rename 0x1040"));
        Assert.ThrowsExactly<ArgumentException>(() => DisasmCommand.Parse(""));
    }

    [TestMethod]
    public void SymbolsCompletionAndHexDumpReflectTheImage()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        analysis.Rename(DemoProgram.CheckValue, "IsHundred");

        var symbols = analysis.Symbols();
        Assert.IsTrue(symbols.Any(s => s is { Name: "IsHundred", Kind: "Your name" }));
        Assert.IsTrue(symbols.Any(s => s is { Name: "AddNumbers", Kind: "Function" }));
        Assert.IsTrue(symbols.Any(s => s.Name == "kernel32.dll!ExitProcess" && s.Kind == "Import"));
        Assert.AreEqual("IsHundred", analysis.Symbols("hundred").Single().Name);

        CollectionAssert.Contains(analysis.CompleteName("Add").ToArray(), "AddNumbers");
        Assert.AreEqual(0, analysis.CompleteName("zzz").Count);

        var dump = analysis.HexDump(DemoProgram.Start, 2);
        Assert.AreEqual("0x140001000", dump[0].Offset);
        StringAssert.StartsWith(dump[0].Hex, "48 83 EC 28");
    }

    [TestMethod]
    public void FreeNotesSurviveSaveAndLoadAndV1StillLoads()
    {
        var analysis = CodeAnalysis.Analyze(DemoProgram.Open());
        analysis.Rename(DemoProgram.Start, "Entry");
        analysis.FreeNotes = "This is the demo program. start calls two helpers.";
        var json = analysis.SaveNotes();
        StringAssert.Contains(json, "\"Version\": 3");

        var reopened = CodeAnalysis.Analyze(DemoProgram.Open());
        reopened.LoadNotes(json);
        Assert.AreEqual("This is the demo program. start calls two helpers.", reopened.FreeNotes);
        Assert.AreEqual("Entry", reopened.NameOf(DemoProgram.Start));

        // A version 1 file (no notes field) must still load.
        var legacy = """{"version":1,"sha256":"%SHA%","names":[{"address":"0x140001000","text":"OldName"}],"comments":[]}"""
            .Replace("%SHA%", DemoProgram.Open().Fingerprint);
        var third = CodeAnalysis.Analyze(DemoProgram.Open());
        Assert.AreEqual(1, third.LoadNotes(legacy));
        Assert.AreEqual("OldName", third.NameOf(DemoProgram.Start));
        Assert.AreEqual("", third.FreeNotes);
    }

    [TestMethod]
    public void RealSystemDllAnalyzesWithoutErrors()
    {
        var path = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        if (!File.Exists(path)) Assert.Inconclusive("kernel32.dll is not available on this machine.");
        var image = PeImage.Parse("kernel32.dll", File.ReadAllBytes(path));
        var analysis = CodeAnalysis.Analyze(image);
        Assert.IsTrue(image.Exports.Count > 500);
        Assert.IsTrue(analysis.FunctionCount > 500);
        Assert.IsTrue(analysis.Listing(image.Exports.First(e => e.Forwarder is null).Address, 50).Count > 0);
    }
}
