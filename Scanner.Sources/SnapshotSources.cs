using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using MemoryScanner.Core;

namespace MemoryScanner.Sources;

public interface ISnapshotSource
{
    Task<Snapshot> ReadAsync(CancellationToken cancellation = default);
}

public sealed class RawFileSource(string path) : ISnapshotSource
{
    public async Task<Snapshot> ReadAsync(CancellationToken cancellation = default)
    {
        byte[] bytes;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 65536, useAsync: true))
        {
            var length = stream.Length;
            if (length < 1)
                throw new ArgumentException($"{Path.GetFileName(path)} is empty, so there's nothing to scan. Choose a file with data in it.");
            if (length > Snapshot.MaxBytes)
                throw new ArgumentException($"{Path.GetFileName(path)} is {length / 1048576.0:N1} MB, and snapshots can be at most {Snapshot.MaxText}. " +
                    "Choose a smaller file. Nothing was loaded, so First Scan stays off.");
            bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, cancellation);
        }

        SnapshotMetadata? metadata = null;
        var metadataPath = path + ".json";
        if (File.Exists(metadataPath))
        {
            await using var stream = File.OpenRead(metadataPath);
            if (stream.Length > 4096) throw new ArgumentException("Snapshot metadata must be at most 4 KiB.");
            metadata = await JsonSerializer.DeserializeAsync<SnapshotMetadata>(stream, cancellationToken: cancellation)
                ?? throw new ArgumentException("Snapshot metadata must be a JSON object.");
        }

        return new(Path.GetFileName(path), bytes,
            metadata?.Start is string start ? NumericText.Address(start) : 0,
            metadata?.ModuleBase is string baseText ? NumericText.Address(baseText) : null);
    }

    private sealed record SnapshotMetadata(
        [property: JsonPropertyName("start")] string? Start,
        [property: JsonPropertyName("moduleBase")] string? ModuleBase);
}

public sealed class DemoSource(bool second) : ISnapshotSource
{
    public Task<Snapshot> ReadAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var bytes = new byte[4096];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x40), second ? 75 : 100);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x120), second ? 110 : 100);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x200), 100);
        return Task.FromResult(new Snapshot(second ? "Demo capture 2" : "Demo capture 1", bytes, 0x140001000, 0x140000000));
    }
}
