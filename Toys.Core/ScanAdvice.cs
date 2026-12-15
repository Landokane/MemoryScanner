using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Toys.Core;

public enum CoachingFocus { Results, NextFilter, Control, Troubleshoot, Question }
public enum CoachingTopic { Workflow, Snapshot, StartAddress, ModuleBase, ValueType, Comparison, ByteOrder, Alignment, Results, Inspector, Assistant }

public static class ScanAdvice
{
    internal const string Instructions = "Explain scan statistics to a beginner using three short sentences in plain text. " +
        "The app scans saved raw binary snapshots and the memory of a running process the user attached to. " +
        "Give one manual next step for the same snapshot layout. " +
        "Do not invent offsets, captured values, processes, or actions taken.";

    /// <summary>Instructions for a question the user typed. The answer can be longer, but stays on this app.</summary>
    internal const string QuestionInstructions = "You are the built-in coach of a beginner-friendly app that scans saved raw binary snapshot files " +
        "and the memory of a running process (First Scan, Next Scan with comparisons, value types, byte order, alignment, saved addresses, " +
        "a byte inspector, and a static disassembler). " +
        "How it works: the user clicks Open snapshot and picks a file already saved on disk (1 byte to 1 GB; bigger or empty files are refused), " +
        "or clicks Attach process and picks a running program, or clicks Load demo. The app does not create snapshot files. " +
        "First Scan is only enabled after a capture is loaded; it searches the loaded bytes for the value. To compare, the user opens a later copy " +
        "of the same file (same size and layout) and clicks Next Scan, or clicks Capture again to read the attached process again. " +
        "Answer the user's question in plain text, in at most six short sentences, " +
        "using the scan details provided when they help. If the details don't contain the answer, say what the user could check in the app. " +
        "Do not invent offsets or values. Decline help with cheating in online games, bypassing anti-cheat or DRM, or malware.";

    /// <summary>The longest question the app sends, in characters.</summary>
    public const int MaxQuestion = 1000;

    public static string InstructionsFor(CoachingFocus focus) => focus == CoachingFocus.Question ? QuestionInstructions : Instructions;

    /// <summary>Trims a typed question, or explains what's wrong with it.</summary>
    public static string CleanQuestion(string? question)
    {
        var text = string.Join(' ', (question ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) throw new ArgumentException("Type a question first.");
        if (text.Length > MaxQuestion) throw new ArgumentException($"Keep the question under {MaxQuestion:N0} characters.");
        return text;
    }

    /// <summary>
    /// Answers a typed question without a model by matching it to the built-in lessons. Returns null when nothing fits.
    /// </summary>
    public static string? AnswerOffline(string question, ScanResult? result)
    {
        var text = question.ToLowerInvariant();
        bool Has(params string[] words) => words.Any(word => text.Contains(word, StringComparison.Ordinal));
        var lessons = new List<string>();
        if (Has("type", "int32", "int16", "int8", "int64", "float", "double", "byte array", "text", "string")) lessons.Add(Lesson(CoachingTopic.ValueType));
        if (Has("endian", "byte order")) lessons.Add(Lesson(CoachingTopic.ByteOrder));
        if (Has("align", "last digit", "fast scan")) lessons.Add(Lesson(CoachingTopic.Alignment));
        if (Has("compare", "comparison", "exact", "unknown", "changed", "increase", "decrease", "bigger", "smaller", "between", "formula", "not "))
            lessons.Add(Lesson(CoachingTopic.Comparison));
        if (Has("module", "base")) lessons.Add(Lesson(CoachingTopic.ModuleBase));
        if (Has("start address", "address")) lessons.Add(Lesson(CoachingTopic.StartAddress));
        if (Has("snapshot", "capture", "dump", "file")) lessons.Add(Lesson(CoachingTopic.Snapshot));
        if (Has("inspect", "hex", "bytes")) lessons.Add(Lesson(CoachingTopic.Inspector));
        if (Has("too many", "narrow", "next", "what now", "what should")) lessons.Add(Coach(result, CoachingFocus.NextFilter, CoachingTopic.Workflow));
        if (Has("no match", "0 match", "zero", "nothing", "not found", "wrong", "doesn't work", "does not work", "empty"))
            lessons.Add(Coach(result, CoachingFocus.Troubleshoot, CoachingTopic.Workflow));
        if (Has("result", "match", "offset")) lessons.Add(result is null ? Lesson(CoachingTopic.Results) : Explain(result));
        return lessons.Count == 0 ? null : string.Join("\n\n", lessons.Distinct().Take(3));
    }

    public static string Explain(ScanResult? result)
    {
        if (result is null)
            return "Start with Load demo, then First Scan. Advance demo and choose Next Scan to see one value decrease. " +
                "For your own captures, choose Exact when you know the value, or Unknown when you only know how it changes.";

        var stats = result.Statistics;
        var overview = $"{stats.Matched:N0} of {stats.Examined:N0} examined offsets matched. " +
            $"Matches span {stats.OccupiedBands} of 16 equal sections of the snapshot.";
        var advice = stats.Matched switch
        {
            0 => "Use Undo Scan if available. Check the value type, byte order, and whether the captures share the same layout.",
            1 => "You have one candidate. Compare another capture to confirm it changes as expected.",
            > ScanResult.PageSize => "Browse additional pages, or open another capture of the same layout. Use Exact if you know the new value, or choose Increased or Decreased if you know the direction.",
            _ => "Open another capture of the same layout. Pick the comparison that describes how the value changed, then run Next Scan."
        };
        return overview + "\n\n" + advice;
    }

    public static string Coach(ScanResult? result, CoachingFocus focus, CoachingTopic topic)
    {
        return focus switch
        {
            CoachingFocus.Control => Lesson(topic),
            CoachingFocus.NextFilter when result is null => "Start with Exact if you know the value. Start with Unknown if you only know what happens to it between captures.",
            CoachingFocus.NextFilter when result.Count == 0 => "Use Undo Scan to restore candidates. Then try Changed if you know the value moved but aren’t sure in which direction.",
            CoachingFocus.NextFilter when result.Count == 1 => "Use one more capture to confirm the candidate. An exact expected value or a known direction is more informative than Changed.",
            CoachingFocus.NextFilter => "Use Exact if you know the new value. Choose Increased or Decreased if you know the direction. Choose Changed if direction is unknown.",
            CoachingFocus.Troubleshoot => "Check that both captures came from the same layout, then verify value type and byte order. Use Advanced to turn alignment off if the value could start between aligned positions. If you already started a scan, run First Scan again after changing these settings.",
            _ => Explain(result)
        };
    }

    public static string Lesson(CoachingTopic topic) => topic switch
    {
        CoachingTopic.Snapshot => "A snapshot is a block of bytes saved from one moment. Open another capture with the same size and layout to see what changed.",
        CoachingTopic.StartAddress => "The start address is the mapped location of the first byte. Add it to the file offset to get a mapped address.",
        CoachingTopic.ModuleBase => "The module base is the starting address of a module. Subtract it from a mapped address to calculate the module offset.",
        CoachingTopic.ValueType => "A value type tells the scanner how to read bytes. Int32 reads four bytes as a signed whole number. Float32 reads four bytes as a floating-point number.",
        CoachingTopic.Comparison => "Exact checks for the value you entered. Unknown starts with every valid position. After that, choose Changed, Unchanged, Increased, or Decreased to compare with the previous scan.",
        CoachingTopic.ByteOrder => "Byte order determines how bytes are combined into a number. The demo uses little endian. Your snapshot exporter should document which order it uses.",
        CoachingTopic.Alignment => "Aligned Int32 scans check offsets 0, 4, 8, and so on. Turn alignment off to check every byte as a possible starting point.",
        CoachingTopic.Results => "File offset is the distance from the first byte. Current and Previous show the value read from the latest and preceding scans. Verify a candidate by comparing another capture.",
        CoachingTopic.Inspector => "In Advanced, use Inspect bytes to see the raw hex and readable text for a capture. Select a match before opening the inspector to start at that exact byte.",
        CoachingTopic.Assistant => "Choose a coaching topic to read the built-in explanation. In Advanced, connect a model for another explanation. Copy brief lets you take the same question to a chat you already use.",
        _ => "Load a capture and run First Scan. Open another capture and run Next Scan to narrow candidates. Undo restores the previous result if available."
    };

    public static string ModelPrompt(ScanResult? result, IReadOnlyList<int>? guidedCounts = null,
        CoachingFocus focus = CoachingFocus.Results, CoachingTopic topic = CoachingTopic.Workflow, string? question = null)
    {
        var prompt = focus switch
        {
            CoachingFocus.Question => "The user's question: " + CleanQuestion(question) +
                (result is null ? " They haven't run a scan yet." : " Their current scan:"),
            CoachingFocus.Control => $"Teach this control to a first-time user: {topic}. {Lesson(topic)}",
            CoachingFocus.NextFilter => "Suggest one next filter the user can choose manually. Give conditions if the scan statistics cannot distinguish a direction.",
            CoachingFocus.Troubleshoot => "Offer a short checklist for troubleshooting the scan settings. Do not assume the expected value.",
            _ => "Explain what the results summary means and how to confirm a candidate."
        };
        if (result is null || focus == CoachingFocus.Control) return prompt;
        if (result.Options is var options && focus == CoachingFocus.Question)
            prompt += $" Byte order: {(options.LittleEndian ? "little endian" : "big endian")}. Aligned: {(options.Aligned ? "yes" : "no")}.";
        var stats = result.Statistics;
        prompt += FormattableString.Invariant(
            $" Scan type: {result.Options.Type}. Comparison: {result.Mode}. Examined offsets: {stats.Examined}. Matched: {stats.Matched}. Occupied sections: {stats.OccupiedBands} of 16. Busiest section match count: {stats.PeakBandCount}.");
        if (guidedCounts is { Count: > 0 })
            prompt += " Candidates remaining after each capture, oldest first: " + string.Join(", ", guidedCounts.Take(32)) + ".";
        return prompt;
    }

    public static string Brief(ScanResult? result, IReadOnlyList<int>? guidedCounts = null,
        CoachingFocus focus = CoachingFocus.Results, CoachingTopic topic = CoachingTopic.Workflow, string? question = null) =>
        InstructionsFor(focus) + "\n\n" + ModelPrompt(result, guidedCounts, focus, topic, question);
}

public sealed class LocalScanModel(HttpClient client)
{
    public async Task<IReadOnlyList<AssistantModel>> ListAsync(CancellationToken cancellation = default)
    {
        var tags = await client.GetFromJsonAsync<ModelList>("http://127.0.0.1:11434/api/tags", cancellation);
        return (tags?.Models ?? [])
            .Where(item => item.Size > 0 && IsLocalName(item.Name) &&
                string.IsNullOrEmpty(item.RemoteHost) && string.IsNullOrEmpty(item.RemoteModel))
            .OrderBy(item => item.Size)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(item => item.Name, StringComparer.Ordinal)
            .Select(item => new AssistantModel(item.Name!, $"{item.Name} · {item.Size / 1_000_000_000.0:N1} GB"))
            .ToArray();
    }

    public async Task<string> ExplainAsync(ScanResult? result, string model, CancellationToken cancellation = default,
        IReadOnlyList<int>? guidedCounts = null, CoachingFocus focus = CoachingFocus.Results, CoachingTopic topic = CoachingTopic.Workflow,
        string? question = null)
    {
        return await AskAsync(model, ScanAdvice.InstructionsFor(focus), ScanAdvice.ModelPrompt(result, guidedCounts, focus, topic, question),
            focus == CoachingFocus.Question ? 400 : 160, cancellation);
    }

    /// <summary>Sends one system instruction and one prompt to a local Ollama model and returns its reply.</summary>
    public async Task<string> AskAsync(string model, string instructions, string prompt, int maxTokens, CancellationToken cancellation = default)
    {
        model = model.Trim();
        if (!IsLocalName(model))
            throw new ArgumentException("Choose an installed local model.");
        var installed = await ListAsync(cancellation);
        if (!installed.Any(item => item.Id == model))
            throw new InvalidOperationException("That model is missing from the local Ollama model list.");

        using var response = await client.PostAsJsonAsync("http://127.0.0.1:11434/api/generate", new
        {
            model,
            prompt,
            system = instructions,
            stream = false,
            options = new { num_predict = maxTokens }
        }, cancellation);
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<ModelReply>(cancellation);
        return !string.IsNullOrWhiteSpace(answer?.Response)
            ? answer.Response.Trim()
            : throw new InvalidOperationException("The local model returned no explanation.");
    }

    private static bool IsLocalName(string? name) =>
        name is { Length: > 0 and <= 160 } && !name.Contains("cloud", StringComparison.OrdinalIgnoreCase) &&
        name.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '.' or '_' or '-' or '/');

    private sealed record ModelList([property: JsonPropertyName("models")] LocalModel[]? Models);
    private sealed record LocalModel(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("remote_host")] string? RemoteHost,
        [property: JsonPropertyName("remote_model")] string? RemoteModel);
    private sealed record ModelReply([property: JsonPropertyName("response")] string? Response);
}

public sealed record AssistantModel(string Id, string Label);
