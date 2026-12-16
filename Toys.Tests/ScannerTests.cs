using System.Buffers.Binary;
using System.Net;
using Toys.Core;
using Toys.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScanType = Toys.Core.ValueType;

namespace Toys.Tests;

[TestClass]
public sealed class ScannerTests
{
    [TestMethod]
    public async Task DemoNarrowsToExpectedOffset()
    {
        var session = new ScanSession();
        var options = new ScanOptions(ScanType.Int32);
        Assert.AreEqual(3, session.First(await new DemoSource(false).ReadAsync(), options, CompareMode.Exact, "100").Count);
        var result = session.Next(await new DemoSource(true).ReadAsync(), options, CompareMode.Decreased);
        Assert.AreEqual(1, result.Count);
        Assert.AreEqual(new ScanMatch("0x40", "0x140001040", "0x1040", "75", "100"), result.Matches.Single());
        StringAssert.Contains(ScanCsv.Format(result), "0x40,0x140001040,0x1040,75,100");
    }

    [TestMethod]
    public void UnalignedBigEndianUInt64PreservesFullPrecision()
    {
        var session = new ScanSession();
        var bytes = new byte[17];
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(3), ulong.MaxValue);
        var result = session.First(new("test", bytes, 0x1000, 0x2000), new(ScanType.UInt64, false, false),
            CompareMode.Exact, "18446744073709551615");
        Assert.AreEqual(new ScanMatch("0x3", "0x1003", "-0xFFD", "18446744073709551615", ""), result.Matches.Single());
    }

    [TestMethod]
    public void SignedValuesAndFloat32CompareCorrectly()
    {
        var session = new ScanSession();
        var signed = new Snapshot("signed", new byte[] { 0, 128 });
        var int16 = new ScanOptions(ScanType.Int16);
        Assert.AreEqual("-32768", session.First(signed, int16, CompareMode.Exact, "-0x8000").Matches.Single().Current);
        var raised = new Snapshot("raised", new byte[] { 255, 255 });
        Assert.AreEqual("-1", session.Next(raised, int16, CompareMode.Increased).Matches.Single().Current);

        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, BitConverter.SingleToInt32Bits(0.1f));
        Assert.AreEqual(1, session.First(new("decimal", bytes), new(ScanType.Float32), CompareMode.Exact, "0.1").Count);
    }

    [TestMethod]
    public void InitialDisplayLimitDoesNotDiscardCandidates()
    {
        var session = new ScanSession();
        var initial = new Snapshot("initial", new byte[1024]);
        var updated = new byte[1024];
        updated[^1] = 1;
        var options = new ScanOptions(ScanType.UInt8);
        var first = session.First(initial, options, CompareMode.Unknown);
        Assert.AreEqual(1024, first.Count);
        Assert.HasCount(500, first.Matches);
        Assert.AreEqual("0x3FF", session.Next(new("updated", updated), options, CompareMode.Changed).Matches.Single().FileOffset);
    }

    [TestMethod]
    public void InvalidOrCanceledScanPreservesLastSuccessfulBaseline()
    {
        var session = new ScanSession();
        var options = new ScanOptions(ScanType.UInt8);
        session.First(new("initial", new byte[] { 10 }), options, CompareMode.Unknown);
        Assert.ThrowsExactly<ArgumentException>(() => session.Next(new("bad size", new byte[2]), options, CompareMode.Changed));
        Assert.ThrowsExactly<OperationCanceledException>(() => session.Next(new("canceled", new byte[] { 8 }), options,
            CompareMode.Changed, cancellation: new CancellationToken(true)));
        var result = session.Next(new("updated", new byte[] { 7 }), options, CompareMode.Decreased);
        Assert.AreEqual("10", result.Matches.Single().Previous);
    }

    [TestMethod]
    public async Task SnapshotSourceReadsOptionalAddressMetadata()
    {
        var directory = Directory.CreateTempSubdirectory("toys-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "data.bin");
            await File.WriteAllBytesAsync(path, new byte[] { 42 });
            await File.WriteAllTextAsync(path + ".json", """{"start":"0x140001000","moduleBase":"0x140000000"}""");
            var snapshot = await new RawFileSource(path).ReadAsync();
            Assert.AreEqual(0x140001000UL, snapshot.Start);
            Assert.AreEqual(0x140000000UL, snapshot.ModuleBase);
            Assert.AreEqual((byte)42, snapshot.Bytes.Span[0]);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public void PagingAndUndoKeepUnshownCandidates()
    {
        var session = new ScanSession();
        var options = new ScanOptions(ScanType.UInt8);
        var first = session.First(new("first", new byte[1001]), options, CompareMode.Unknown);
        Assert.AreEqual(3, first.PageCount);
        Assert.AreEqual("0x3E8", first.ReadPage(2).Single().FileOffset);
        Assert.AreEqual(16, first.Statistics.OccupiedBands);
        var changed = new byte[1001];
        changed[^1] = 7;
        var second = new Snapshot("second", changed);
        Assert.AreEqual(0, session.Next(second, options, CompareMode.Decreased).Count);
        Assert.AreSame(first, session.Undo());
        Assert.IsFalse(session.CanUndo);
        var retry = session.Next(second, options, CompareMode.Increased);
        Assert.AreEqual(1001, retry.Statistics.Examined);
        Assert.AreEqual("7", retry.Matches.Single().Current);
    }

    [TestMethod]
    public async Task LocalModelReceivesOnlyStatistics()
    {
        var snapshot = new Snapshot("private.bin", new byte[] { 13 }, 0x12345678);
        var result = new ScanSession().First(snapshot, new(ScanType.UInt8), CompareMode.Exact, "13");
        using var handler = new ModelHandler();
        using var client = new HttpClient(handler);
        var answer = await new LocalScanModel(client).ExplainAsync(result, "gemma3:1b");
        Assert.AreEqual("One candidate remains.", answer);
        Assert.AreEqual(2, handler.RequestCount);
        StringAssert.Contains(handler.RequestBody!, "Matched: 1");
        Assert.IsFalse(handler.RequestBody!.Contains("private.bin") || handler.RequestBody.Contains("12345678"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => new LocalScanModel(client).ExplainAsync(result, "gemma3:cloud"));
        Assert.AreEqual(2, handler.RequestCount);
    }

    [TestMethod]
    public async Task ScriptCsvIncludesEveryPage()
    {
        var result = new ScanSession().First(new("many", new byte[1001]), new(ScanType.UInt8), CompareMode.Unknown);
        using var writer = new StringWriter();
        await ScanCsv.WriteAllAsync(result, writer);
        var lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.HasCount(1002, lines);
        Assert.AreEqual("0x3E8,0x3E8,,0,", lines[^1]);
    }

    [TestMethod]
    public async Task AddonManifestSelectsOnlyASiblingScript()
    {
        var directory = Directory.CreateTempSubdirectory("toys-manifest-");
        try
        {
            var script = Path.Combine(directory.FullName, "example.lua");
            var manifest = Path.Combine(directory.FullName, "example.scanner-addon.json");
            await File.WriteAllTextAsync(script, "print('hello')");
            await File.WriteAllTextAsync(manifest, """{"version":1,"name":"Example","script":"example.lua"}""");
            var addon = await ScanAddon.OpenManifestAsync(manifest);
            Assert.AreEqual("Example", addon.Name);
            Assert.AreEqual(script, addon.ScriptPath);
            await File.WriteAllTextAsync(manifest, """{"version":1,"name":"Outside","script":"../example.lua"}""");
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => ScanAddon.OpenManifestAsync(manifest));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task GuidedDemoFindsValueAcrossThreeCaptures()
    {
        GuidedStep[] plan = [
            new(new GuidedDemoSource(1), "100"),
            new(new GuidedDemoSource(2), "Decreased"),
            new(new GuidedDemoSource(3), "62")
        ];
        var result = await GuidedScan.RunAsync(plan, new(ScanType.Int32));
        CollectionAssert.AreEqual(new[] { 3, 2, 1 }, result.Steps.Select(step => step.Remaining).ToArray());
        Assert.AreEqual(new ScanMatch("0x40", "0x140001040", "0x1040", "62", "75"), result.Result.Matches.Single());
        Assert.AreEqual(2, result.Session.Undo().Count);
        StringAssert.Contains(ScanAdvice.ModelPrompt(result.Result, [3, 2, 1]), "3, 2, 1");
    }

    [TestMethod]
    public async Task GuidedRunRejectsUnknownAfterTheFirstCapture()
    {
        GuidedStep[] plan = [
            new(new GuidedDemoSource(1), "Unknown"),
            new(new GuidedDemoSource(2), "Unknown")
        ];
        var error = await Assert.ThrowsExactlyAsync<ArgumentException>(() => GuidedScan.RunAsync(plan, new(ScanType.Int32)));
        StringAssert.Contains(error.Message, "Capture 2");
    }

    [TestMethod]
    public async Task LocalModelsAreSortedBySizeAndFilterRemoteEntries()
    {
        using var handler = new StubHttp((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"models":[{"name":"gemma3:4b","size":4000},{"name":"owner/gemma3:1b","size":1000},
                {"name":"bad:cloud","size":1000},{"name":"remote-alias","size":1000,"remote_host":"https://ollama.com"},
                {"name":"missing","size":0}]}
                """)
        });
        using var client = new HttpClient(handler);
        var choices = await new LocalScanModel(client).ListAsync();
        CollectionAssert.AreEqual(new[] { "owner/gemma3:1b", "gemma3:4b" }, choices.Select(model => model.Id).ToArray());
    }

    [TestMethod]
    public void InspectorBrowsesExactPositionsAndPartialRows()
    {
        var bytes = new byte[258];
        bytes[256] = 0x41;
        bytes[257] = 0x09;
        var inspector = new SnapshotInspector(new("test", bytes, 0x1000));
        Assert.AreEqual(257, inspector.Resolve("0x1101", true));
        Assert.AreEqual(new ByteRow("0x100", "0x1100", "41 09", "A.", 0), inspector.ReadPage(257).Single());
        Assert.AreEqual("2369", inspector.ReadValues(256, true).Single(value => value.Type == "UInt16").Current);
        Assert.AreEqual("16649", inspector.ReadValues(256, false).Single(value => value.Type == "UInt16").Current);
        Assert.ThrowsExactly<ArgumentException>(() => inspector.Resolve("0xFFF", true));
        Assert.ThrowsExactly<ArgumentException>(() => inspector.ReadPage(258));
    }

    [TestMethod]
    public void InspectorComparesAndValidatesSnapshotBookmarks()
    {
        var session = new ScanSession();
        var options = new ScanOptions(ScanType.UInt8);
        session.First(new("first", new byte[] { 10, 20 }), options, CompareMode.Unknown);
        var inspector = session.Next(new("second", new byte[] { 10, 25 }), options, CompareMode.Changed).Inspect();
        Assert.AreEqual(1, inspector.ReadPage(1).Single().Changed);
        Assert.AreEqual("20", inspector.ReadValues(1, true).Single(value => value.Type == "UInt8").Previous);
        SnapshotBookmark[] notes = [new(1, "Changed", "Check another capture")];
        var json = inspector.SaveBookmarks(notes);
        Assert.AreEqual(notes[0], inspector.ReadBookmarks(json).Single());
        var wrong = new SnapshotInspector(new("other", new byte[] { 10, 20 }));
        Assert.ThrowsExactly<ArgumentException>(() => wrong.ReadBookmarks(json));
    }

    [TestMethod]
    public void ControlLessonWorksWithoutResultData()
    {
        var result = new ScanSession().First(new("private.bin", new byte[] { 13, 42 }), new(ScanType.UInt8), CompareMode.Unknown);
        var prompt = ScanAdvice.ModelPrompt(result, [100, 4, 2], CoachingFocus.Control, CoachingTopic.Alignment);
        StringAssert.Contains(prompt, "Alignment");
        Assert.IsFalse(prompt.Contains("Matched:") || prompt.Contains("private.bin") || prompt.Contains("100, 4, 2"));
        StringAssert.Contains(ScanAdvice.Brief(null, focus: CoachingFocus.Control, topic: CoachingTopic.ByteOrder), "Byte order");
    }

    [TestMethod]
    [DataRow(CloudProvider.OpenAI, "api.openai.com", "gpt-5", "/v1/responses")]
    [DataRow(CloudProvider.Anthropic, "api.anthropic.com", "claude-sonnet", "/v1/messages")]
    public async Task CloudProvidersListModelsAndSendOnlyScanStatistics(CloudProvider provider, string host, string model, string endpoint)
    {
        var expectedKey = "test-session-key";
        using var handler = new StubHttp((request, body) =>
        {
            Assert.AreEqual(host, request.RequestUri?.Host);
            if (provider == CloudProvider.OpenAI) Assert.AreEqual(expectedKey, request.Headers.Authorization?.Parameter);
            else Assert.AreEqual(expectedKey, request.Headers.GetValues("x-api-key").Single());
            string reply;
            if (request.Method == HttpMethod.Get)
            {
                Assert.AreEqual("/v1/models", request.RequestUri?.AbsolutePath);
                Assert.IsNull(body);
                reply = "{\"data\":[{\"id\":\"" + model + "\"},{\"id\":\"text-embedding-test\"}]}";
            }
            else
            {
                Assert.AreEqual(endpoint, request.RequestUri?.AbsolutePath);
                StringAssert.Contains(body!, "Matched: 1");
                StringAssert.Contains(body, "3, 2, 1");
                Assert.IsFalse(body.Contains("private-capture.bin") || body.Contains("FEDCBA98") || body.Contains(expectedKey));
                if (provider == CloudProvider.OpenAI) StringAssert.Contains(body, "\"store\":false");
                reply = provider == CloudProvider.OpenAI
                    ? """{"output":[{"content":[{"type":"output_text","text":"One candidate."}]}]}"""
                    : """{"content":[{"type":"text","text":"One candidate."}]}""";
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) };
        });
        using var client = new HttpClient(handler);
        var clientModel = new CloudScanModel(client);
        var choice = (await clientModel.ListAsync(provider, expectedKey)).Single();
        var result = new ScanSession().First(new("private-capture.bin", new byte[] { 13 }, 0xFEDCBA98),
            new(ScanType.UInt8), CompareMode.Exact, "13");
        Assert.AreEqual("One candidate.", await clientModel.ExplainAsync(provider, expectedKey, choice, result, guidedCounts: [3, 2, 1]));
    }

    [TestMethod]
    public async Task OpenRouterListsModelsAndSendsOnlyScanStatistics()
    {
        const string modelId = "cognitivecomputations/dolphin-mistral-24b-venice-edition";
        const string expectedKey = "openrouter-session-key";
        var requests = 0;
        using var handler = new StubHttp((request, body) =>
        {
            requests++;
            Assert.AreEqual("openrouter.ai", request.RequestUri?.Host);
            Assert.AreEqual(expectedKey, request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Get)
            {
                Assert.AreEqual("/api/v1/models", request.RequestUri?.AbsolutePath);
                Assert.IsNull(body);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"data\":[{\"id\":\"" + modelId + "\",\"name\":\"Uncensored\"},{\"id\":\"vendor/embed-small\",\"name\":\"Embedding\"}]}")
                };
            }

            Assert.AreEqual("/api/v1/chat/completions", request.RequestUri?.AbsolutePath);
            Assert.IsNotNull(body);
            StringAssert.Contains(body, modelId);
            StringAssert.Contains(body, "\"role\":\"system\"");
            StringAssert.Contains(body, "\"role\":\"user\"");
            StringAssert.Contains(body, "Matched: 1");
            StringAssert.Contains(body, "3, 2, 1");
            Assert.IsFalse(body.Contains("private-capture.bin") || body.Contains("FEDCBA98") ||
                body.Contains(expectedKey) || body.Contains("\"13\""));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"One candidate."}}]}""")
            };
        });
        using var client = new HttpClient(handler);
        var cloud = new CloudScanModel(client);
        var models = await cloud.ListAsync(CloudProvider.OpenRouter, expectedKey);
        var choice = models.Single();
        Assert.AreEqual(modelId, choice.Id);
        StringAssert.Contains(choice.Label, "Uncensored");

        var result = new ScanSession().First(new("private-capture.bin", new byte[] { 13 }, 0xFEDCBA98),
            new(ScanType.UInt8), CompareMode.Exact, "13");
        Assert.AreEqual("One candidate.", await cloud.ExplainAsync(CloudProvider.OpenRouter, expectedKey, choice,
            result, guidedCounts: [3, 2, 1]));
        Assert.AreEqual(2, requests);
    }

    private sealed class StubHttp(Func<HttpRequestMessage, string?, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reply(request, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
    }

    private sealed class ModelHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Assert.AreEqual("127.0.0.1", request.RequestUri?.Host);
            var payload = request.RequestUri?.AbsolutePath switch
            {
                "/api/tags" => """{"models":[{"name":"gemma3:1b","size":1000}]}""",
                "/api/generate" => """{"response":"One candidate remains."}""",
                _ => throw new InvalidOperationException("Unexpected model endpoint.")
            };
            if (request.Content is not null) RequestBody = await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) };
        }
    }
}
