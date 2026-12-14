using System.Text;

namespace MemoryScanner.Core.Disassembly;

public enum SearchKind { Bytes, Ascii, Utf16, Integer }

public sealed record SearchHit(ulong Address, string Preview, string Where)
{
    public string AddressText => $"0x{Address:X}";
}

/// <summary>
/// Searches a PE image's file-backed bytes for a byte pattern, text, or an integer.
/// A byte pattern is space-separated hex bytes with <c>??</c> or a nibble wildcard like <c>4?</c>.
/// </summary>
public static class ByteSearch
{
    public const int MaxHits = 5_000;

    public static IReadOnlyList<SearchHit> Find(CodeAnalysis analysis, string query, SearchKind kind, bool littleEndian = true)
    {
        var (mask, value) = Compile(query, kind, littleEndian);
        var hits = new List<SearchHit>();
        var image = analysis.Image;
        foreach (var section in image.Sections)
        {
            if (section.RawSize < value.Length) continue;
            var bytes = image.Bytes.Span.Slice(section.FileOffset, section.RawSize);
            for (var at = 0; at + value.Length <= bytes.Length; at++)
            {
                if (!MatchesAt(bytes, at, value, mask)) continue;
                var address = section.Address + (ulong)at;
                hits.Add(new(address, Preview(bytes.Slice(at, value.Length), kind), $"{section.Name} ({analysis.Describe(address)})"));
                if (hits.Count >= MaxHits) return hits;
            }
        }
        return hits;
    }

    private static bool MatchesAt(ReadOnlySpan<byte> bytes, int at, byte[] value, bool[] mask)
    {
        for (var index = 0; index < value.Length; index++)
            if (mask[index] && bytes[at + index] != value[index]) return false;
        return true;
    }

    /// <summary>Turns a query into the bytes to match and a per-byte mask (false = wildcard).</summary>
    public static (bool[] Mask, byte[] Value) Compile(string query, SearchKind kind, bool littleEndian)
    {
        query = query.Trim();
        if (query.Length == 0) throw new ArgumentException("Type something to search for.");
        switch (kind)
        {
            case SearchKind.Ascii:
                var ascii = Encoding.ASCII.GetBytes(query);
                return (Enumerable.Repeat(true, ascii.Length).ToArray(), ascii);
            case SearchKind.Utf16:
                var utf16 = Encoding.Unicode.GetBytes(query);
                return (Enumerable.Repeat(true, utf16.Length).ToArray(), utf16);
            case SearchKind.Integer:
                return CompileInteger(query, littleEndian);
            default:
                return CompileBytes(query);
        }
    }

    private static (bool[], byte[]) CompileBytes(string query)
    {
        var tokens = query.Replace("0x", "", StringComparison.OrdinalIgnoreCase)
            .Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) throw new ArgumentException("Enter hex bytes, for example 48 8B ?? ??.");
        if (tokens.Length > 1024) throw new ArgumentException("A byte pattern can be up to 1024 bytes.");
        var value = new byte[tokens.Length];
        var mask = new bool[tokens.Length];
        for (var index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token is "??" or "?" or "**") { mask[index] = false; continue; }
            if (token.Length != 2) throw new ArgumentException($"“{token}” is not a byte. Use two hex digits or ?? for any byte.");
            var high = Nibble(token[0]);
            var low = Nibble(token[1]);
            if (high < 0 && low < 0) { mask[index] = false; continue; }
            // A half-wildcard like 4? still has to match the known nibble, so compare the whole byte range.
            if (high < 0 || low < 0) throw new ArgumentException($"“{token}”: use ?? for a whole byte. Half-byte wildcards are not supported.");
            value[index] = (byte)((high << 4) | low);
            mask[index] = true;
        }
        if (mask.All(bit => !bit)) throw new ArgumentException("A pattern needs at least one fixed byte.");
        return (mask, value);
    }

    private static (bool[], byte[]) CompileInteger(string query, bool littleEndian)
    {
        if (!long.TryParse(query, out var signed))
        {
            var number = NumericText.Address(query);
            return Bytes(BitConverter.GetBytes(number), littleEndian);
        }
        // Use the smallest width that holds the value, so "100" matches a byte, short, or int.
        byte[] raw = signed is >= sbyte.MinValue and <= byte.MaxValue ? [(byte)signed]
            : signed is >= short.MinValue and <= ushort.MaxValue ? BitConverter.GetBytes((short)signed)
            : signed is >= int.MinValue and <= uint.MaxValue ? BitConverter.GetBytes((int)signed)
            : BitConverter.GetBytes(signed);
        return Bytes(raw, littleEndian);
    }

    private static (bool[], byte[]) Bytes(byte[] raw, bool littleEndian)
    {
        if (BitConverter.IsLittleEndian != littleEndian) Array.Reverse(raw);
        return (Enumerable.Repeat(true, raw.Length).ToArray(), raw);
    }

    private static int Nibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        '?' => -1,
        _ => throw new ArgumentException($"“{c}” is not a hex digit.")
    };

    private static string Preview(ReadOnlySpan<byte> bytes, SearchKind kind)
    {
        if (kind == SearchKind.Ascii) return "\"" + Encoding.ASCII.GetString(bytes) + "\"";
        if (kind == SearchKind.Utf16) return "\"" + Encoding.Unicode.GetString(bytes) + "\"";
        return string.Join(' ', bytes.ToArray().Select(b => b.ToString("X2")));
    }
}
