using System.ComponentModel;
using System.Text.Json;
using Toys.Core;
using Toys.Core.Disassembly;
using Toys.Core.Live;
using Toys.Sources;
using ScanType = Toys.Core.ValueType;

const string usage = """
    Toys.Cli <snapshot> [--type Int32] [--value 100]
      [--next <snapshot> --compare Decreased [--next-value 75]]
      [--endian little|big] [--unaligned] [--csv <path>] [--script-data <path>] [--addon <path>]
    Toys.Cli --attach <pid|process name> [--type Int32] [--value 100] [--recapture] [--compare Decreased]
      [--write <address>=<value>] [--endian little|big] [--unaligned] [--csv <path>]
    Toys.Cli --debug-feed-demo
    Toys.Cli --demo [--csv <path>] [--script-data <path>] [--addon <path>]
    Toys.Cli --disasm <file.exe|file.dll|demo> [--at <address|offset|name>] [--count 40]
    Toys.Cli --overview <file.exe|file.dll|demo>
    Toys.Cli --report <file.exe|file.dll|demo> --out <report.md|report.html>

    Without --value, the first scan uses Unknown.
    Comparisons for --next: Exact, Changed, Unchanged, Increased, Decreased, BiggerThan, SmallerThan,
      Between (--next-value 10..20), IncreasedBy, DecreasedBy (--next-value is the amount).
    --attach reads the memory of a running process. --recapture reads it again and compares the two readings.
    --write puts a value at an address in that process, in the type given by --type.
    --overview prints headers, protections, section entropy, and hashes as JSON.
    --report writes a Markdown or HTML report (by the file extension) to a new file.
    Types: Int8, UInt8, Int16, UInt16, Int32, UInt32, Int64, UInt64, Float32, Float64.
    Output is JSON with a full match count and up to 500 rows.
    --script-data writes all matching rows to a new CSV file.
    --addon runs the selected script or manifest against the full scan result.
    """;

if (args.Length == 0 || args[0] is "--help" or "-h")
{
    Console.WriteLine(usage);
    return 0;
}

try
{
    if (args is ["--debug-feed-demo"]) return await RunDebugFeedDemoAsync();
    if (args[0] == "--disasm") return await Disassemble(args[1..]);
    if (args[0] == "--overview") return await Overview(args[1..]);
    if (args[0] == "--report") return await Report(args[1..]);
    var demo = args[0] == "--demo";
    string? attachTo = null;
    string[] rest = args[1..];
    if (args[0] == "--attach")
    {
        if (args.Length < 2) throw new ArgumentException("Supply a process number or name after --attach.");
        attachTo = args[1];
        rest = args[2..];
    }
    else if (!demo && args[0].StartsWith("--")) throw new ArgumentException("Supply a raw snapshot path first.");

    var parameters = new Dictionary<string, string>();
    var unaligned = false;
    var recapture = false;
    for (var index = 0; index < rest.Length; index++)
    {
        var key = rest[index];
        if (key == "--unaligned")
        {
            if (unaligned || demo) throw new ArgumentException("Unexpected --unaligned.");
            unaligned = true;
            continue;
        }
        if (key == "--recapture")
        {
            if (recapture) throw new ArgumentException("Unexpected --recapture.");
            recapture = true;
            continue;
        }
        if ((demo && key is not ("--csv" or "--script-data" or "--addon")) ||
            key is not ("--type" or "--value" or "--next" or "--compare" or "--next-value" or "--endian" or "--csv" or "--script-data" or "--addon" or "--write"))
            throw new ArgumentException($"Unknown option {key}.");
        if (++index >= rest.Length || rest[index].StartsWith("--"))
            throw new ArgumentException($"Supply a value for {key}.");
        if (!parameters.TryAdd(key, rest[index]))
            throw new ArgumentException($"Duplicate option {key}.");
    }

    var typeText = parameters.GetValueOrDefault("--type", "Int32");
    if (!Enum.TryParse<ScanType>(typeText, true, out var type) ||
        !Enum.GetNames<ScanType>().Contains(typeText, StringComparer.OrdinalIgnoreCase))
        throw new ArgumentException($"Unknown value type {typeText}.");
    var endian = parameters.GetValueOrDefault("--endian", "little");
    if (endian is not ("little" or "big")) throw new ArgumentException("Byte order must be little or big.");

    var hasNext = parameters.TryGetValue("--next", out var nextPath);
    var nextValue = parameters.GetValueOrDefault("--next-value");
    var compareText = parameters.GetValueOrDefault("--compare");
    if (!hasNext && (compareText is not null || nextValue is not null))
        throw new ArgumentException("--compare and --next-value require --next.");
    if (recapture && attachTo is null) throw new ArgumentException("--recapture works with --attach.");

    var comparison = CompareMode.Decreased;
    if (hasNext)
    {
        if (compareText is null || !Enum.TryParse(compareText, true, out comparison) ||
            !Enum.GetNames<CompareMode>().Contains(compareText, StringComparer.OrdinalIgnoreCase) || comparison == CompareMode.Unknown)
            throw new ArgumentException("--next requires --compare with a comparison such as Decreased, Between, or IncreasedBy. Unknown is for the first scan only.");
        if (CompareModes.NeedsValue(comparison) != (nextValue is not null))
            throw new ArgumentException(CompareModes.NeedsValue(comparison)
                ? $"--compare {comparison} needs --next-value{(comparison == CompareMode.Between ? " as low..high" : "")}."
                : $"--next-value doesn't apply to --compare {comparison}.");
    }
    else if (recapture)
    {
        // A second reading of the same process: the candidates are the ones that changed.
        comparison = CompareMode.Changed;
    }

    ProcessSession? process = null;
    ISnapshotSource firstSource;
    if (demo) firstSource = new DemoSource(false);
    else if (attachTo is not null)
    {
        var found = ProcessSession.Find(attachTo)
            ?? throw new ArgumentException($"No running process matches \"{attachTo}\".");
        process = ProcessSession.Attach(found.Id, allowWrite: parameters.ContainsKey("--write"));
        firstSource = new LiveProcessSource(process);
    }
    else firstSource = new RawFileSource(args[0]);

    var snapshot = await firstSource.ReadAsync();
    var scan = new ScanSession();
    var options = new ScanOptions(type, endian == "little", !unaligned);
    var value = demo ? "100" : parameters.GetValueOrDefault("--value");
    var result = scan.First(snapshot, options, value is null ? CompareMode.Unknown : CompareMode.Exact, value);
    var firstCount = result.Count;

    if (demo || hasNext || recapture)
    {
        ISnapshotSource nextSource = demo ? new DemoSource(true)
            : recapture && process is not null ? new LiveProcessSource(process)
            : new RawFileSource(nextPath!);
        snapshot = await nextSource.ReadAsync();
        result = scan.Next(snapshot, options, comparison, nextValue);
    }

    if (parameters.TryGetValue("--write", out var writeSpec) && process is not null)
    {
        var at = writeSpec.IndexOf('=');
        if (at < 0) throw new ArgumentException("--write needs <address>=<value>, such as --write 0x140001040=100.");
        var address = NumericText.Address(writeSpec[..at]);
        var written = ProcessWriter.WriteValue(process, address, type, endian == "little", writeSpec[(at + 1)..]);
        Console.WriteLine($"Wrote {written} byte{(written == 1 ? "" : "s")} at 0x{address:X}.");
    }

    if (parameters.TryGetValue("--csv", out var output))
    {
        // Create a new export so a path typo cannot overwrite an input snapshot.
        await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(ScanCsv.Format(result));
    }

    if (parameters.TryGetValue("--script-data", out var dataOutput))
    {
        await using var stream = new FileStream(dataOutput, FileMode.CreateNew, FileAccess.Write);
        await using var writer = new StreamWriter(stream);
        await ScanCsv.WriteAllAsync(result, writer);
    }

    var serializer = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    if (parameters.TryGetValue("--addon", out var addonPath))
    {
        var addon = addonPath.EndsWith(".scanner-addon.json", StringComparison.OrdinalIgnoreCase)
            ? await ScanAddon.OpenManifestAsync(addonPath)
            : ScanAddon.OpenScript(addonPath);
        var run = await ScanAddonRunner.RunAsync(addon, result);
        Console.WriteLine(JsonSerializer.Serialize(new { firstCount, result.Count, result.Matches, addon = run }, serializer));
        return run.ExitCode == 0 ? 0 : 3;
    }
    Console.WriteLine(JsonSerializer.Serialize(new { firstCount, result.Count, result.Matches }, serializer));
    return 0;
}
catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or Win32Exception or TimeoutException)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}

static async Task<PeImage> OpenImage(string target) =>
    target == "demo" ? DemoProgram.Open() : await PeImage.OpenAsync(target);

static async Task<int> Overview(string[] args)
{
    if (args.Length != 1 || args[0].StartsWith("--")) throw new ArgumentException("Use --overview <file.exe|file.dll|demo>.");
    var overview = PeOverview.Build(await OpenImage(args[0]));
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        file = overview.Name,
        highlights = overview.Highlights,
        facts = overview.Facts.ToDictionary(f => f.Label, f => f.Value),
        security = overview.Security.ToDictionary(s => s.Name, s => s.Enabled),
        sections = overview.Sections.Select(s => new { s.Name, address = s.AddressText, rwx = s.Permissions, entropy = Math.Round(s.Entropy, 3), s.Level, s.Note }),
        importHints = overview.ImportHints.Select(h => new { h.Capability, h.Evidence }),
        hashes = new { overview.Hashes.Sha256, overview.Hashes.Sha1, overview.Hashes.Md5, imphash = overview.Hashes.ImpHash },
        overview.IsDotNet,
        overview.IsSigned,
        overview.OverlaySize,
        pdb = overview.PdbPath,
    }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    return 0;
}

static async Task<int> Report(string[] args)
{
    if (args.Length != 3 || args[0].StartsWith("--") || args[1] != "--out")
        throw new ArgumentException("Use --report <file.exe|file.dll|demo> --out <report.md|report.html>.");
    var output = args[2];
    var format = output.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || output.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)
        ? ReportFormat.Html
        : output.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? ReportFormat.Markdown
        : throw new ArgumentException("--out must end in .md or .html.");
    var image = await OpenImage(args[0]);
    var analysis = CodeAnalysis.Analyze(image);
    var text = AnalysisReport.Create(analysis, PeOverview.Build(image), format);
    // Create a new file so a typo can't overwrite the program being analyzed.
    await using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write))
    await using (var writer = new StreamWriter(stream))
        await writer.WriteAsync(text);
    Console.WriteLine(JsonSerializer.Serialize(new { report = Path.GetFullPath(output), format = format.ToString(), bytes = text.Length }));
    return 0;
}

static async Task<int> Disassemble(string[] args)
{
    if (args.Length == 0 || args[0].StartsWith("--")) throw new ArgumentException("Supply a .exe or .dll path, or demo, after --disasm.");
    var options = new Dictionary<string, string>();
    for (var index = 1; index < args.Length; index += 2)
    {
        if (args[index] is not ("--at" or "--count") || index + 1 >= args.Length || !options.TryAdd(args[index], args[index + 1]))
            throw new ArgumentException($"Unexpected option {args[index]}. Use --at <address|name> and --count <rows>.");
    }
    var image = await OpenImage(args[0]);
    var analysis = CodeAnalysis.Analyze(image);
    var at = options.TryGetValue("--at", out var where) ? analysis.Resolve(where) : image.EntryPoint;
    if (!int.TryParse(options.GetValueOrDefault("--count", "40"), out var count) || count is < 1 or > 5000)
        throw new ArgumentException("--count must be from 1 to 5000.");
    var listing = analysis.Listing(at, count).Where(row => row.Kind != RowKind.Separator)
        .Select(row => new { address = row.AddressText, bytes = row.Bytes, text = row.Text, comment = row.Comment });
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        file = image.Name,
        machine = image.Machine,
        imageBase = $"0x{image.ImageBase:X}",
        entry = $"0x{image.EntryPoint:X}",
        sha256 = image.Fingerprint,
        sections = image.Sections.Select(s => new { s.Name, address = s.AddressText, size = s.SizeText, s.Permissions }),
        functions = analysis.FunctionCount,
        imports = image.Imports.Count,
        exports = image.Exports.Count,
        strings = analysis.StringCount,
        listing
    }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
    return 0;
}

static async Task<int> RunDebugFeedDemoAsync()
{
    var directory = Path.Combine(Path.GetTempPath(), "Toys-Demo", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var feed = new DebugSnapshotFeed(directory);
    await feed.PublishAsync((await new DemoSource(false).ReadAsync()).Bytes);
    Console.WriteLine($"Debug feed: {feed.Path}");
    Console.WriteLine("Attach to the .msnap file in Toys. Press Enter here to publish the changed snapshot.");
    if (Console.ReadLine() is null) return 0;
    await feed.PublishAsync((await new DemoSource(true).ReadAsync()).Bytes);
    Console.WriteLine("Changed snapshot published. Click Capture again in Toys.");
    return 0;
}
