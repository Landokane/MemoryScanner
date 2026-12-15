using Toys.Core;
using Toys.Core.Live;

namespace Toys.Sources;

/// <summary>
/// Reads a running process's memory as if it were a saved snapshot file. The scanner cannot tell the
/// difference: it scans the bytes, keeps candidates between scans, and reads the values back.
///
/// The parts of memory that are read are chosen the first time and reused every time after that. A
/// running process keeps growing, so a fresh choice each time would move every position and the
/// comparison between two readings would mean nothing.
/// </summary>
public sealed class LiveProcessSource(ProcessSession session, int maxBytes = Snapshot.MaxBytes) : ISnapshotSource
{
    private CaptureLayout? _layout;

    /// <summary>The process this source reads.</summary>
    public ProcessSession Session { get; } = session;

    /// <summary>How much readable memory did not fit the last time it was read.</summary>
    public ulong BytesSkipped { get; private set; }

    /// <summary>How many regions were left out the last time it was read.</summary>
    public int RegionsSkipped { get; private set; }

    /// <summary>Chooses the parts of memory to read again, instead of keeping the first choice.</summary>
    public void Replan() => _layout = null;

    public Task<Snapshot> ReadAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        _layout ??= Session.PlanCapture(maxBytes);
        var capture = Session.Capture(_layout);
        cancellation.ThrowIfCancellationRequested();

        BytesSkipped = capture.BytesSkipped;
        RegionsSkipped = capture.RegionsSkipped;

        var name = $"{Session.Name} ({Session.ProcessId})";
        var start = capture.Map.Segments.Count == 0 ? 0UL : capture.Map.Segments[0].VirtualAddress;
        var moduleBase = Session.Modules.Count == 0 ? null : (ulong?)Session.Modules[0].Base;
        return Task.FromResult(new Snapshot(name, capture.Bytes, start, moduleBase, capture.Map));
    }
}
