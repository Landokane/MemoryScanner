using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MemoryScanner.Core;

// ---------- Hex view ----------

/// <summary>One 16-byte line of the hex view. <paramref name="Marks"/> names saved addresses on this line.</summary>
public sealed record HexLine(int Offset, string OffsetText, string AddressText, string Hex, string Text, bool Changed, string Marks)
{
    public bool HasMarks => Marks.Length > 0;
}

/// <summary>
/// A whole capture as hex lines, made on demand so a big file doesn't need a million objects up front.
/// It implements <see cref="IList"/> so WPF lists can virtualize it.
/// </summary>
public sealed class HexDocument : IList, IReadOnlyList<HexLine>
{
    public const int BytesPerLine = 16;
    private readonly Snapshot _snapshot;
    private readonly Snapshot? _previous;
    private readonly Dictionary<int, string> _marks = [];

    public HexDocument(Snapshot snapshot, Snapshot? previous = null, IEnumerable<SavedAddress>? saved = null)
    {
        snapshot.Validate();
        _snapshot = snapshot;
        _previous = previous is not null && previous.Bytes.Length == snapshot.Bytes.Length ? previous : null;
        foreach (var entry in saved ?? [])
        {
            if (entry.FileOffset >= (ulong)snapshot.Bytes.Length) continue;
            var first = (int)entry.FileOffset / BytesPerLine;
            var last = (int)Math.Min((ulong)snapshot.Bytes.Length - 1, entry.FileOffset + (ulong)Math.Max(1, entry.Width) - 1) / BytesPerLine;
            for (var line = first; line <= last; line++)
                _marks[line] = _marks.TryGetValue(line, out var names) ? names + ", " + entry.Description : entry.Description;
        }
    }

    public int Length => _snapshot.Bytes.Length;
    public bool HasPrevious => _previous is not null;
    public int Count => (Length + BytesPerLine - 1) / BytesPerLine;

    public HexLine this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            var start = index * BytesPerLine;
            var span = _snapshot.Bytes.Span.Slice(start, Math.Min(BytesPerLine, Length - start));
            var hex = new StringBuilder(BytesPerLine * 3 + 1);
            var text = new StringBuilder(BytesPerLine);
            var changed = false;
            for (var i = 0; i < BytesPerLine; i++)
            {
                if (i == 8) hex.Append(' ');
                if (i >= span.Length) { hex.Append("   "); continue; }
                hex.Append(span[i].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
                text.Append(span[i] is >= 0x20 and < 0x7F ? (char)span[i] : '.');
                if (_previous is not null && _previous.Bytes.Span[start + i] != span[i]) changed = true;
            }
            return new(start, $"{start:X8}", $"{_snapshot.Start + (ulong)start:X}", hex.ToString().TrimEnd(), text.ToString(), changed,
                _marks.TryGetValue(index, out var marks) ? marks : "");
        }
    }

    public int LineOf(int offset) => Math.Clamp(offset, 0, Length - 1) / BytesPerLine;

    /// <summary>Reads a position typed as a file offset, or as an address when <paramref name="address"/> is set.</summary>
    public int Resolve(string text, bool address)
    {
        var number = NumericText.Address(text);
        if (address)
        {
            if (number < _snapshot.Start) throw new ArgumentException("That address is before the capture's start address.");
            number -= _snapshot.Start;
        }
        if (number >= (ulong)Length) throw new ArgumentException($"That's past the end of the capture (it has {Length:N0} bytes).");
        return (int)number;
    }

    /// <summary>
    /// Finds text or bytes, starting just after (or before) <paramref name="from"/> and wrapping around the file.
    /// Returns the offset of the match, or null.
    /// </summary>
    public int? Find(ValueType kind, string query, bool caseSensitive, int from, bool forward = true)
    {
        if (!ValueTypes.IsPattern(kind)) throw new ArgumentException("Find looks for text or a byte array.");
        var (pattern, care) = Patterns.Parse(kind, query);
        var bytes = _snapshot.Bytes.Span;
        var last = bytes.Length - pattern.Length;
        if (last < 0) return null;
        for (var step = 1; step <= last + 1; step++)
        {
            var position = forward ? (from + step) % (last + 1) : ((from - step) % (last + 1) + last + 1) % (last + 1);
            if (Patterns.Matches(bytes.Slice(position, pattern.Length), pattern, care, caseSensitive)) return position;
        }
        return null;
    }

    public IEnumerator<HexLine> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    object? IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;
    int IList.IndexOf(object? value) => value is HexLine line && line.Offset % BytesPerLine == 0 && line.Offset < Length ? line.Offset / BytesPerLine : -1;
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();
    void ICollection.CopyTo(Array array, int index)
    {
        for (var i = 0; i < Count; i++) array.SetValue(this[i], index + i);
    }
}

// ---------- Change heatmap ----------

public sealed record ChangedRegion(int Offset, int Length, string Before, string After)
{
    public string OffsetText => $"0x{Offset:X}";
    public string Size => Length == 1 ? "1 byte" : $"{Length:N0} bytes";
}

/// <summary>Where two captures differ: a count per strip segment for the heatmap, and the changed runs of bytes.</summary>
public sealed record ChangeMap(int Length, int BucketSize, int[] Buckets, IReadOnlyList<ChangedRegion> Regions, int ChangedBytes,
    int RegionCount, bool LengthsDiffer)
{
    public const int MaxRegions = 5000;
    public double Fraction => Length == 0 ? 0 : (double)ChangedBytes / Length;

    public string Summary =>
        ChangedBytes == 0 ? "The two captures are identical" + (LengthsDiffer ? " where they overlap (their sizes differ)." : ".")
        : $"{ChangedBytes:N0} bytes changed ({Fraction:P2}) in {RegionCount:N0} region{(RegionCount == 1 ? "" : "s")}" +
          (RegionCount > Regions.Count ? $"; the first {Regions.Count:N0} are listed" : "") +
          (LengthsDiffer ? ". The sizes differ, so only the overlap is compared." : ".");

    /// <summary>
    /// Compares <paramref name="before"/> with <paramref name="after"/>. Changes closer than <paramref name="mergeGap"/>
    /// bytes are joined into one region, so a changed 4-byte number reads as one row.
    /// </summary>
    public static ChangeMap Build(Snapshot before, Snapshot after, int buckets = 512, int mergeGap = 4, CancellationToken cancellation = default)
    {
        before.Validate();
        after.Validate();
        var a = before.Bytes.Span;
        var b = after.Bytes.Span;
        var length = Math.Min(a.Length, b.Length);
        buckets = Math.Clamp(buckets, 1, 4096);
        var bucketSize = Math.Max(1, (length + buckets - 1) / buckets);
        var counts = new int[(length + bucketSize - 1) / bucketSize];
        var regions = new List<ChangedRegion>();
        int changed = 0, regionCount = 0, start = -1, end = -1;
        for (var i = 0; i < length; i++)
        {
            if ((i & 0xFFFF) == 0) cancellation.ThrowIfCancellationRequested();
            if (a[i] == b[i]) continue;
            changed++;
            counts[i / bucketSize]++;
            if (start >= 0 && i - end <= mergeGap) { end = i; continue; }
            if (start >= 0) Close(a, b, start, end);
            start = end = i;
        }
        if (start >= 0) Close(a, b, start, end);
        return new(length, bucketSize, counts, regions, changed, regionCount, a.Length != b.Length);

        void Close(ReadOnlySpan<byte> x, ReadOnlySpan<byte> y, int first, int lastIndex)
        {
            regionCount++;
            if (regions.Count >= MaxRegions) return;
            var size = lastIndex - first + 1;
            var shown = Math.Min(size, 16);
            var more = size > shown ? " …" : "";
            regions.Add(new(first, size, Convert.ToHexString(x.Slice(first, shown)).Chunk2() + more, Convert.ToHexString(y.Slice(first, shown)).Chunk2() + more));
        }
    }
}

internal static class HexText
{
    /// <summary>"0A0B" → "0A 0B".</summary>
    public static string Chunk2(this string hex)
    {
        var builder = new StringBuilder(hex.Length * 3 / 2);
        for (var i = 0; i < hex.Length; i += 2)
        {
            if (i > 0) builder.Append(' ');
            builder.Append(hex, i, 2);
        }
        return builder.ToString();
    }
}

// ---------- Value timeline ----------

public sealed record TimelineRow(SavedAddress Entry, IReadOnlyList<string> Values, IReadOnlyList<double?> Numbers)
{
    public string Description => Entry.Description;

    /// <summary>How many times the value changed from one capture to the next.</summary>
    public int Changes => Values.Zip(Values.Skip(1)).Count(pair => pair.First != pair.Second);
}

public static class ValueTimeline
{
    public const int MaxCaptures = 50;

    public static IReadOnlyList<TimelineRow> Build(IReadOnlyList<Snapshot> captures, IReadOnlyList<SavedAddress> entries)
    {
        if (captures.Count == 0) throw new ArgumentException("Add at least one capture.");
        if (captures.Count > MaxCaptures) throw new ArgumentException($"Use at most {MaxCaptures} captures.");
        if (entries.Count == 0) throw new ArgumentException("Save at least one address first. The timeline follows your saved addresses.");
        return entries.Select(entry =>
        {
            var values = captures.Select(capture => SavedAddresses.ReadValue(capture, entry)).ToArray();
            var plain = entry with { Display = ValueDisplay.Auto };
            var numbers = captures.Select(capture =>
                ValueTypes.IsNumeric(plain.Type) &&
                double.TryParse(SavedAddresses.ReadValue(capture, plain), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                double.IsFinite(number) ? number : (double?)null).ToArray();
            return new TimelineRow(entry, values, numbers);
        }).ToArray();
    }

    public static string ToCsv(IReadOnlyList<string> captureNames, IReadOnlyList<TimelineRow> rows)
    {
        var text = new StringBuilder();
        text.AppendLine(string.Join(',', new[] { "Description", "File Offset", "Type" }.Concat(captureNames).Select(ScanCsv.Cell)));
        foreach (var row in rows)
            text.AppendLine(string.Join(',', new[] { row.Description, row.Entry.FileOffsetText, row.Entry.TypeText }.Concat(row.Values).Select(ScanCsv.Cell)));
        return text.ToString();
    }
}

// ---------- Structure view ----------

/// <summary>One field of a structure layout, at <paramref name="Offset"/> bytes from the structure's start.</summary>
public sealed record StructField(int Offset, string Name, ValueType Type, int Length = 0, bool Hex = false)
{
    public int Width => ValueTypes.IsPattern(Type) ? Math.Max(1, Length) : new ValueFormat(Type, true).Width;
}

public sealed record StructLayout(string Name, IReadOnlyList<StructField> Fields);

public static class StructureView
{
    public const int MaxSize = 4096;
    public const int MaxFields = 512;

    /// <summary>
    /// Guesses fields for <paramref name="size"/> bytes at <paramref name="offset"/>: text runs, zeros, likely decimals,
    /// whole numbers, and 8-byte values that point back inside this capture. It's a starting point to rename and retype.
    /// </summary>
    public static IReadOnlyList<StructField> Guess(Snapshot snapshot, int offset, int size)
    {
        snapshot.Validate();
        if (offset < 0 || offset >= snapshot.Bytes.Length) throw new ArgumentException("That offset is outside the capture.");
        if (size is < 1 or > MaxSize) throw new ArgumentException($"Choose a size from 1 to {MaxSize:N0} bytes.");
        size = Math.Min(size, snapshot.Bytes.Length - offset);
        var bytes = snapshot.Bytes.Span.Slice(offset, size);
        var fields = new List<StructField>();
        var position = 0;
        while (position < size && fields.Count < MaxFields)
        {
            var left = size - position;
            var run = PrintableRun(bytes[position..]);
            if (run >= 4)
            {
                var length = Math.Min(run, 64);
                fields.Add(new(position, $"text_{position:X2}", ValueType.Text, length));
                position += length;
                var pad = (4 - position % 4) % 4;
                if (pad > 0 && position + pad <= size)
                {
                    fields.Add(new(position, $"pad_{position:X2}", ValueType.ByteArray, pad, true));
                    position += pad;
                }
                continue;
            }
            if (left >= 8 && position % 8 == 0 && (offset + position) % 8 == 0)
            {
                var raw = BitConverter.ToUInt64(bytes.Slice(position, 8));
                if (snapshot.Start > 0 && raw >= snapshot.Start && raw - snapshot.Start < (ulong)snapshot.Bytes.Length)
                {
                    fields.Add(new(position, $"ptr_{position:X2}", ValueType.UInt64, 0, true));
                    position += 8;
                    continue;
                }
            }
            if (left >= 4)
            {
                var raw = BitConverter.ToUInt32(bytes.Slice(position, 4));
                var real = BitConverter.Int32BitsToSingle(unchecked((int)raw));
                var signed = unchecked((int)raw);
                ValueType type;
                var hex = false;
                if (raw == 0 || Math.Abs((long)signed) <= 1_000_000) type = ValueType.Int32;
                else if (float.IsFinite(real) && Math.Abs(real) is >= 1e-4f and <= 1e7f) type = ValueType.Float32;
                else { type = ValueType.UInt32; hex = true; }
                fields.Add(new(position, $"{(type == ValueType.Float32 ? "float" : "int")}_{position:X2}", type, 0, hex));
                position += 4;
                continue;
            }
            fields.Add(new(position, $"byte_{position:X2}", ValueType.UInt8, 0, true));
            position++;
        }
        return fields;
    }

    private static int PrintableRun(ReadOnlySpan<byte> bytes)
    {
        var count = 0;
        while (count < bytes.Length && bytes[count] is >= 0x20 and < 0x7F) count++;
        return count;
    }

    /// <summary>The field's value at structure start <paramref name="baseOffset"/>, or a short reason.</summary>
    public static string Read(Snapshot snapshot, int baseOffset, StructField field, bool littleEndian)
    {
        var at = (long)baseOffset + field.Offset;
        if (at < 0 || at + field.Width > snapshot.Bytes.Length) return "outside this capture";
        var slice = snapshot.Bytes.Span.Slice((int)at, field.Width);
        if (ValueTypes.IsPattern(field.Type)) return Patterns.Print(field.Type, slice);
        var format = new ValueFormat(field.Type, littleEndian);
        return field.Hex && ValueTypes.IsInteger(field.Type)
            ? "0x" + format.ReadRaw(slice).ToString("X" + format.Width * 2, CultureInfo.InvariantCulture)
            : format.Print(format.Read(slice));
    }

    /// <summary>A hint for the field, such as where a pointer leads inside this capture.</summary>
    public static string Note(Snapshot snapshot, int baseOffset, StructField field, bool littleEndian)
    {
        var at = (long)baseOffset + field.Offset;
        if (field.Type is not (ValueType.UInt64 or ValueType.Int64) || at < 0 || at + 8 > snapshot.Bytes.Length) return "";
        var format = new ValueFormat(field.Type, littleEndian);
        var raw = format.ReadRaw(snapshot.Bytes.Span.Slice((int)at, 8));
        return snapshot.Start > 0 && raw >= snapshot.Start && raw - snapshot.Start < (ulong)snapshot.Bytes.Length
            ? $"points inside this capture, at file offset 0x{raw - snapshot.Start:X}" : "";
    }

    public static StructField Validate(StructField field)
    {
        if (field.Offset is < 0 or >= MaxSize) throw new ArgumentException($"Field offsets go from 0 to {MaxSize - 1}.");
        if (field.Type == ValueType.All) throw new ArgumentException("Pick one type for each field.");
        var name = SavedAddresses.Clean(field.Name);
        if (name.Length == 0) name = $"field_{field.Offset:X2}";
        var length = ValueTypes.IsPattern(field.Type) ? Math.Clamp(field.Length < 1 ? 8 : field.Length, 1, ValueTypes.MaxPattern) : 0;
        return field with { Name = name, Length = length };
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static string Save(StructLayout layout)
    {
        if (layout.Fields.Count is < 1 or > MaxFields) throw new ArgumentException($"A layout has 1 to {MaxFields} fields.");
        var file = new LayoutFile(1, SavedAddresses.Clean(layout.Name), layout.Fields.Select(Validate).ToArray());
        return JsonSerializer.Serialize(file, Json);
    }

    public static StructLayout Load(string json)
    {
        LayoutFile? file;
        try { file = JsonSerializer.Deserialize<LayoutFile>(json, Json); }
        catch (JsonException) { throw new ArgumentException("That file isn't a structure layout."); }
        if (file is null || file.Version != 1 || file.Fields is null || file.Fields.Length is < 1 or > MaxFields)
            throw new ArgumentException("That file isn't a version 1 structure layout.");
        return new(file.Name ?? "", file.Fields.Select(Validate).OrderBy(field => field.Offset).ToArray());
    }

    private sealed record LayoutFile(int Version, string? Name, StructField[]? Fields);
}

// ---------- AI script writer ----------

public enum ScriptLanguage { Python, Lua, PowerShell, JavaScript }

/// <summary>Builds the request that asks an AI model to write an add-on script for the scan-results CSV.</summary>
public static class ScriptWriter
{
    public const int MaxRequest = 1500;

    public static string Extension(ScriptLanguage language) => language switch
    {
        ScriptLanguage.Python => ".py", ScriptLanguage.Lua => ".lua", ScriptLanguage.PowerShell => ".ps1", _ => ".js"
    };

    public static string Instructions(ScriptLanguage language) =>
        $"You write small {language} scripts for a file-based memory-scanner app. Reply with only the script: no explanation outside comments, no Markdown fences. " +
        "The script receives one argument: the path to a UTF-8 CSV of scan results with this header: " + ScanCsv.Header +
        " (there may be a sixth Type column when several types were scanned). Values and addresses are text; addresses are hex like 0x140001040. " +
        "Read that CSV, do what the user asks, and print the result to standard output as readable text. " +
        "Use only the standard library. Do not use the network, start other programs, read or write process memory, or change files other than the user names. " +
        "Handle an empty CSV and quoted cells. Start with a short comment saying what the script does. " +
        "If the request is about cheating in online games, bypassing anti-cheat or DRM, or malware, reply with only a one-line comment declining.";

    /// <summary>The user's request plus scan totals. No values, addresses, or file names are included.</summary>
    public static string Prompt(string request, ScanResult? result)
    {
        request = request.Trim();
        if (request.Length == 0) throw new ArgumentException("Describe what the script should do.");
        if (request.Length > MaxRequest) throw new ArgumentException($"Keep the request under {MaxRequest:N0} characters.");
        var context = result is null ? "No scan has run yet."
            : $"The current scan has {result.Count:N0} matches of type {ValueTypes.Label(result.Options.Type)} using comparison {CompareModes.Label(result.Mode)}.";
        return $"Write a script that does this: {request}\n\n{context}";
    }

    /// <summary>Removes Markdown code fences a model may add anyway.</summary>
    public static string Clean(string reply)
    {
        var text = reply.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLine = text.IndexOf('\n');
            text = firstLine < 0 ? "" : text[(firstLine + 1)..];
            var fence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0) text = text[..fence];
        }
        return text.Trim() + Environment.NewLine;
    }
}
