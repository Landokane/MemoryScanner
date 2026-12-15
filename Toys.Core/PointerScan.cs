using System.Buffers.Binary;

namespace Toys.Core;

/// <summary>
/// How a static pointer scan runs over a saved snapshot. Everything is read-only: the snapshot's bytes are treated as a
/// memory image, and the scan looks for chains of pointers that lead to a target address, the way Cheat Engine's pointer
/// scanner does. It runs over the bytes of a capture, which may be a saved file or a reading of a live process.
/// </summary>
public sealed record PointerScanOptions(
    int PointerSize = 8,
    int MaxOffset = 0x800,
    int MaxDepth = 4,
    int Alignment = 4,
    ulong? StaticStart = null,
    ulong? StaticEnd = null,
    int MaxResults = 2000)
{
    public const int OffsetLimit = 0x10000;
    public const int DepthLimit = 8;

    internal void Validate()
    {
        if (PointerSize is not (4 or 8)) throw new ArgumentException("Pointer size is 4 bytes (32-bit) or 8 bytes (64-bit).");
        if (MaxOffset is < 0 or > OffsetLimit) throw new ArgumentException($"The largest offset is 0 to 0x{OffsetLimit:X}.");
        if (MaxDepth is < 1 or > DepthLimit) throw new ArgumentException($"Depth is 1 to {DepthLimit} levels.");
        if (Alignment is not (1 or 2 or 4 or 8)) throw new ArgumentException("Alignment is 1, 2, 4, or 8 bytes.");
        if (MaxResults is < 1 or > 100_000) throw new ArgumentException("Keep between 1 and 100,000 results.");
    }
}

/// <summary>
/// One pointer chain. Starting at the static <see cref="Base"/> address, read a pointer, add the first offset, read a
/// pointer at that address, add the next offset, and so on; after the last offset the chain lands on the target.
/// </summary>
public sealed record PointerPath(ulong Base, IReadOnlyList<int> Offsets)
{
    public int Depth => Offsets.Count;
    public string BaseText => $"0x{Base:X}";

    /// <summary>The offsets as "+0x10 → +0x8 → +0x0", in the order they are applied.</summary>
    public string OffsetText => string.Join(" → ", Offsets.Select(o => $"+0x{o:X}"));

    /// <summary>A Cheat-Engine-style expression such as [[0x40000]+0x18]+0x8.</summary>
    public string Expression
    {
        get
        {
            var text = $"[0x{Base:X}]";
            for (var i = 0; i < Offsets.Count - 1; i++) text = $"[{text}+0x{Offsets[i]:X}]";
            return Offsets.Count == 0 ? $"0x{Base:X}" : $"{text}+0x{Offsets[^1]:X}";
        }
    }
}

public static class PointerScan
{
    /// <summary>Positions examined when building the pointer index, so a huge snapshot can't run away with memory.</summary>
    public const int MaxIndexed = 48_000_000;

    /// <summary>
    /// Finds pointer chains in the snapshot that lead to <paramref name="target"/>, shortest and smallest-offset first.
    /// </summary>
    public static IReadOnlyList<PointerPath> Find(Snapshot snapshot, ulong target, PointerScanOptions options,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);
        snapshot.Validate();
        options.Validate();

        var (lowAddress, highAddress) = snapshot.CapturedRange();
        if (!snapshot.PointsInside(target))
            throw new ArgumentException("The target address is outside the saved snapshot.");

        var staticStart = options.StaticStart ?? lowAddress;
        var staticEnd = options.StaticEnd ?? highAddress + 1;
        if (staticEnd <= staticStart) throw new ArgumentException("The static region is empty. Give a start below its end.");

        var index = BuildIndex(snapshot, options, cancellation);
        var results = new List<PointerPath>();
        var visited = new HashSet<ulong>();

        // Reverse breadth-first: at each level, find addresses whose stored pointer lands within MaxOffset below the
        // address we still need to reach. Offsets are prepended, so a finished path reads left to right.
        var frontier = new List<(ulong Needed, int[] Offsets)> { (target, []) };
        visited.Add(target);

        for (var level = 1; level <= options.MaxDepth && frontier.Count > 0 && results.Count < options.MaxResults; level++)
        {
            var next = new List<(ulong Needed, int[] Offsets)>();
            foreach (var (needed, offsets) in frontier)
            {
                cancellation.ThrowIfCancellationRequested();
                var low = needed >= (ulong)options.MaxOffset ? needed - (ulong)options.MaxOffset : 0;
                foreach (var address in index.InRange(low, needed))
                {
                    var stored = index.ValueAt(address);
                    var offset = (int)(needed - stored);
                    var path = new int[offsets.Length + 1];
                    path[0] = offset;
                    Array.Copy(offsets, 0, path, 1, offsets.Length);

                    if (address >= staticStart && address < staticEnd)
                    {
                        results.Add(new PointerPath(address, path));
                        if (results.Count >= options.MaxResults) break;
                    }
                    // An intermediate link must itself be a readable pointer slot so the next level can land on it.
                    if (level < options.MaxDepth && snapshot.PointsInside(address) &&
                        snapshot.TryOffsetAt(address, out var linkOffset) &&
                        linkOffset + (ulong)options.PointerSize <= (ulong)snapshot.Bytes.Length && visited.Add(address))
                        next.Add((address, path));
                }
                if (results.Count >= options.MaxResults) break;
            }
            frontier = next;
        }

        results.Sort(static (a, b) =>
        {
            var byDepth = a.Depth.CompareTo(b.Depth);
            if (byDepth != 0) return byDepth;
            for (var i = 0; i < a.Offsets.Count; i++)
            {
                var byOffset = a.Offsets[i].CompareTo(b.Offsets[i]);
                if (byOffset != 0) return byOffset;
            }
            return a.Base.CompareTo(b.Base);
        });
        return results;
    }

    /// <summary>Follows a chain through the snapshot and returns the address it lands on, or null if it leaves the snapshot.</summary>
    public static ulong? Evaluate(Snapshot snapshot, PointerPath path, int pointerSize)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(path);
        var bytes = snapshot.Bytes.Span;
        var current = path.Base;
        foreach (var offset in path.Offsets)
        {
            if (!snapshot.TryOffsetAt(current, out var at)) return null;
            if (at + (ulong)pointerSize > (ulong)bytes.Length) return null;
            var stored = pointerSize == 8
                ? BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice((int)at, 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice((int)at, 4));
            current = stored + (ulong)offset;
        }
        return current;
    }

    private static PointerIndex BuildIndex(Snapshot snapshot, PointerScanOptions options, CancellationToken cancellation)
    {
        var bytes = snapshot.Bytes.Span;
        var (lowAddress, highAddress) = snapshot.CapturedRange();
        // A stored pointer is only useful when it, plus an offset, can reach a slot inside the snapshot.
        var low = lowAddress >= (ulong)options.MaxOffset ? lowAddress - (ulong)options.MaxOffset : 0;
        var high = highAddress;
        var size = options.PointerSize;
        var step = options.Alignment;

        var values = new List<ulong>();
        var addresses = new List<ulong>();
        var examined = 0;
        for (var offset = 0; offset + size <= bytes.Length; offset += step)
        {
            if ((offset & 0x3FFFF) == 0) cancellation.ThrowIfCancellationRequested();
            if (++examined > MaxIndexed) break;
            var stored = size == 8
                ? BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(offset, 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
            if (stored < low || stored > high) continue;
            values.Add(stored);
            addresses.Add(snapshot.AddressAt((ulong)offset));
        }

        var valueArray = values.ToArray();
        var addressArray = addresses.ToArray();
        Array.Sort(valueArray, addressArray);
        return new PointerIndex(valueArray, addressArray);
    }

    /// <summary>Stored pointers sorted by value, with the address each was read from, for fast range lookups.</summary>
    private sealed class PointerIndex(ulong[] values, ulong[] addresses)
    {
        /// <summary>Most addresses returned for one range query, so a flat region of equal pointers can't stall the scan.</summary>
        private const int PerQuery = 4096;
        private readonly Dictionary<ulong, ulong> _valueByAddress = BuildLookup(values, addresses);

        private static Dictionary<ulong, ulong> BuildLookup(ulong[] values, ulong[] addresses)
        {
            var map = new Dictionary<ulong, ulong>(addresses.Length);
            for (var i = 0; i < addresses.Length; i++) map[addresses[i]] = values[i];
            return map;
        }

        public ulong ValueAt(ulong address) => _valueByAddress[address];

        public IEnumerable<ulong> InRange(ulong low, ulong high)
        {
            var from = LowerBound(low);
            var count = 0;
            for (var i = from; i < values.Length && values[i] <= high && count < PerQuery; i++, count++)
                yield return addresses[i];
        }

        private int LowerBound(ulong value)
        {
            int lo = 0, hi = values.Length;
            while (lo < hi)
            {
                var mid = (lo + hi) >> 1;
                if (values[mid] < value) lo = mid + 1; else hi = mid;
            }
            return lo;
        }
    }
}
