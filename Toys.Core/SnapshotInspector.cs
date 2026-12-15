using System.Security.Cryptography;
using System.Text.Json;

namespace Toys.Core;

public sealed record ByteRow(string Offset, string Address, string Hex, string Text, int Changed)
{
    public bool HasChanges => Changed > 0;
}
public sealed record ByteValue(string Type, string Current, string Previous);
public sealed record SnapshotBookmark(int Offset, string Name, string Note)
{
    public string Display => $"0x{Offset:X} · {Name}";
}

public sealed class SnapshotInspector
{
    public const int PageSize = 256;
    public const int MaxBookmarks = 250;
    private readonly Snapshot _snapshot;
    private readonly Snapshot? _previous;
    private string? _fingerprint;

    public SnapshotInspector(Snapshot snapshot) : this(snapshot, null) { }

    internal SnapshotInspector(Snapshot snapshot, Snapshot? previous)
    {
        snapshot.Validate();
        _snapshot = snapshot;
        _previous = previous;
    }

    public string Name => _snapshot.Name;
    public int Length => _snapshot.Bytes.Length;
    public bool HasPrevious => _previous is not null;
    public string Fingerprint => _fingerprint ??= Convert.ToHexString(SHA256.HashData(_snapshot.Bytes.Span));

    public int Resolve(string input, bool address)
    {
        var number = NumericText.Address(input);
        ulong offset;
        if (address)
        {
            if (!_snapshot.TryOffsetAt(number, out offset))
                throw new ArgumentException("That address is not in the open capture.");
        }
        else offset = number;
        if (offset >= (ulong)Length) throw new ArgumentException("That position is outside the saved snapshot.");
        return (int)offset;
    }

    public string Address(int offset)
    {
        ValidateOffset(offset);
        return $"0x{_snapshot.AddressAt((ulong)offset):X}";
    }

    public IReadOnlyList<ByteRow> ReadPage(int offset)
    {
        ValidateOffset(offset);
        var start = offset / PageSize * PageSize;
        var end = Math.Min(start + PageSize, Length);
        var rows = new List<ByteRow>();
        var bytes = _snapshot.Bytes.Span;
        ReadOnlySpan<byte> previous = _previous is null ? default : _previous.Bytes.Span;
        for (var position = start; position < end; position += 16)
        {
            var count = Math.Min(16, end - position);
            var values = bytes.Slice(position, count);
            var hex = new string[count];
            var text = new char[count];
            var changed = 0;
            for (var index = 0; index < count; index++)
            {
                var value = values[index];
                hex[index] = value.ToString("X2");
                text[index] = value is >= 32 and <= 126 ? (char)value : '.';
                if (_previous is not null && value != previous[position + index]) changed++;
            }
            rows.Add(new($"0x{position:X}", Address(position), string.Join(' ', hex), new string(text), changed));
        }
        return rows;
    }

    public IReadOnlyList<ByteValue> ReadValues(int offset, bool littleEndian)
    {
        ValidateOffset(offset);
        var values = new List<ByteValue>();
        foreach (var type in Enum.GetValues<ValueType>().Where(ValueTypes.IsNumeric))
        {
            var format = new ValueFormat(type, littleEndian);
            if (format.Width > Length - offset) continue;
            var current = format.Print(format.Read(_snapshot.Bytes.Span.Slice(offset, format.Width)));
            var previous = _previous is null ? "" : format.Print(format.Read(_previous.Bytes.Span.Slice(offset, format.Width)));
            values.Add(new(type.ToString(), current, previous));
        }
        return values;
    }

    public void ValidateBookmark(SnapshotBookmark bookmark)
    {
        ValidateOffset(bookmark.Offset);
        if (string.IsNullOrWhiteSpace(bookmark.Name) || bookmark.Name.Length > 80 || bookmark.Note is null || bookmark.Note.Length > 240)
            throw new ArgumentException("A bookmark needs a name of up to 80 characters and an optional note of up to 240 characters.");
    }

    public string SaveBookmarks(IReadOnlyList<SnapshotBookmark> bookmarks)
    {
        ValidateBookmarks(bookmarks);
        return JsonSerializer.Serialize(new BookmarkFile(1, Fingerprint, bookmarks), new JsonSerializerOptions { WriteIndented = true });
    }

    public IReadOnlyList<SnapshotBookmark> ReadBookmarks(string json)
    {
        var file = JsonSerializer.Deserialize<BookmarkFile>(json);
        if (file is null || file.Version != 1 || file.Bookmarks is null)
            throw new ArgumentException("Choose a version 1 Toys bookmark file.");
        if (!string.Equals(file.Sha256, Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("These bookmarks belong to a different snapshot.");
        ValidateBookmarks(file.Bookmarks);
        return file.Bookmarks;
    }

    private void ValidateBookmarks(IReadOnlyList<SnapshotBookmark> bookmarks)
    {
        if (bookmarks.Count > MaxBookmarks || bookmarks.Any(mark => mark is null))
            throw new ArgumentException($"A snapshot supports up to {MaxBookmarks} bookmarks.");
        var offsets = new HashSet<int>();
        foreach (var bookmark in bookmarks)
        {
            ValidateBookmark(bookmark);
            if (!offsets.Add(bookmark.Offset)) throw new ArgumentException("The bookmark file contains duplicate positions.");
        }
    }

    private void ValidateOffset(int offset)
    {
        if (offset < 0 || offset >= Length) throw new ArgumentException("That position is outside the saved snapshot.");
    }

    private sealed record BookmarkFile(int Version, string Sha256, IReadOnlyList<SnapshotBookmark> Bookmarks);
}
