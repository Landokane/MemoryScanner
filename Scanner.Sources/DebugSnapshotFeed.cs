using System.Buffers.Binary;
using MemoryScanner.Core;

namespace MemoryScanner.Sources;

/// <summary>Publishes explicit diagnostics from a cooperating application.</summary>
public sealed class DebugSnapshotFeed(string directory)
{
    public const int MaxBytes = 16 * 1024 * 1024;
    internal const int HeaderBytes = 32;
    internal static ReadOnlySpan<byte> Magic => "MSNAP01\0"u8;
    private readonly Guid _session = Guid.NewGuid();

    public string Path { get; } = System.IO.Path.GetFullPath(System.IO.Path.Combine(
        directory, $"MemoryScanner-Debug-{Environment.ProcessId}.msnap"));

    public async Task PublishAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation = default)
    {
        if (bytes.Length is < 1 or > MaxBytes)
            throw new ArgumentException("Debug snapshots must contain between 1 byte and 16 MiB.", nameof(bytes));

        var header = new byte[HeaderBytes];
        Magic.CopyTo(header);
        _session.TryWriteBytes(header.AsSpan(8, 16));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), Environment.ProcessId);

        var temporary = $"{Path}.{Guid.NewGuid():N}.tmp";
        var ownsTemporary = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                ownsTemporary = true;
                await output.WriteAsync(header, cancellation);
                await output.WriteAsync(bytes, cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, Path, overwrite: true);
            ownsTemporary = false;
        }
        finally
        {
            if (ownsTemporary)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}

public sealed class DebugProcessSource(string path) : ISnapshotSource
{
    private readonly string _path = Path.GetFullPath(path);
    private Guid? _session;
    private int _length;
    private int _processId;
    public int ProcessId => _processId;

    public async Task<Snapshot> ReadAsync(CancellationToken cancellation = default)
    {
        await using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, true);
        var header = new byte[DebugSnapshotFeed.HeaderBytes];
        await input.ReadExactlyAsync(header, cancellation);
        if (!header.AsSpan(0, 8).SequenceEqual(DebugSnapshotFeed.Magic))
            throw new IOException("This file is not a supported MemoryScanner debug feed.");

        var session = new Guid(header.AsSpan(8, 16));
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24));
        var pid = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28));
        if (session == Guid.Empty || pid <= 0 || length is < 1 or > DebugSnapshotFeed.MaxBytes ||
            input.Length != DebugSnapshotFeed.HeaderBytes + length)
            throw new IOException("The debug feed has an invalid snapshot header or payload length.");
        if (_session is Guid previous && (previous != session || _length != length || _processId != pid))
            throw new IOException("The debug feed restarted or its layout changed. Attach again to start a new scan.");

        var bytes = new byte[length];
        await input.ReadExactlyAsync(bytes, cancellation);
        _session = session;
        _length = length;
        _processId = pid;
        return new Snapshot($"Debug feed PID {pid}", bytes);
    }
}
