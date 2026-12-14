using System.Buffers.Binary;
using MemoryScanner.Core;

namespace MemoryScanner.Sources;

public sealed record GuidedStep(ISnapshotSource Source, string Expectation);
public sealed record GuidedProgress(int Capture, string Name, CompareMode Mode, int Examined, int Remaining);
public sealed record GuidedRun(ScanSession Session, Snapshot Snapshot, ScanResult Result, IReadOnlyList<GuidedProgress> Steps);

public static class GuidedScan
{
    public const int MaxCaptures = 32;

    public static async Task<GuidedRun> RunAsync(IReadOnlyList<GuidedStep> captures, ScanOptions options,
        IProgress<GuidedProgress>? progress = null, CancellationToken cancellation = default)
    {
        if (captures.Count is < 2 or > MaxCaptures)
            throw new ArgumentException($"Choose between 2 and {MaxCaptures} snapshots in chronological order.");

        var plan = captures.Select((capture, index) => Parse(capture.Expectation, index)).ToArray();
        var session = new ScanSession();
        var steps = new List<GuidedProgress>(captures.Count);
        Snapshot? snapshot = null;
        ScanResult? result = null;

        for (var index = 0; index < captures.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var (mode, value) = plan[index];
            try
            {
                snapshot = await captures[index].Source.ReadAsync(cancellation);
                result = index == 0
                    ? session.First(snapshot, options, mode, value, cancellation)
                    : session.Next(snapshot, options, mode, value, cancellation);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or
                UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                throw new InvalidOperationException($"Capture {index + 1}: {error.Message}", error);
            }

            var statistics = result.Statistics;
            var step = new GuidedProgress(index + 1, snapshot.Name, mode, statistics.Examined, statistics.Matched);
            steps.Add(step);
            progress?.Report(step);
        }

        return new(session, snapshot!, result!, steps.AsReadOnly());
    }

    private static (CompareMode Mode, string? Value) Parse(string input, int index)
    {
        var text = input.Trim();
        if (text.Length == 0)
        {
            if (index == 0) return (CompareMode.Unknown, null);
            throw new ArgumentException($"Enter an expectation for capture {index + 1}.");
        }

        if (text.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            if (index == 0) return (CompareMode.Unknown, null);
            throw new ArgumentException($"Capture {index + 1} needs a value or a comparison with the preceding capture.");
        }

        if (Enum.TryParse<CompareMode>(text, true, out var mode) &&
            mode is CompareMode.Changed or CompareMode.Unchanged or CompareMode.Increased or CompareMode.Decreased &&
            text.Equals(mode.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            if (index == 0) throw new ArgumentException("Give the first capture a known value or use Unknown.");
            return (mode, null);
        }

        if (TryParseComparison(text) is (CompareMode compare, string value))
        {
            if (value.Length == 0) throw new ArgumentException($"Capture {index + 1}: add a number after the comparison.");
            if (index == 0 && !CompareModes.CanStart(compare))
                throw new ArgumentException("Give the first capture a known value, a range, or use Unknown.");
            return (compare, value);
        }

        return (CompareMode.Exact, text);
    }

    private static readonly (string Prefix, CompareMode Mode)[] Phrases =
    [
        ("bigger than", CompareMode.BiggerThan), ("smaller than", CompareMode.SmallerThan),
        ("increased by", CompareMode.IncreasedBy), ("decreased by", CompareMode.DecreasedBy),
        ("between", CompareMode.Between), (">", CompareMode.BiggerThan), ("<", CompareMode.SmallerThan)
    ];

    /// <summary>Reads expectations such as "&gt;10", "bigger than 10", "10..20", "between 10 and 20", or "increased by 5".</summary>
    private static (CompareMode Mode, string Value)? TryParseComparison(string text)
    {
        foreach (var (prefix, mode) in Phrases)
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = text[prefix.Length..].Trim();
            if (mode == CompareMode.Between)
                rest = System.Text.RegularExpressions.Regex.Replace(rest, @"\s+and\s+", "..", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return (mode, rest);
        }
        return text.Contains("..", StringComparison.Ordinal) ? (CompareMode.Between, text) : null;
    }
}

public sealed class GuidedDemoSource(int capture) : ISnapshotSource
{
    public async Task<Snapshot> ReadAsync(CancellationToken cancellation = default)
    {
        var demo = await new DemoSource(false).ReadAsync(cancellation);
        var bytes = demo.Bytes.ToArray();
        if (capture >= 2)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x40), capture == 2 ? 75 : 62);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x120), capture == 2 ? 80 : 67);
        }
        return demo with { Name = $"Smart Scan demo {capture}", Bytes = bytes };
    }
}
