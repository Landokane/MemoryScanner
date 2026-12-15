using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.Text;
using Toys.Core.Live;

namespace Toys.Core;

// New members are appended so saved files and settings that store these as numbers keep their meaning.
public enum ValueType { Int8, UInt8, Int16, UInt16, Int32, UInt32, Int64, UInt64, Float32, Float64, Text, Utf16Text, ByteArray, All }
public enum CompareMode { Exact, Unknown, Changed, Unchanged, Increased, Decreased, BiggerThan, SmallerThan, Between, IncreasedBy, DecreasedBy, Formula }

/// <summary>Plain-language facts about each value type, shared by the app, the CLI, and saved files.</summary>
public static class ValueTypes
{
    /// <summary>The longest text or byte array you can search for.</summary>
    public const int MaxPattern = 256;

    /// <summary>The types "All" can include, in the order a settings page lists them (like Cheat Engine's Byte … Double).</summary>
    public static readonly IReadOnlyList<ValueType> AllChoices =
        [ValueType.UInt8, ValueType.Int16, ValueType.Int32, ValueType.Int64, ValueType.Float32, ValueType.Float64];

    /// <summary>What "All" searches by default: 4-byte whole numbers, Float32, and Float64.</summary>
    public static readonly int AllDefault = MaskOf([ValueType.Int32, ValueType.Float32, ValueType.Float64]);

    public static bool IsNumeric(ValueType type) => type <= ValueType.Float64;
    public static bool IsInteger(ValueType type) => type <= ValueType.UInt64;
    public static bool IsFloat(ValueType type) => type is ValueType.Float32 or ValueType.Float64;

    /// <summary>Text and byte arrays: searched as a run of bytes whose length comes from what you type.</summary>
    public static bool IsPattern(ValueType type) => type is ValueType.Text or ValueType.Utf16Text or ValueType.ByteArray;

    public static int MaskOf(IEnumerable<ValueType> types) =>
        types.Where(IsNumeric).Aggregate(0, (mask, type) => mask | 1 << (int)type);

    public static IReadOnlyList<ValueType> InMask(int mask) =>
        Enum.GetValues<ValueType>().Where(type => IsNumeric(type) && (mask & 1 << (int)type) != 0).ToArray();

    public static string Label(ValueType type) => type switch
    {
        ValueType.Text => "Text",
        ValueType.Utf16Text => "Text (UTF-16)",
        ValueType.ByteArray => "Byte array",
        ValueType.All => "All (several types)",
        _ => type.ToString()
    };

    /// <summary>Reads a type from its name or its label, as shown in a results row.</summary>
    public static bool TryParse(string? text, out ValueType type)
    {
        text = text?.Trim() ?? "";
        foreach (var candidate in Enum.GetValues<ValueType>())
        {
            if (string.Equals(text, candidate.ToString(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, Label(candidate), StringComparison.OrdinalIgnoreCase))
            {
                type = candidate;
                return true;
            }
        }
        type = default;
        return false;
    }

    public static string Explain(ValueType type) => type switch
    {
        ValueType.Text => "Finds text stored one byte per letter (ASCII or UTF-8), like a name or a message. Type the text exactly; turn off Case sensitive to ignore capitals.",
        ValueType.Utf16Text => "Finds text stored two bytes per letter (UTF-16), which Windows programs use for most text.",
        ValueType.ByteArray => "Finds an exact run of bytes in hex, such as 48 8B 05. Use ?? for any byte. Good for signatures and file headers.",
        ValueType.All => "Searches several number types at once (set which ones in Settings). Each result shows the type that matched, so you can tell a whole number from a decimal.",
        ValueType.Float32 or ValueType.Float64 => "Decimal numbers. Exact rarely works for decimals; use Between or Bigger than/Smaller than instead.",
        ValueType.Int8 or ValueType.UInt8 => "One byte: a whole number from -128 to 127 (Int8) or 0 to 255 (UInt8).",
        ValueType.Int16 or ValueType.UInt16 => "Two bytes: a whole number up to about ±32 thousand (Int16) or 65 thousand (UInt16).",
        ValueType.Int64 or ValueType.UInt64 => "Eight bytes: very large whole numbers, also used for counters and times.",
        _ => "Four bytes: the most common whole-number size, and the best first guess."
    };

    /// <summary>Which comparisons a type can use. Text and byte arrays compare whole runs of bytes.</summary>
    public static bool Supports(ValueType type, CompareMode mode) =>
        !IsPattern(type) || mode is CompareMode.Exact or CompareMode.Changed or CompareMode.Unchanged;
}

/// <summary>Plain-language facts about each comparison, shared by the app, the CLI, and Smart Scan.</summary>
public static class CompareModes
{
    /// <summary>Comparisons that can start a candidate list because they don't need an earlier capture.</summary>
    public static bool CanStart(CompareMode mode) =>
        mode is CompareMode.Exact or CompareMode.Unknown or CompareMode.BiggerThan or CompareMode.SmallerThan or CompareMode.Between
            or CompareMode.Formula;

    public static bool NeedsValue(CompareMode mode) =>
        mode is CompareMode.Exact or CompareMode.BiggerThan or CompareMode.SmallerThan or CompareMode.Between
            or CompareMode.IncreasedBy or CompareMode.DecreasedBy or CompareMode.Formula;

    public static bool NeedsPrevious(CompareMode mode) =>
        mode is CompareMode.Changed or CompareMode.Unchanged or CompareMode.Increased or CompareMode.Decreased
            or CompareMode.IncreasedBy or CompareMode.DecreasedBy;

    public static string Label(CompareMode mode) => mode switch
    {
        CompareMode.Exact => "Exact value",
        CompareMode.Unknown => "Unknown initial value",
        CompareMode.BiggerThan => "Bigger than…",
        CompareMode.SmallerThan => "Smaller than…",
        CompareMode.Between => "Between…",
        CompareMode.IncreasedBy => "Increased by…",
        CompareMode.DecreasedBy => "Decreased by…",
        CompareMode.Formula => "Formula…",
        _ => mode.ToString()
    };

    public static string Explain(CompareMode mode) => mode switch
    {
        CompareMode.Exact => "Keeps values equal to the number you type.",
        CompareMode.Unknown => "Keeps every position. Use it when you don't know the starting value, then narrow with Next Scan.",
        CompareMode.Changed => "Keeps values that are different from the previous capture.",
        CompareMode.Unchanged => "Keeps values that are the same as in the previous capture.",
        CompareMode.Increased => "Keeps values that went up since the previous capture.",
        CompareMode.Decreased => "Keeps values that went down since the previous capture.",
        CompareMode.BiggerThan => "Keeps values larger than the number you type (not equal).",
        CompareMode.SmallerThan => "Keeps values smaller than the number you type (not equal).",
        CompareMode.Between => "Keeps values from the lowest to the highest number you type, including both ends. Good for decimals that aren't stored exactly.",
        CompareMode.IncreasedBy => "Keeps values that went up by exactly the amount you type since the previous capture.",
        CompareMode.DecreasedBy => "Keeps values that went down by exactly the amount you type since the previous capture.",
        CompareMode.Formula => "Keeps values where your formula is true, such as value % 10 == 0 or value == previous * 2.",
        _ => ""
    };

    /// <summary>A short description such as "Exact 100" or "Between 10 and 20".</summary>
    public static string Describe(CompareMode mode, string? value)
    {
        if (!NeedsValue(mode) || string.IsNullOrWhiteSpace(value)) return mode.ToString();
        if (mode == CompareMode.Between && value.Contains(".."))
        {
            var (low, high) = SplitRange(value);
            return $"Between {low} and {high}";
        }
        return mode switch
        {
            CompareMode.BiggerThan => $"Bigger than {value.Trim()}",
            CompareMode.SmallerThan => $"Smaller than {value.Trim()}",
            CompareMode.IncreasedBy => $"Increased by {value.Trim()}",
            CompareMode.DecreasedBy => $"Decreased by {value.Trim()}",
            CompareMode.Formula => $"Formula {value.Trim()}",
            _ => $"{mode} {value.Trim()}"
        };
    }

    /// <summary>Splits "low..high" into its two parts.</summary>
    public static (string Low, string High) SplitRange(string text)
    {
        var at = text.IndexOf("..", StringComparison.Ordinal);
        if (at < 0) throw new ArgumentException("Enter a range as two values, such as 10..20.");
        return (text[..at].Trim(), text[(at + 2)..].Trim());
    }
}

/// <summary>One completed scan in the session's history.</summary>
public sealed record ScanStep(int Number, bool IsFirst, CompareMode Mode, string? Value, string SnapshotName, int Matches, bool Not = false)
{
    public string Display => $"{Number}. {(IsFirst ? "First" : "Next")} · {(Not ? "Not " : "")}{CompareModes.Describe(Mode, Value)} · {SnapshotName} → {Matches:N0} {(Matches == 1 ? "match" : "matches")}";
    public override string ToString() => Display;
}

/// <summary>
/// How to read the capture. Changing any of these needs a new First Scan. <paramref name="AllTypes"/> is a mask from
/// <see cref="ValueTypes.MaskOf"/> and only matters when <paramref name="Type"/> is All.
/// </summary>
public sealed record ScanOptions(ValueType Type, bool LittleEndian = true, bool Aligned = true, int AllTypes = -1)
{
    public int AllTypes { get; init; } = AllTypes == -1 ? ValueTypes.AllDefault : AllTypes;
}

/// <summary>
/// Per-scan choices on top of the comparison, like Cheat Engine's scan options. Offsets are file offsets and both
/// ends are included. <paramref name="LastDigits"/> keeps addresses whose last hex digits match, such as "C" or "0C".
/// </summary>
public sealed record ScanExtras(bool Not = false, bool HexInput = false, bool CaseSensitive = true,
    ulong? FromOffset = null, ulong? ToOffset = null, string? LastDigits = null, bool CompareToFirst = false)
{
    public static readonly ScanExtras None = new();
}

public sealed record ScanMatch(string FileOffset, string Address, string ModuleOffset, string Current, string Previous, string Type = "");
public sealed record ScanStatistics(int Examined, int Matched, int OccupiedBands, int PeakBandCount);

public sealed class ScanResult
{
    public const int PageSize = 500;
    private readonly BitArray _candidates;
    private readonly int[] _pageStarts;
    private readonly Snapshot? _previous;

    internal ScanResult(Snapshot snapshot, Snapshot? previous, Snapshot first, ScanLayout layout, CompareMode mode,
        ScanStatistics statistics, BitArray candidates, int[] pageStarts)
    {
        Snapshot = snapshot;
        _previous = previous;
        First = first;
        Layout = layout;
        Mode = mode;
        Statistics = statistics;
        _candidates = candidates;
        _pageStarts = pageStarts;
    }

    internal Snapshot Snapshot { get; }

    /// <summary>The capture this scan read.</summary>
    public Snapshot Capture => Snapshot;

    /// <summary>The capture before it, when this was a Next Scan.</summary>
    public Snapshot? PreviousCapture => _previous;

    /// <summary>The capture the first scan in this chain read, for "compare to first scan".</summary>
    internal Snapshot First { get; }
    internal ScanLayout Layout { get; }
    internal BitArray Candidates => _candidates;
    public ScanOptions Options => Layout.Options;

    /// <summary>For text and byte arrays, how many bytes each match covers; otherwise 0.</summary>
    public int PatternLength => Layout.PatternLength;
    public CompareMode Mode { get; }
    public ScanStatistics Statistics { get; }
    public int Count => Statistics.Matched;
    public int PageCount => _pageStarts.Length;
    public IReadOnlyList<ScanMatch> Matches => PageCount == 0 ? Array.Empty<ScanMatch>() : ReadPage(0);
    public SnapshotInspector Inspect() => new(Snapshot, _previous);

    public IReadOnlyList<ScanMatch> ReadPage(int page)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(page);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(page, PageCount);
        var bytes = Snapshot.Bytes.Span;
        ReadOnlySpan<byte> oldBytes = _previous is null ? default : _previous.Bytes.Span;
        var end = page + 1 < PageCount ? _pageStarts[page + 1] : _candidates.Length;
        var matches = new List<ScanMatch>(PageSize);
        for (var index = _pageStarts[page]; index < end && matches.Count < PageSize; index++)
        {
            if (!_candidates[index]) continue;
            var (offset, kind) = Layout.Locate(index);
            var address = Snapshot.AddressAt((ulong)offset);
            matches.Add(new(Hex((ulong)offset), Hex(address),
                Snapshot.ModuleBaseAt((ulong)offset) is ulong moduleBase ? Relative(address, moduleBase) : "",
                Layout.Print(bytes, offset, kind),
                _previous is null ? "" : Layout.Print(oldBytes, offset, kind),
                Layout.IsMulti ? ValueTypes.Label(Layout.Types[kind]) : ""));
        }
        return matches;
    }

    private static string Hex(ulong value) => $"0x{value:X}";
    private static string Relative(ulong address, ulong moduleBase) =>
        address >= moduleBase ? Hex(address - moduleBase) : "-" + Hex(moduleBase - address);
}

public sealed record Snapshot(string Name, ReadOnlyMemory<byte> Bytes, ulong Start = 0, ulong? ModuleBase = null, MemoryMap? Map = null)
{
    /// <summary>1 GiB. Offsets stay well inside int range, so offset + value width can never overflow.</summary>
    public const int MaxBytes = 1024 * 1024 * 1024;

    /// <summary>The limit as people read it.</summary>
    public const string MaxText = "1 GB";

    /// <summary>
    /// The address for a position in the capture. A saved file is one flat run of bytes, so its address is
    /// the start plus the offset. A live capture is several separate regions, so the map says where each one was.
    /// </summary>
    public ulong AddressAt(ulong offset) => Map is null ? Start + offset : Map.AddressAt(offset);

    /// <summary>The position in the capture for an address, or false when the address is not in the capture.</summary>
    public bool TryOffsetAt(ulong address, out ulong offset)
    {
        if (Map is null)
        {
            if (address < Start) { offset = 0; return false; }
            offset = address - Start;
            return true;
        }
        if (Map.TryOffsetAt(address, out var found)) { offset = (ulong)found; return true; }
        offset = 0;
        return false;
    }

    /// <summary>The module that holds a position in the capture, and the base it is measured from.</summary>
    public (string Module, ulong ModuleBase) ModuleAt(ulong offset)
    {
        if (Map is null) return ("", ModuleBase ?? 0);
        var (module, moduleBase) = Map.ModuleAt((int)offset);
        return (module, moduleBase);
    }

    /// <summary>
    /// The base the module offset is measured from at a position in the capture, or null when there is none.
    /// A saved file has one base for the whole file; a live capture has one per module.
    /// </summary>
    public ulong? ModuleBaseAt(ulong offset)
    {
        if (Map is null) return ModuleBase;
        var (_, moduleBase) = Map.ModuleAt((int)offset);
        return moduleBase > 0 ? moduleBase : null;
    }

    /// <summary>
    /// True when an address points at a place the capture holds, which is how a pointer field is spotted.
    /// A saved file is one flat run of bytes; a live capture is several regions, so each one is checked.
    /// </summary>
    public bool PointsInside(ulong address) => Map is null
        ? Start > 0 && address >= Start && address - Start < (ulong)Bytes.Length
        : Map.TryOffsetAt(address, out _);

    /// <summary>
    /// The lowest and highest addresses the capture holds. A saved file is one run of bytes; a live capture
    /// is several regions, so the range spans them.
    /// </summary>
    public (ulong Low, ulong High) CapturedRange() => Map is null
        ? (Start, Start + (ulong)Bytes.Length - 1)
        : (Map.LowAddress, Map.HighAddress);

    internal void Validate()
    {
        if (Bytes.Length is < 1 or > MaxBytes)
            throw new ArgumentException($"Snapshot must contain 1 byte to {MaxText}.");
        if ((ulong)(Bytes.Length - 1) > ulong.MaxValue - Start)
            throw new ArgumentException("Snapshot addresses exceed the unsigned 64-bit range.");
    }
}

public static class NumericText
{
    internal static bool TryMagnitude(string text, out ulong magnitude)
    {
        text = text.Trim();
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out magnitude)
            : ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out magnitude);
    }

    public static ulong Address(string text)
    {
        if (!TryMagnitude(text, out var address))
            throw new ArgumentException("Enter an unsigned 64-bit address in decimal or 0x hexadecimal.");
        return address;
    }
}

/// <summary>
/// Maps candidate slots to positions. A single number type steps by its width (or by 1 when unaligned). Text and
/// byte arrays step by 1 and cover the typed pattern's length. "All" gives each byte one slot per included type.
/// </summary>
internal sealed class ScanLayout
{
    public ScanLayout(ScanOptions options, int patternLength)
    {
        Options = options;
        PatternLength = patternLength;
        Types = options.Type == ValueType.All ? ValueTypes.InMask(options.AllTypes).ToArray() : [options.Type];
        if (Types.Length == 0) throw new ArgumentException("All has no types to search. Choose at least one in Settings.");
        Formats = Types.Select(type => ValueTypes.IsNumeric(type) ? new ValueFormat(type, options.LittleEndian) : default).ToArray();
    }

    public ScanOptions Options { get; }
    public int PatternLength { get; }
    public ValueType[] Types { get; }
    public ValueFormat[] Formats { get; }
    public bool IsMulti => Options.Type == ValueType.All;
    public bool IsPattern => ValueTypes.IsPattern(Options.Type);
    private int Step => IsMulti || IsPattern || !Options.Aligned ? 1 : Formats[0].Width;

    public int Width(int kind) => IsPattern ? PatternLength : Formats[kind].Width;

    public int SlotCount(int length)
    {
        if (IsMulti) return checked(length * Types.Length);
        var width = Width(0);
        return length < width ? 0 : (length - width) / Step + 1;
    }

    public (int Offset, int Kind) Locate(int slot) => IsMulti ? (slot / Types.Length, slot % Types.Length) : (slot * Step, 0);

    /// <summary>For "All": the value must fit in the capture, and an aligned scan only checks positions that are multiples of its width.</summary>
    public bool Fits(int offset, int kind, int length) =>
        !IsMulti || offset + Width(kind) <= length && (!Options.Aligned || offset % Width(kind) == 0);

    public string Print(ReadOnlySpan<byte> bytes, int offset, int kind)
    {
        var slice = bytes.Slice(offset, Width(kind));
        return IsPattern ? Patterns.Print(Options.Type, slice) : Formats[kind].Print(Formats[kind].Read(slice));
    }
}

/// <summary>Text and byte-array search patterns.</summary>
internal static class Patterns
{
    public static (byte[] Bytes, bool[] Care) Parse(ValueType type, string text)
    {
        if (type == ValueType.ByteArray) return ParseBytes(text);
        if (string.IsNullOrEmpty(text)) throw new ArgumentException("Type the text to find.");
        var bytes = (type == ValueType.Utf16Text ? Encoding.Unicode : Encoding.UTF8).GetBytes(text);
        if (bytes.Length > ValueTypes.MaxPattern) throw new ArgumentException($"Search for at most {ValueTypes.MaxPattern} bytes of text.");
        return (bytes, Enumerable.Repeat(true, bytes.Length).ToArray());
    }

    private static (byte[] Bytes, bool[] Care) ParseBytes(string text)
    {
        var tokens = new List<string>();
        foreach (var part in text.Split([' ', ',', '\t', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            var word = part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? part[2..] : part;
            if (word is "?" or "??" or "*") { tokens.Add("??"); continue; }
            if (word.Length % 2 != 0) throw new ArgumentException($"\"{part}\" isn't a byte. Write bytes as two hex digits, such as 48 8B 05, and ?? for any byte.");
            for (var at = 0; at < word.Length; at += 2) tokens.Add(word.Substring(at, 2));
        }
        if (tokens.Count == 0) throw new ArgumentException("Type the bytes to find in hex, such as 48 8B 05. Use ?? for any byte.");
        if (tokens.Count > ValueTypes.MaxPattern) throw new ArgumentException($"Search for at most {ValueTypes.MaxPattern} bytes.");
        if (tokens.All(token => token == "??")) throw new ArgumentException("Include at least one real byte, not only ??.");
        var bytes = new byte[tokens.Count];
        var care = new bool[tokens.Count];
        for (var index = 0; index < tokens.Count; index++)
        {
            if (tokens[index] == "??") continue;
            if (!byte.TryParse(tokens[index], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[index]))
                throw new ArgumentException($"\"{tokens[index]}\" isn't a hex byte. Use 00 to FF, or ?? for any byte.");
            care[index] = true;
        }
        return (bytes, care);
    }

    public static bool Matches(ReadOnlySpan<byte> data, byte[] pattern, bool[] care, bool caseSensitive)
    {
        for (var index = 0; index < pattern.Length; index++)
        {
            if (!care[index]) continue;
            var left = data[index];
            var right = pattern[index];
            if (left == right) continue;
            if (caseSensitive || Lower(left) != Lower(right)) return false;
        }
        return true;
    }

    private static byte Lower(byte value) => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;

    public static string Print(ValueType type, ReadOnlySpan<byte> bytes)
    {
        if (type == ValueType.ByteArray)
        {
            var shown = bytes.Length > 32 ? bytes[..32] : bytes;
            return string.Join(' ', shown.ToArray().Select(b => b.ToString("X2", CultureInfo.InvariantCulture))) + (bytes.Length > 32 ? " …" : "");
        }
        var text = (type == ValueType.Utf16Text ? Encoding.Unicode : Encoding.UTF8).GetString(bytes);
        var clean = new string(text.Select(c => char.IsControl(c) || c == '�' ? '·' : c).ToArray());
        return clean.Length > 64 ? clean[..64] + "…" : clean;
    }
}

public sealed class ScanSession
{
    /// <summary>How many completed scans are kept for Undo and the history list. Older steps are dropped.</summary>
    public const int MaxHistory = 8;

    /// <summary>
    /// Each undo step can keep its own capture in memory, so big captures keep fewer steps:
    /// 8 up to 64 MiB, 4 up to 256 MiB, and 2 above that.
    /// </summary>
    public static int HistoryFor(int captureBytes) => captureBytes switch
    {
        <= 64 * 1024 * 1024 => MaxHistory,
        <= 256 * 1024 * 1024 => 4,
        _ => 2
    };
    private readonly List<(ScanResult Result, ScanStep Step)> _history = [];
    private int _steps;

    private ScanResult? _current => _history.Count == 0 ? null : _history[^1].Result;

    public bool CanUndo => _history.Count > 1;
    public ScanResult? Current => _current;

    /// <summary>The completed scans you can return to, oldest first. The last one is the current result.</summary>
    public IReadOnlyList<ScanStep> History => _history.Select(entry => entry.Step).ToArray();

    public ScanResult Undo()
    {
        if (!CanUndo) throw new InvalidOperationException("There is no scan to undo.");
        _history.RemoveAt(_history.Count - 1);
        return _current!;
    }

    /// <summary>Returns to an earlier step in the history and discards the steps after it.</summary>
    public ScanResult RestoreTo(int number)
    {
        var index = _history.FindIndex(entry => entry.Step.Number == number);
        if (index < 0) throw new ArgumentException("That scan is no longer in the history.");
        _history.RemoveRange(index + 1, _history.Count - index - 1);
        return _current!;
    }

    public ScanResult First(Snapshot snapshot, ScanOptions options, CompareMode mode, string? value = null,
        CancellationToken cancellation = default) => First(snapshot, options, mode, value, ScanExtras.None, cancellation);

    public ScanResult First(Snapshot snapshot, ScanOptions options, CompareMode mode, string? value, ScanExtras extras,
        CancellationToken cancellation = default)
    {
        if (!CompareModes.CanStart(mode))
            throw new ArgumentException("First Scan needs Exact, Unknown, Bigger than, Smaller than, Between, or Formula. The other comparisons need an earlier capture.");
        if (extras.CompareToFirst)
            throw new ArgumentException("Compare to first scan applies to Next Scan.");
        return Scan(snapshot, options, mode, value, extras, null, cancellation);
    }

    public ScanResult Next(Snapshot snapshot, ScanOptions options, CompareMode mode, string? value = null,
        CancellationToken cancellation = default) => Next(snapshot, options, mode, value, ScanExtras.None, cancellation);

    public ScanResult Next(Snapshot snapshot, ScanOptions options, CompareMode mode, string? value, ScanExtras extras,
        CancellationToken cancellation = default)
    {
        var previous = _current ?? throw new InvalidOperationException("Run First Scan before narrowing.");
        if (mode == CompareMode.Unknown)
            throw new ArgumentException("Unknown is available for First Scan.");
        if (options != previous.Options)
            throw new ArgumentException("Run First Scan after changing type, byte order, alignment, or the types in All.");
        if (snapshot.Bytes.Length != previous.Snapshot.Bytes.Length)
            throw new ArgumentException("Next Scan requires snapshots with the same byte length and layout.");
        return Scan(snapshot, options, mode, value, extras, previous, cancellation);
    }

    private ScanResult Scan(Snapshot snapshot, ScanOptions options, CompareMode mode, string? value, ScanExtras extras,
        ScanResult? before, CancellationToken cancellation)
    {
        snapshot.Validate();
        if (!ValueTypes.Supports(options.Type, mode))
            throw new ArgumentException($"{ValueTypes.Label(options.Type)} can use Exact, Changed, or Unchanged.");
        if (extras.Not && mode == CompareMode.Unknown)
            throw new ArgumentException("Not can't be combined with Unknown, which keeps everything.");

        // Text and byte arrays: the first scan's pattern sets how many bytes each match covers.
        byte[] pattern = [];
        bool[] care = [];
        var patternLength = before?.PatternLength ?? 0;
        if (ValueTypes.IsPattern(options.Type))
        {
            if (mode == CompareMode.Exact)
            {
                (pattern, care) = Patterns.Parse(options.Type, value ?? "");
                if (before is not null && pattern.Length != patternLength)
                    throw new ArgumentException($"Type something {patternLength} bytes long, the same length as the first scan. Run First Scan to search for a different length.");
                patternLength = pattern.Length;
            }
            else if (before is null)
                throw new ArgumentException("Text and byte arrays need something to find. Use Exact.");
        }
        var layout = before?.Layout ?? new ScanLayout(options, patternLength);
        var kinds = layout.Types.Length;

        // Parse the typed value once per type. With All, a value that doesn't fit one type (3.5 as Int32) skips that type.
        var wanted = new ScanValue[kinds];
        var upper = new ScanValue[kinds];
        var usable = new bool[kinds];
        ScanFormula? formula = null;
        if (mode == CompareMode.Formula)
        {
            if (layout.IsPattern) throw new ArgumentException("Formula works with number types.");
            formula = ScanFormula.Parse(value ?? "");
            if (formula.UsesPrevious && before is null)
                throw new ArgumentException("previous is only available in Next Scan, after an earlier capture.");
            Array.Fill(usable, true);
        }
        else if (CompareModes.NeedsValue(mode) && !layout.IsPattern)
        {
            string? firstError = null;
            for (var kind = 0; kind < kinds; kind++)
            {
                try
                {
                    var format = layout.Formats[kind];
                    if (mode == CompareMode.Between)
                    {
                        var (lowText, highText) = CompareModes.SplitRange(value ?? "");
                        wanted[kind] = format.Parse(lowText, extras.HexInput);
                        upper[kind] = format.Parse(highText, extras.HexInput);
                        if (format.Order(wanted[kind], upper[kind]) > 0) (wanted[kind], upper[kind]) = (upper[kind], wanted[kind]);
                    }
                    else
                    {
                        wanted[kind] = format.Parse(value ?? "", extras.HexInput);
                        if (mode is CompareMode.IncreasedBy or CompareMode.DecreasedBy && format.IsNegative(wanted[kind]))
                            throw new ArgumentException("Enter the amount as a positive number. Pick the other direction for the opposite change.");
                    }
                    usable[kind] = true;
                }
                catch (ArgumentException error)
                {
                    firstError ??= error.Message;
                }
            }
            if (!usable.Any(ok => ok))
                throw new ArgumentException(layout.IsMulti ? $"That value doesn't fit any of the types in All. {firstError}" : firstError);
        }
        else Array.Fill(usable, true);

        var (lastMask, lastValue) = ParseLastDigits(extras.LastDigits);
        var bytes = snapshot.Bytes.Span;
        var compareTo = before is null ? null : extras.CompareToFirst ? before.First : before.Snapshot;
        ReadOnlySpan<byte> oldBytes = compareTo is null ? default : compareTo.Bytes.Span;
        var needsOld = compareTo is not null && (CompareModes.NeedsPrevious(mode) || formula?.UsesPrevious == true);
        var candidates = before?.Candidates;
        var slots = layout.SlotCount(bytes.Length);
        var filtered = new BitArray(slots);
        var pages = new List<int>();
        const int bandCount = 16;
        Span<int> bands = stackalloc int[bandCount];
        bands.Clear();
        var examined = 0;
        var occupied = 0;
        var peak = 0;
        var count = 0;

        for (var index = 0; index < slots; index++)
        {
            if ((index & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            if (candidates is not null && !candidates[index]) continue;
            var (offset, kind) = layout.Locate(index);
            if (!layout.Fits(offset, kind, bytes.Length)) continue;
            if (extras.FromOffset is ulong from && (ulong)offset < from) continue;
            if (extras.ToOffset is ulong to && (ulong)offset > to) continue;
            if (lastMask != 0 && ((snapshot.AddressAt((ulong)offset)) & lastMask) != lastValue) continue;
            examined++;

            if (mode != CompareMode.Unknown)
            {
                var width = layout.Width(kind);
                var current = bytes.Slice(offset, width);
                bool hit;
                if (layout.IsPattern)
                {
                    hit = mode == CompareMode.Exact
                        ? Patterns.Matches(current, pattern, care, extras.CaseSensitive)
                        : current.SequenceEqual(oldBytes.Slice(offset, width)) == (mode == CompareMode.Unchanged);
                }
                else if (!usable[kind]) hit = false;
                else
                {
                    var format = layout.Formats[kind];
                    var now = format.Read(current);
                    var old = needsOld ? format.Read(oldBytes.Slice(offset, width)) : default;
                    hit = formula is not null
                        ? formula.IsTrue(format.ToDouble(now), needsOld ? format.ToDouble(old) : 0)
                        : format.Matches(mode, now, old, wanted[kind], upper[kind]);
                }
                if (hit == extras.Not) continue;
            }

            filtered[index] = true;
            if (count % ScanResult.PageSize == 0) pages.Add(index);
            count++;
            var band = (int)((long)offset * bandCount / bytes.Length);
            var inBand = ++bands[band];
            if (inBand == 1) occupied++;
            peak = Math.Max(peak, inBand);
        }

        cancellation.ThrowIfCancellationRequested();
        var result = new ScanResult(snapshot, before?.Snapshot, before?.First ?? snapshot, layout, mode,
            new(examined, count, occupied, peak), filtered, pages.ToArray());
        _history.Add((result, new ScanStep(++_steps, before is null, mode, CompareModes.NeedsValue(mode) ? value?.Trim() : null,
            snapshot.Name, count, extras.Not)));
        var keep = HistoryFor(snapshot.Bytes.Length);
        while (_history.Count > keep) _history.RemoveAt(0);
        return result;
    }

    /// <summary>"C" keeps addresses ending in hex C; "0C" keeps those ending in 0C. Blank keeps everything.</summary>
    internal static (ulong Mask, ulong Value) ParseLastDigits(string? digits)
    {
        digits = digits?.Trim() ?? "";
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        if (digits.Length == 0) return (0, 0);
        if (digits.Length > 8 || !ulong.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            throw new ArgumentException("Last digits takes 1 to 8 hex digits, such as C or 0C.");
        return ((1UL << (4 * digits.Length)) - 1, value);
    }
}

internal readonly record struct ScanValue(ulong Bits, double Real = 0);

internal readonly record struct ValueFormat(ValueType Type, bool LittleEndian)
{
    public int Width => Type switch
    {
        ValueType.Int8 or ValueType.UInt8 => 1,
        ValueType.Int16 or ValueType.UInt16 => 2,
        ValueType.Int32 or ValueType.UInt32 or ValueType.Float32 => 4,
        ValueType.Int64 or ValueType.UInt64 or ValueType.Float64 => 8,
        _ => throw new ArgumentOutOfRangeException(nameof(Type))
    };

    private bool Floating => Type is ValueType.Float32 or ValueType.Float64;
    private bool Signed => Type is ValueType.Int8 or ValueType.Int16 or ValueType.Int32 or ValueType.Int64;
    private ulong SignBit => 1UL << (Width * 8 - 1);

    /// <summary>Parses a typed value. With <paramref name="hex"/>, whole numbers are read as hexadecimal even without 0x.</summary>
    public ScanValue Parse(string text, bool hex = false)
    {
        text = text.Trim();
        if (Floating)
        {
            if (hex) throw new ArgumentException("Hex input works with whole-number types. Turn off Hex for decimals.");
            var parsed = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number);
            if (Type == ValueType.Float32) number = (float)number;
            if (!parsed || !double.IsFinite(number))
                throw new ArgumentException("Enter a finite floating-point value within the selected type's range.");
            return new(0, number);
        }

        var negative = text.StartsWith('-');
        if (negative || text.StartsWith('+')) text = text[1..];
        if (hex && !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = "0x" + text;
        if (!NumericText.TryMagnitude(text, out var magnitude))
            throw new ArgumentException(hex ? "Enter a hexadecimal whole number, such as 3E8." : "Enter an integer within range in decimal or 0x hexadecimal.");
        var limit = Signed ? SignBit - 1 : Width == 8 ? ulong.MaxValue : (1UL << (Width * 8)) - 1;
        if (negative && (!Signed || magnitude > SignBit) || !negative && magnitude > limit)
            throw new ArgumentException("Integer is outside the selected value type's range.");
        return new(negative ? unchecked(0UL - magnitude) : magnitude);
    }

    /// <summary>The raw bits at a position, without sign extension or float conversion.</summary>
    public ulong ReadRaw(ReadOnlySpan<byte> bytes) => Width switch
    {
        1 => bytes[0],
        2 => LittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes),
        4 => LittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes),
        _ => LittleEndian ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt64BigEndian(bytes)
    };

    public ScanValue Read(ReadOnlySpan<byte> bytes)
    {
        var raw = ReadRaw(bytes);
        if (Type == ValueType.Float32) return new(0, BitConverter.Int32BitsToSingle(unchecked((int)raw)));
        if (Type == ValueType.Float64) return new(0, BitConverter.Int64BitsToDouble(unchecked((long)raw)));
        if (Signed && (raw & SignBit) != 0) raw = unchecked((raw ^ SignBit) - SignBit);
        return new(raw);
    }

    /// <summary>
    /// Writes a value into bytes in this format's byte order. This is the inverse of <see cref="Read"/>,
    /// so a value read from a capture and written back changes nothing.
    /// </summary>
    public void Write(ScanValue value, Span<byte> bytes)
    {
        switch (Type)
        {
            case ValueType.Int8 or ValueType.UInt8:
                bytes[0] = (byte)value.Bits;
                break;
            case ValueType.Int16 or ValueType.UInt16:
                if (LittleEndian) BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value.Bits);
                else BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)value.Bits);
                break;
            case ValueType.Float32:
                var single = BitConverter.SingleToInt32Bits((float)value.Real);
                if (LittleEndian) BinaryPrimitives.WriteInt32LittleEndian(bytes, single);
                else BinaryPrimitives.WriteInt32BigEndian(bytes, single);
                break;
            case ValueType.Int32 or ValueType.UInt32:
                if (LittleEndian) BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)value.Bits);
                else BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)value.Bits);
                break;
            case ValueType.Float64:
                var doubleValue = BitConverter.DoubleToInt64Bits(value.Real);
                if (LittleEndian) BinaryPrimitives.WriteInt64LittleEndian(bytes, doubleValue);
                else BinaryPrimitives.WriteInt64BigEndian(bytes, doubleValue);
                break;
            case ValueType.Int64 or ValueType.UInt64:
                if (LittleEndian) BinaryPrimitives.WriteUInt64LittleEndian(bytes, value.Bits);
                else BinaryPrimitives.WriteUInt64BigEndian(bytes, value.Bits);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(Type));
        }
    }

    /// <summary>The value as a double for formulas. Whole numbers beyond 2^53 lose their last digits.</summary>
    public double ToDouble(ScanValue value) => Floating ? value.Real : Signed ? unchecked((long)value.Bits) : value.Bits;

    public bool Matches(CompareMode mode, ScanValue current, ScanValue previous, ScanValue wanted, ScanValue upper = default) => mode switch
    {
        CompareMode.Exact => Floating ? current.Real == wanted.Real : current.Bits == wanted.Bits,
        CompareMode.Unknown => true,
        CompareMode.Changed => !Same(current, previous),
        CompareMode.Unchanged => Same(current, previous),
        CompareMode.Increased => Floating ? current.Real > previous.Real : CompareInteger(current, previous) > 0,
        CompareMode.Decreased => Floating ? current.Real < previous.Real : CompareInteger(current, previous) < 0,
        CompareMode.BiggerThan => Floating ? current.Real > wanted.Real : CompareInteger(current, wanted) > 0,
        CompareMode.SmallerThan => Floating ? current.Real < wanted.Real : CompareInteger(current, wanted) < 0,
        CompareMode.Between => Floating ? current.Real >= wanted.Real && current.Real <= upper.Real
            : CompareInteger(current, wanted) >= 0 && CompareInteger(current, upper) <= 0,
        CompareMode.IncreasedBy => ChangedBy(current, previous, wanted),
        CompareMode.DecreasedBy => ChangedBy(previous, current, wanted),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    /// <summary>Orders two parsed values: negative when left is smaller.</summary>
    public int Order(ScanValue left, ScanValue right) => Floating ? left.Real.CompareTo(right.Real) : CompareInteger(left, right);

    public bool IsNegative(ScanValue value) => Floating ? value.Real < 0 : Signed && unchecked((long)value.Bits) < 0;

    /// <summary>True when high − low equals the amount. Decimals allow for rounding in how they're stored.</summary>
    private bool ChangedBy(ScanValue high, ScanValue low, ScanValue amount)
    {
        if (Floating)
        {
            if (!double.IsFinite(high.Real) || !double.IsFinite(low.Real)) return false;
            var epsilon = Type == ValueType.Float32 ? 1.2e-7 : 2.3e-16;
            var tolerance = (Type == ValueType.Float32 ? 1e-4 : 1e-9) * Math.Max(1, Math.Abs(amount.Real))
                + 4 * epsilon * Math.Max(Math.Abs(high.Real), Math.Abs(low.Real));
            return Math.Abs(high.Real - low.Real - amount.Real) <= tolerance;
        }
        Int128 difference = Signed
            ? (Int128)unchecked((long)high.Bits) - unchecked((long)low.Bits)
            : (Int128)high.Bits - low.Bits;
        return difference == (Int128)amount.Bits;
    }

    private bool Same(ScanValue left, ScanValue right) =>
        Floating ? left.Real.Equals(right.Real) : left.Bits == right.Bits;

    private int CompareInteger(ScanValue left, ScanValue right) => Signed
        ? unchecked((long)left.Bits).CompareTo(unchecked((long)right.Bits))
        : left.Bits.CompareTo(right.Bits);

    public string Print(ScanValue value) => Type switch
    {
        ValueType.Float32 => ((float)value.Real).ToString("R", CultureInfo.InvariantCulture),
        ValueType.Float64 => value.Real.ToString("R", CultureInfo.InvariantCulture),
        _ when Signed => unchecked((long)value.Bits).ToString(CultureInfo.InvariantCulture),
        _ => value.Bits.ToString(CultureInfo.InvariantCulture)
    };
}

public static class ScanCsv
{
    public const string Header = "File Offset,Address,Module Offset,Current,Previous";

    public static string Format(ScanResult result) => Format(result.Matches);

    /// <summary>Rows from an "All" scan add a Type column; text values are quoted.</summary>
    public static string Format(IReadOnlyList<ScanMatch> matches)
    {
        var typed = matches.Any(match => match.Type.Length > 0);
        var csv = new StringBuilder(Header + (typed ? ",Type" : "") + "\r\n");
        foreach (var match in matches) csv.Append(Line(match, typed)).Append("\r\n");
        return csv.ToString();
    }

    public static async Task WriteAllAsync(ScanResult result, TextWriter writer, CancellationToken cancellation = default)
    {
        var typed = result.Options.Type == ValueType.All;
        await writer.WriteLineAsync((Header + (typed ? ",Type" : "")).AsMemory(), cancellation);
        for (var page = 0; page < result.PageCount; page++)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var row in result.ReadPage(page))
                await writer.WriteLineAsync(Line(row, typed).AsMemory(), cancellation);
        }
    }

    private static string Line(ScanMatch row, bool typed)
    {
        var line = string.Join(',', row.FileOffset, row.Address, row.ModuleOffset, Cell(row.Current), Cell(row.Previous));
        return typed ? line + "," + Cell(row.Type) : line;
    }

    /// <summary>Quotes a cell that holds a comma, quote, or line break, so text values stay in one column.</summary>
    public static string Cell(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
}
