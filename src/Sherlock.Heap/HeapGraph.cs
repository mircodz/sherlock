using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Sherlock.Heap;

/// <summary>A dense-id managed object graph with CSR reference edges.</summary>
internal sealed class HeapGraph : IDisposable
{
    // Keeps mmap-backed columns alive.
    private readonly IDisposable? _backing;
    private bool _disposed;

    public HeapGraph(Guid id, ReadOnlyMemory<ulong> addresses, ReadOnlyMemory<uint> sizes, ReadOnlyMemory<LargeSize> largeSizes,
        ReadOnlyMemory<long> offsets, EdgeColumn edges, ReadOnlyMemory<int> typeIds, string[] typeNames, ulong freeBytes, long freeCount,
        ReadOnlyMemory<HeapRootRecord> roots, IDisposable? backing = null)
    {
        if (offsets.Length != addresses.Length + 2)
        {
            throw new ArgumentException($"offsets length {offsets.Length} must be object count {addresses.Length} + 2 (incl. synthetic root).");
        }
        if (sizes.Length != addresses.Length || typeIds.Length != addresses.Length)
        {
            throw new ArgumentException($"sizes ({sizes.Length}) and type ids ({typeIds.Length}) must have one entry per object ({addresses.Length}).");
        }
        int previous = -1;
        foreach (LargeSize large in largeSizes.Span)
        {
            if (large.Id <= previous || large.Id >= addresses.Length || sizes.Span[large.Id] != uint.MaxValue)
            {
                throw new ArgumentException($"large object {large.Id} is out of order, outside the graph, or not marked in the size column.");
            }
            previous = large.Id;
        }
        foreach (HeapRootRecord root in roots.Span)
        {
            if ((uint)root.ObjectId >= (uint)addresses.Length)
            {
                throw new ArgumentException($"root object id {root.ObjectId} is outside the graph.");
            }
        }
        Id = id;
        Addresses = addresses;
        Sizes = sizes;
        LargeSizes = largeSizes;
        Offsets = offsets;
        Edges = edges;
        TypeIds = typeIds;
        TypeNames = typeNames;
        FreeBytes = freeBytes;
        FreeCount = freeCount;
        Roots = roots;
        _backing = backing;
    }

    /// <summary>Identifies this graph. Results derived from it record the id, so they're never applied to another
    /// graph of the same dump.</summary>
    public Guid Id { get; }

    /// <summary>Ascending object addresses; the index is the object id.</summary>
    public ReadOnlyMemory<ulong> Addresses { get; }

    /// <summary>Shallow size per object id; <see cref="uint.MaxValue"/> marks an object of 4 GiB or more, whose
    /// size <see cref="SizeOf"/> reads from a separate table.</summary>
    public ReadOnlyMemory<uint> Sizes { get; }

    /// <summary>Objects of 4 GiB or more, by ascending id.</summary>
    public ReadOnlyMemory<LargeSize> LargeSizes { get; }

    /// <summary>CSR row offsets, including the synthetic root row and terminator.</summary>
    public ReadOnlyMemory<long> Offsets { get; }

    /// <summary>CSR successor ids.</summary>
    public EdgeColumn Edges { get; }

    /// <summary>Per-object index into <see cref="TypeNames"/>.</summary>
    public ReadOnlyMemory<int> TypeIds { get; }

    /// <summary>Type names, indexed by <see cref="TypeIds"/>. Types of two assemblies or load contexts can share one.</summary>
    public string[] TypeNames { get; }

    /// <summary>Free-space bytes excluded from the object graph.</summary>
    public ulong FreeBytes { get; }

    /// <summary>Free-space blocks excluded from the object graph.</summary>
    public long FreeCount { get; }

    public ReadOnlyMemory<HeapRootRecord> Roots { get; }

    /// <summary>Number of real objects.</summary>
    public int ObjectCount => Addresses.Length;

    /// <summary>The synthetic root node id.</summary>
    public int Root => Addresses.Length;

    public int NodeCount => Addresses.Length + 1;

    /// <summary>Object references, or rooted objects for <see cref="Root"/>.</summary>
    public ReadOnlySpan<int> Successors(int node)
    {
        ThrowIfDisposed();
        ReadOnlySpan<long> offsets = Offsets.Span;
        long start = offsets[node];
        return Edges.Slice(start, (int)(offsets[node + 1] - start)); // out-degree always fits int
    }

    /// <summary>The id of the object at an address, or -1. A binary search, for one-off lookups.</summary>
    public int IndexOf(ulong address)
    {
        ThrowIfDisposed();
        int index = Addresses.Span.BinarySearch(address);
        return index >= 0 ? index : -1;
    }

    public string TypeNameOf(int objectId)
    {
        ThrowIfDisposed();
        return TypeNames[TypeIds.Span[objectId]];
    }

    /// <summary>An object's shallow size.</summary>
    public ulong SizeOf(int objectId)
    {
        ThrowIfDisposed();
        uint size = Sizes.Span[objectId];
        return size != uint.MaxValue ? size : LargeSizeOf(objectId);
    }

    private ulong LargeSizeOf(int objectId)
    {
        ReadOnlySpan<LargeSize> large = LargeSizes.Span;
        int index = large.BinarySearch(new LargeSize(objectId, 0));
        return index >= 0 ? large[index].Size : throw new InvalidDataException($"Object {objectId} is marked as 4 GiB or larger but has no recorded size.");
    }

    /// <summary>Objects by type name, largest total first, with free space as "Free".</summary>
    public IReadOnlyList<HeapTypeStat> Histogram()
    {
        ThrowIfDisposed();
        ReadOnlySpan<int> ids = TypeIds.Span;
        ReadOnlySpan<uint> sizes = Sizes.Span;
        var counts = new long[TypeNames.Length];
        var bytes = new ulong[TypeNames.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            int t = ids[i];
            counts[t]++;
            bytes[t] += sizes[i] != uint.MaxValue ? sizes[i] : LargeSizeOf(i);
        }
        return HeapWalk.ByName(TypeNames.Select((name, t) => (name, counts[t], bytes[t])).Append(("Free", FreeCount, FreeBytes)));
    }

    /// <summary>The largest matching objects without previews, with totals over every match.</summary>
    public InstanceListing ListInstances(string typeFilter, int limit = 20, bool exact = false, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(typeFilter);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        cancellationToken.ThrowIfCancellationRequested();
        bool[] matches = Array.ConvertAll(TypeNames, name => exact ? name == typeFilter : name.Contains(typeFilter, StringComparison.OrdinalIgnoreCase));
        if (!matches.Contains(true))
        {
            return new InstanceListing([], 0, 0);
        }

        ReadOnlySpan<ulong> addresses = Addresses.Span;
        ReadOnlySpan<int> ids = TypeIds.Span;
        ReadOnlySpan<uint> sizes = Sizes.Span;
        var top = new PriorityQueue<int, (ulong Size, ulong Address)>(HeapWalk.SmallestFirst);
        long totalMatched = 0;
        ulong totalSize = 0;
        for (int i = 0; i < ids.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!matches[ids[i]])
            {
                continue;
            }
            totalMatched++;
            ulong size = sizes[i] != uint.MaxValue ? sizes[i] : LargeSizeOf(i);
            totalSize += size;
            if (top.Count < limit)
            {
                top.Enqueue(i, (size, addresses[i]));
            }
            else if (top.TryPeek(out _, out (ulong Size, ulong) smallest) && size > smallest.Size) // an equal size is at a higher address
            {
                top.EnqueueDequeue(i, (size, addresses[i]));
            }
        }

        var instances = new ObjectInstance[top.Count];
        for (int i = instances.Length - 1; i >= 0; i--)
        {
            int id = top.Dequeue();
            instances[i] = new ObjectInstance(addresses[id], TypeNames[ids[id]], SizeOf(id), null);
        }
        return new InstanceListing(instances, totalMatched, totalSize);
    }

    /// <summary>Buckets all instances of <paramref name="typeName"/> (exact match) into shallow-size ranges.</summary>
    public IReadOnlyList<SizeBucket> SizeDistribution(string typeName, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(typeName);
        bool[] matches = Array.ConvertAll(TypeNames, name => name == typeName);
        if (!matches.Contains(true))
        {
            return [];
        }

        // An object of 85,000 bytes or more goes on the large object heap.
        string[] labels = ["\u2264 32 B", "33\u201364 B", "65\u2013256 B", "257 B\u20131 KiB", "1\u201316 KiB", "16 KiB\u201385 KB", "LOH (\u2265 85 KB)"];
        var counts = new long[labels.Length];
        var totals = new ulong[labels.Length];

        ReadOnlySpan<int> ids = TypeIds.Span;
        ReadOnlySpan<uint> sizes = Sizes.Span;
        for (int i = 0; i < ids.Length; i++)
        {
            if ((i & 0xffff) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (!matches[ids[i]])
            {
                continue;
            }
            ulong size = sizes[i] != uint.MaxValue ? sizes[i] : LargeSizeOf(i);
            int bucket = size switch
            {
                <= 32 => 0,
                <= 64 => 1,
                <= 256 => 2,
                <= 1024 => 3,
                <= 16 * 1024 => 4,
                < 85_000 => 5,
                _ => 6,
            };
            counts[bucket]++;
            totals[bucket] += size;
        }
        return [.. labels.Select((label, b) => new SizeBucket(label, counts[b], totals[b]))];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _backing?.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
