using System.Globalization;
using System.Text.Json;

namespace MemoryScanner.Core;

/// <summary>How a saved number is shown: as its type, in hex, or reinterpreted as signed or unsigned.</summary>
public enum ValueDisplay { Auto, Hex, Signed, Unsigned }

/// <summary>
/// A position you want to keep an eye on across captures, with your own description. <paramref name="Length"/> is the
/// byte count for text and byte arrays. Group, color, display, and watch only change how the row looks.
/// </summary>
public sealed record SavedAddress(string Description, ulong FileOffset, ValueType Type, bool LittleEndian = true, int Length = 0,
    string Group = "", string Color = "", ValueDisplay Display = ValueDisplay.Auto, bool Watch = false)
{
    public string FileOffsetText => $"0x{FileOffset:X}";

    /// <summary>The type as shown in the table, with its length and byte order when they matter.</summary>
    public string TypeText => (ValueTypes.IsPattern(Type) ? $"{ValueTypes.Label(Type)} ({Length} bytes)" : ValueTypes.Label(Type)) +
        (!LittleEndian && ValueTypes.IsNumeric(Type) && Type is not (ValueType.Int8 or ValueType.UInt8) ? ", big endian" : "");

    /// <summary>Bytes the entry covers.</summary>
    public int Width => ValueTypes.IsPattern(Type) ? Length : new ValueFormat(Type, LittleEndian).Width;
}

/// <summary>A saved-address list and its free-text notes (Cheat Engine calls these Table Extras).</summary>
public sealed record SavedList(IReadOnlyList<SavedAddress> Addresses, string Notes = "");

/// <summary>
/// The saved-address list: positions found by a scan, or added by hand, that you keep and label. Values are read from
/// whichever capture is open, so you can watch one value change from file to file. Nothing is ever written.
/// </summary>
public static class SavedAddresses
{
    public const int MaxEntries = 1000;
    public const int MaxDescription = 100;
    public const int MaxGroup = 40;
    public const int MaxNotes = 20_000;

    /// <summary>The row colors you can pick. Empty means none.</summary>
    public static readonly IReadOnlyList<string> Colors = ["", "Green", "Yellow", "Orange", "Red", "Purple", "Blue"];

    public static SavedAddress FromMatch(ScanMatch match, ScanOptions options, string? description = null) =>
        new(Clean(string.IsNullOrWhiteSpace(description) ? $"Value at {match.FileOffset}" : description),
            NumericText.Address(match.FileOffset), options.Type, options.LittleEndian);

    /// <summary>Saves a result row, using the row's own type for "All" and the pattern length for text and byte arrays.</summary>
    public static SavedAddress FromMatch(ScanMatch match, ScanResult result, string? description = null)
    {
        var type = result.Options.Type;
        if (type == ValueType.All && !ValueTypes.TryParse(match.Type, out type))
            throw new ArgumentException("This row has no type to save.");
        return FromMatch(match, result.Options, description) with { Type = type, Length = result.PatternLength };
    }

    /// <summary>Checks an entry made by hand and tidies its text.</summary>
    public static SavedAddress Create(string description, ulong fileOffset, ValueType type, bool littleEndian = true, int length = 0, string group = "")
    {
        if (type == ValueType.All) throw new ArgumentException("Pick one type for a saved address. All is for scanning.");
        if (ValueTypes.IsPattern(type))
        {
            if (length is < 1 or > ValueTypes.MaxPattern)
                throw new ArgumentException($"Enter a length from 1 to {ValueTypes.MaxPattern} bytes for text and byte arrays.");
        }
        else length = 0;
        var clean = Clean(description);
        return new(clean.Length == 0 ? $"Value at 0x{fileOffset:X}" : clean, fileOffset, type, littleEndian, length, CleanGroup(group));
    }

    /// <summary>The value at the saved position in this capture, or a short reason when it can't be read.</summary>
    public static string ReadValue(Snapshot? snapshot, SavedAddress entry)
    {
        if (snapshot is null) return "";
        if (entry.Type == ValueType.All || ValueTypes.IsPattern(entry.Type) && entry.Length < 1) return "no length";
        var width = entry.Width;
        var length = (ulong)snapshot.Bytes.Length;
        if (entry.FileOffset >= length || length - entry.FileOffset < (ulong)width) return "outside this capture";
        var bytes = snapshot.Bytes.Span.Slice((int)entry.FileOffset, width);
        if (ValueTypes.IsPattern(entry.Type)) return Patterns.Print(entry.Type, bytes);
        var format = new ValueFormat(entry.Type, entry.LittleEndian);
        var raw = format.ReadRaw(bytes);
        return entry.Display switch
        {
            ValueDisplay.Hex => "0x" + raw.ToString("X" + width * 2, CultureInfo.InvariantCulture),
            ValueDisplay.Signed when ValueTypes.IsInteger(entry.Type) =>
                (raw & 1UL << (width * 8 - 1)) == 0 || width == 8
                    ? unchecked((long)raw).ToString(CultureInfo.InvariantCulture)
                    : unchecked((long)(raw | ~0UL << (width * 8))).ToString(CultureInfo.InvariantCulture),
            ValueDisplay.Unsigned when ValueTypes.IsInteger(entry.Type) => raw.ToString(CultureInfo.InvariantCulture),
            _ => format.Print(format.Read(bytes))
        };
    }

    public static string AddressText(Snapshot? snapshot, SavedAddress entry) =>
        snapshot is null || entry.FileOffset >= (ulong)snapshot.Bytes.Length ? "" : $"0x{snapshot.Start + entry.FileOffset:X}";

    public static string Clean(string description)
    {
        var text = string.Join(' ', description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length > MaxDescription ? text[..MaxDescription] : text;
    }

    public static string CleanGroup(string? group)
    {
        var text = string.Join(' ', (group ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length > MaxGroup ? text[..MaxGroup] : text;
    }

    public static string Save(IEnumerable<SavedAddress> entries, string notes = "") => JsonSerializer.Serialize(
        new SavedFile(2, entries.Take(MaxEntries).Select(entry =>
            new SavedEntry(entry.Description, entry.FileOffsetText, entry.Type.ToString(), entry.LittleEndian,
                entry.Length, entry.Group, entry.Color, entry.Display.ToString(), entry.Watch)).ToArray(),
            notes.Length > MaxNotes ? notes[..MaxNotes] : notes),
        new JsonSerializerOptions { WriteIndented = true });

    public static IReadOnlyList<SavedAddress> Load(string json) => LoadList(json).Addresses;

    /// <summary>Reads a list saved by this app (version 1 or 2), including its notes.</summary>
    public static SavedList LoadList(string json)
    {
        SavedFile? file;
        try
        {
            file = JsonSerializer.Deserialize<SavedFile>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            throw new ArgumentException("That file isn't a saved-address list.");
        }
        if (file is not { Version: 1 or 2, Addresses: not null })
            throw new ArgumentException("That file isn't a saved-address list from this app.");
        if (file.Addresses.Length > MaxEntries)
            throw new ArgumentException($"A saved-address list can hold at most {MaxEntries:N0} entries.");
        var entries = file.Addresses.Select(entry =>
        {
            if (!Enum.TryParse<ValueType>(entry.Type, true, out var type) || !Enum.IsDefined(type) || type == ValueType.All)
                throw new ArgumentException($"Unknown value type {entry.Type}.");
            var display = Enum.TryParse<ValueDisplay>(entry.Display, true, out var shown) && Enum.IsDefined(shown) ? shown : ValueDisplay.Auto;
            var color = Colors.FirstOrDefault(c => string.Equals(c, entry.Color, StringComparison.OrdinalIgnoreCase)) ?? "";
            return Create(entry.Description ?? "", NumericText.Address(entry.FileOffset ?? ""), type, entry.LittleEndian, entry.Length, entry.Group ?? "")
                with { Color = color, Display = display, Watch = entry.Watch };
        }).ToArray();
        var notes = file.Notes ?? "";
        return new(entries, notes.Length > MaxNotes ? notes[..MaxNotes] : notes);
    }

    private sealed record SavedFile(int Version, SavedEntry[]? Addresses, string? Notes = null);
    private sealed record SavedEntry(string? Description, string? FileOffset, string? Type, bool LittleEndian,
        int Length = 0, string? Group = null, string? Color = null, string? Display = null, bool Watch = false);
}
