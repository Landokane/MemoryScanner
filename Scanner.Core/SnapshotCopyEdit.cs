
namespace MemoryScanner.Core;

/// <summary>Edits bytes while exporting a new raw capture file.</summary>
public sealed class SnapshotCopyEdit
{
    private const int BufferSize = 64 * 1024;
    private readonly ReadOnlyMemory<byte> _source;
    private readonly int _fillOffset;
    private readonly int _fillLength;
    private readonly byte[] _pattern;
    private readonly int _appendLength;

    public SnapshotCopyEdit(Snapshot snapshot, ulong fillOffset, ulong fillLength, string pattern, ulong appendKiB)
    {
        snapshot.Validate();
        _source = snapshot.Bytes;
        if (fillOffset > (ulong)_source.Length || fillLength > (ulong)_source.Length - fillOffset)
            throw new ArgumentException("The fill range must fit inside the original capture.");
        if (appendKiB > (ulong)(Snapshot.MaxBytes - _source.Length) / 1024)
            throw new ArgumentException($"The exported copy must fit within {Snapshot.MaxText}.");
        if (fillLength == 0 && appendKiB == 0)
            throw new ArgumentException("Enter a fill length or add at least 1 KiB.");

        _pattern = [];
        if (fillLength != 0)
        {
            var parsed = Patterns.Parse(ValueType.ByteArray, pattern);
            if (parsed.Care.Any(match => !match))
                throw new ArgumentException("Use exact hex bytes for a fill. Wildcards are for searches.");
            _pattern = parsed.Bytes;
        }
        _fillOffset = (int)fillOffset;
        _fillLength = (int)fillLength;
        _appendLength = (int)appendKiB * 1024;
    }

    public int OutputLength => _source.Length + _appendLength;

    public async Task SaveNewAsync(string path)
    {
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".scanner-{Guid.NewGuid():N}.tmp");
        var ownsTemporaryFile = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsTemporaryFile = true;
                await stream.WriteAsync(_source[.._fillOffset]);
                if (_fillLength != 0)
                {
                    // Use whole pattern repetitions in each block so the sequence
                    // stays aligned when the fill crosses a write boundary.
                    var blockLength = Math.Min(_fillLength, BufferSize - BufferSize % _pattern.Length);
                    var buffer = new byte[blockLength];
                    for (var index = 0; index < buffer.Length; index++)
                        buffer[index] = _pattern[index % _pattern.Length];
                    await WriteBlocksAsync(stream, buffer, _fillLength);
                }
                await stream.WriteAsync(_source[(_fillOffset + _fillLength)..]);
                if (_appendLength != 0)
                    await WriteBlocksAsync(stream, new byte[Math.Min(_appendLength, BufferSize)], _appendLength);
            }
            File.Move(temporary, destination);
            ownsTemporaryFile = false;
        }
        finally
        {
            if (ownsTemporaryFile)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task WriteBlocksAsync(Stream stream, ReadOnlyMemory<byte> block, int remaining)
    {
        while (remaining > 0)
        {
            var count = Math.Min(block.Length, remaining);
            await stream.WriteAsync(block[..count]);
            remaining -= count;
        }
    }
}
