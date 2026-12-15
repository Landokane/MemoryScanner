namespace Toys.Core.Live;

/// <summary>
/// The layout of a live capture. A running process is not one flat run of bytes: it is many separate
/// regions, each at its own virtual address. This maps a position in the captured buffer back to the
/// address it had in the process, and to the module it came from.
/// </summary>
public sealed class MemoryMap
{
    /// <summary>One captured region: where it sits in the buffer, where it lives in the process, and which module owns it.</summary>
    public sealed record Segment(int BufferOffset, ulong VirtualAddress, int Length, string Module = "", ulong ModuleBase = 0)
    {
        /// <summary>The end of the region, exclusive.</summary>
        public ulong End => VirtualAddress + (ulong)Length;
    }

    private readonly Segment[] _segments;

    public MemoryMap(IEnumerable<Segment> segments)
    {
        _segments = segments.OrderBy(segment => segment.BufferOffset).ToArray();
    }

    /// <summary>The captured regions, in buffer order.</summary>
    public IReadOnlyList<Segment> Segments => _segments;

    /// <summary>The lowest captured address.</summary>
    public ulong LowAddress => _segments.Length == 0 ? 0 : _segments[0].VirtualAddress;

    /// <summary>The highest captured address.</summary>
    public ulong HighAddress => _segments.Length == 0 ? 0 : _segments[^1].End - 1;

    /// <summary>The total captured size in bytes.</summary>
    public int Length => _segments.Length == 0 ? 0 : _segments[^1].BufferOffset + _segments[^1].Length;

    /// <summary>The address in the process for a position in the captured buffer.</summary>
    public ulong AddressAt(int bufferOffset)
    {
        var index = Find(bufferOffset);
        return index < 0 ? 0 : _segments[index].VirtualAddress + (ulong)(bufferOffset - _segments[index].BufferOffset);
    }

    /// <summary>
    /// The position in the captured buffer for an address in the process. Fails when the address sits in a
    /// region that was not captured, or in the gap between two captured regions.
    /// </summary>
    public bool TryOffsetAt(ulong address, out int offset)
    {
        foreach (var segment in _segments)
        {
            if (address >= segment.VirtualAddress && address < segment.End)
            {
                offset = segment.BufferOffset + (int)(address - segment.VirtualAddress);
                return true;
            }
        }
        offset = 0;
        return false;
    }

    /// <summary>The module that holds a position in the captured buffer, and its base address.</summary>
    public (string Module, ulong ModuleBase) ModuleAt(int bufferOffset)
    {
        var index = Find(bufferOffset);
        return index < 0 ? ("", 0) : (_segments[index].Module, _segments[index].ModuleBase);
    }

    /// <summary>The address for a buffer position, or zero when the position is outside the capture.</summary>
    public ulong AddressAt(ulong bufferOffset) => bufferOffset > int.MaxValue ? 0 : AddressAt((int)bufferOffset);

    /// <summary>Finds the segment holding a buffer position, or -1 when it is in none of them.</summary>
    private int Find(int bufferOffset)
    {
        var low = 0;
        var high = _segments.Length - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var segment = _segments[middle];
            if (bufferOffset < segment.BufferOffset) high = middle - 1;
            else if (bufferOffset >= segment.BufferOffset + segment.Length) low = middle + 1;
            else return middle;
        }
        return -1;
    }
}
