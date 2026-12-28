using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Sherlock.Storage;

namespace Sherlock.Heap;

/// <summary>What a walk does with each object. Implemented by structs, so each walk compiles to its own loop.</summary>
internal interface IObjectSink
{
    void Object(ulong address, ulong size, HeapType type, DumpCursor cursor);
    void Free(ulong size);
}

/// <summary>
/// Walks heap segments as ClrMD does (sizes from the method table and component count, 8-byte alignment, allocation
/// contexts stepped over in small-object segments), reading headers in place from the mapped dump. Segments are
/// independent, so workers walk them in parallel.
/// </summary>
internal static unsafe class HeapWalk
{
    private const ulong MinObjectSize = 24;

    // How far ahead of a walk the dump is requested from the disk.
    private const ulong ReadAhead = 32UL << 20;

    /// <summary>Walks the objects from <paramref name="from"/>, an object start, up to <paramref name="to"/> or the segment's end.</summary>
    public static void Walk<TSink>(HeapSegment segment, DumpCursor cursor, ulong from, ulong to, TypeCache types, ref TSink sink, CancellationToken cancellationToken)
        where TSink : struct, IObjectSink
    {
        ulong[] contextStarts = segment.ContextStarts, contextEnds = segment.ContextEnds;
        int next = LowerBound(contextStarts, from);
        ulong stop = Math.Min(segment.End, to);
        ulong requested = from;
        ulong obj = from;
        while (obj < stop)
        {
            if (obj + ReadAhead / 2 >= requested && requested < stop)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ulong first = Math.Max(requested, obj);
                requested = Math.Min(stop, first + ReadAhead);
                cursor.Memory.WillNeed(first, requested - first);
            }

            byte* p = cursor.At(obj, 16);
            ulong methodTable = (p != null ? *(ulong*)p : Read(cursor, obj, 8)) & ~7UL;
            if (methodTable == 0)
            {
                throw new InvalidDataException($"Could not read an object method table at 0x{obj:x}.");
            }
            HeapType type = types.Get(methodTable, obj);
            ulong size = type.BaseSize;
            if (type.ComponentSize != 0)
            {
                ulong count = p != null ? *(uint*)(p + 8) : Read(cursor, obj + 8, 4);
                if (type.IsString)
                {
                    count++;
                }
                size = checked(count * type.ComponentSize + type.BaseSize);
            }
            size = Math.Max(size, MinObjectSize);

            if (type.IsFree)
            {
                sink.Free(size);
            }
            else
            {
                sink.Object(obj, size, type, cursor);
            }

            obj = checked(obj + Align(size));
            while (next < contextStarts.Length && contextStarts[next] < obj) next++;
            while (next < contextStarts.Length && contextStarts[next] == obj)
            {
                obj = contextEnds[next++] + MinObjectSize;
                while (next < contextStarts.Length && contextStarts[next] < obj) next++;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Align(ulong size) => (size + 7) & ~7UL;

    // A header split by the end of a run: the method table and count read on their own, as ClrMD reads them.
    private static ulong Read(DumpCursor cursor, ulong address, int length)
    {
        byte* p = cursor.At(address, (ulong)length);
        if (p == null)
        {
            throw new InvalidDataException(length == 8
                ? $"Could not read an object method table at 0x{address:x}."
                : $"Could not read the component count at object 0x{address - 8:x}.");
        }
        return length == 8 ? *(ulong*)p : *(uint*)p;
    }

    /// <summary>Visits the references of an object as far as the dump holds it, as ClrMD does: its bytes from the start
    /// up to the first gap, which are all of them unless the dump left pages out.</summary>
    public static void References<TVisitor>(GCDescriptor descriptor, DumpCursor cursor, ulong address, ulong size, ref TVisitor visitor)
        where TVisitor : struct, IReferenceVisitor
    {
        byte* bytes = cursor.Object(address, size, out ulong captured);
        if (captured > 8)
        {
            descriptor.Walk(bytes, (long)captured, captured < size, ref visitor);
        }
    }

    /// <summary>Runs <paramref name="worker"/> on <paramref name="count"/> threads at once. The first failure stops the
    /// other workers and is rethrown as it was thrown.</summary>
    public static void Run(int count, Action<int, CancellationToken> worker, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Exception? failure = null;
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = count }, w =>
        {
            try
            {
                worker(w, stop.Token);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
                stop.Cancel();
            }
        });
        cancellationToken.ThrowIfCancellationRequested();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>Walks every segment on all cores, each worker with a sink of its own, and returns the sinks. The largest
    /// segments go first, so none is left to finish alone.</summary>
    public static TSink[] WalkAll<TSink>(DumpHeap heap, Func<TSink> createSink, CancellationToken cancellationToken) where TSink : struct, IObjectSink
    {
        HeapSegment[] largestFirst = [.. heap.Segments.OrderByDescending(s => s.Bytes)];
        var sinks = new TSink[Environment.ProcessorCount];
        int next = -1;
        Run(sinks.Length, (w, stop) =>
        {
            TSink sink = createSink();
            var types = new TypeCache(heap.Types);
            using var cursor = new DumpCursor(heap.Memory);
            for (int i; (i = Interlocked.Increment(ref next)) < largestFirst.Length;)
            {
                Walk(largestFirst[i], cursor, largestFirst[i].Start, ulong.MaxValue, types, ref sink, stop);
            }
            sinks[w] = sink;
        }, cancellationToken);
        return sinks;
    }

    /// <summary>Objects by type name, largest total first, with free space as "Free". Memory grows with the number of
    /// types, not objects.</summary>
    public static IReadOnlyList<HeapTypeStat> Histogram(DumpHeap heap, CancellationToken cancellationToken)
    {
        HistogramSink[] parts = WalkAll(heap, () => new HistogramSink(), cancellationToken);
        HeapType[] types = heap.Types.ToArray();
        return ByName(parts.SelectMany(part => types.Take(part.Counts.Length)
            .Select((type, t) => (type.Name, part.Counts[t], part.Bytes[t])).Append(("Free", part.FreeCount, part.FreeBytes))));
    }

    /// <summary>One row per type name, as types of two assemblies or load contexts can share one, largest total first.</summary>
    public static IReadOnlyList<HeapTypeStat> ByName(IEnumerable<(string Name, long Count, ulong Bytes)> rows) =>
        [.. rows.Where(row => row.Count > 0).GroupBy(row => row.Name, StringComparer.Ordinal)
            .Select(same => new HeapTypeStat(same.Key, same.Sum(row => row.Count), same.Aggregate(0UL, (sum, row) => sum + row.Bytes)))
            .OrderByDescending(stat => stat.TotalSize).ThenBy(stat => stat.TypeName, StringComparer.Ordinal)];

    /// <summary>The <paramref name="limit"/> largest objects whose type name <paramref name="matches"/>, largest first, with totals
    /// over every match; previews are left to the caller. Each worker decides once per type and keeps its own top
    /// objects, so memory grows with types and the limit, not objects. Of equal sizes, the lower address comes first.</summary>
    public static InstanceListing Instances(DumpHeap heap, Func<string, bool> matches, int limit, CancellationToken cancellationToken)
    {
        InstanceSink[] parts = WalkAll(heap, () => new InstanceSink(matches, limit), cancellationToken);
        ObjectInstance[] largest = [.. parts.SelectMany(part => part.Top.UnorderedItems.Select(item => item.Element))
            .OrderByDescending(o => o.Size).ThenBy(o => o.Address).Take(limit)];
        return new InstanceListing(largest, parts.Sum(part => part.Matched), parts.Aggregate(0UL, (sum, part) => sum + part.MatchedBytes));
    }

    /// <summary>The objects <paramref name="keep"/> accepts, in address order. It's asked only about objects of types
    /// <paramref name="candidate"/> accepts, which each worker decides once per type, so a walk that wants a few
    /// objects reads little more than their headers.</summary>
    public static ulong[] Select(DumpHeap heap, Func<HeapType, bool> candidate, ObjectFilter keep, CancellationToken cancellationToken)
    {
        SelectionSink[] parts = WalkAll(heap, () => new SelectionSink(candidate, keep), cancellationToken);
        ulong[] found = [.. parts.SelectMany(part => part.Found)];
        Array.Sort(found);
        return found;
    }

    /// <summary>The order in which the smallest objects leave a list of the largest: of equal sizes, the higher address
    /// first.</summary>
    public static readonly IComparer<(ulong Size, ulong Address)> SmallestFirst = Comparer<(ulong Size, ulong Address)>.Create(
        static (a, b) => a.Size != b.Size ? a.Size.CompareTo(b.Size) : b.Address.CompareTo(a.Address));

    /// <summary>The index of the first of the sorted, distinct values that isn't below <paramref name="value"/>.</summary>
    public static int LowerBound(ulong[] sorted, ulong value)
    {
        int index = Array.BinarySearch(sorted, value);
        return index >= 0 ? index : ~index;
    }

    private struct HistogramSink() : IObjectSink
    {
        public long[] Counts = new long[256];
        public ulong[] Bytes = new ulong[256];
        public long FreeCount;
        public ulong FreeBytes;

        public void Object(ulong address, ulong size, HeapType type, DumpCursor cursor)
        {
            int t = type.Index;
            if (t >= Counts.Length)
            {
                int length = Math.Max(Counts.Length * 2, t + 1);
                Array.Resize(ref Counts, length);
                Array.Resize(ref Bytes, length);
            }
            Counts[t]++;
            Bytes[t] += size;
        }

        public void Free(ulong size)
        {
            FreeCount++;
            FreeBytes += size;
        }
    }

    private struct InstanceSink(Func<string, bool> matches, int limit) : IObjectSink
    {
        public readonly PriorityQueue<ObjectInstance, (ulong Size, ulong Address)> Top = new(SmallestFirst);
        public long Matched;
        public ulong MatchedBytes;
        private TypeFilter _types = new(type => matches(type.Name));

        public void Object(ulong address, ulong size, HeapType type, DumpCursor cursor)
        {
            if (!_types.Accepts(type))
            {
                return;
            }
            Matched++;
            MatchedBytes += size;
            if (Top.Count < limit)
            {
                Top.Enqueue(new ObjectInstance(address, type.Name, size, null), (size, address));
            }
            else if (Top.TryPeek(out _, out (ulong, ulong) smallest) && SmallestFirst.Compare((size, address), smallest) > 0)
            {
                Top.EnqueueDequeue(new ObjectInstance(address, type.Name, size, null), (size, address));
            }
        }

        public readonly void Free(ulong size)
        {
        }
    }

    private struct SelectionSink(Func<HeapType, bool> candidate, ObjectFilter keep) : IObjectSink
    {
        public readonly List<ulong> Found = [];
        private TypeFilter _types = new(candidate);

        public void Object(ulong address, ulong size, HeapType type, DumpCursor cursor)
        {
            if (_types.Accepts(type) && keep(address, type, cursor))
            {
                Found.Add(address);
            }
        }

        public readonly void Free(ulong size)
        {
        }
    }

    /// <summary>One worker's answers about types, each asked for once.</summary>
    private struct TypeFilter(Func<HeapType, bool> accepts)
    {
        private sbyte[] _answers = new sbyte[256]; // by type index: 1 yes, -1 no, 0 not asked yet

        public bool Accepts(HeapType type)
        {
            int t = type.Index;
            if (t >= _answers.Length)
            {
                Array.Resize(ref _answers, Math.Max(_answers.Length * 2, t + 1));
            }
            if (_answers[t] == 0)
            {
                _answers[t] = accepts(type) ? (sbyte)1 : (sbyte)-1;
            }
            return _answers[t] > 0;
        }
    }
}

/// <summary>Whether a walk keeps an object, judged from its bytes in the dump.</summary>
internal delegate bool ObjectFilter(ulong address, HeapType type, DumpCursor cursor);

/// <summary>One worker's place in the dump: the run it's reading, looked up again only when a read leaves it, and a
/// buffer for the rare object whose bytes span two runs.</summary>
internal sealed unsafe class DumpCursor(DumpMemory memory) : IDisposable
{
    private ulong _start;
    private ulong _end;
    private byte* _base;
    private byte* _buffer;
    private ulong _capacity;

    public DumpMemory Memory => memory;

    /// <summary>The bytes [address, address + length) in place, or null when no single run holds them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* At(ulong address, ulong length) =>
        address >= _start && address < _end && length <= _end - address ? _base + (address - _start) : Move(address, length);

    private byte* Move(ulong address, ulong length)
    {
        byte* p = memory.Pointer(address, length, out ulong limit);
        if (p != null)
        {
            _start = address;
            _end = limit;
            _base = p;
        }
        return p;
    }

    /// <summary>An object's bytes, in place or copied when they span runs. When the dump lacks some, as it does for pages
    /// a process never touched, only the bytes up to the first gap: <paramref name="captured"/> says how many.</summary>
    public byte* Object(ulong address, ulong size, out ulong captured)
    {
        captured = size;
        byte* p = At(address, size);
        if (p != null)
        {
            return p;
        }
        captured = memory.Captured(address, size);
        p = At(address, captured);
        if (p != null || captured == 0)
        {
            return p;
        }
        if (captured > int.MaxValue)
        {
            throw new NotSupportedException($"Object 0x{address:x} spans the dump's ranges and is too large to copy.");
        }
        if (captured > _capacity)
        {
            _buffer = (byte*)NativeMemory.Realloc(_buffer, (nuint)captured);
            _capacity = captured;
        }
        memory.TryCopy(address, new Span<byte>(_buffer, (int)captured));
        return _buffer;
    }

    public void Dispose()
    {
        NativeMemory.Free(_buffer);
        _buffer = null;
        _capacity = 0;
    }
}
