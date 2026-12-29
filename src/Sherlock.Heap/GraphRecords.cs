using System;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Runtime;

namespace Sherlock.Heap;

/// <summary>A GC root and the object it refers to.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct HeapRootRecord(int objectId, ulong address, ClrRootKind kind, bool isInterior, bool isPinned)
{
    private const ushort Interior = 1;
    private const ushort Pinned = 2;

    public readonly int ObjectId = objectId;
    private readonly ushort _kind = checked((ushort)kind);
    private readonly ushort _flags = (ushort)((isInterior ? Interior : 0) | (isPinned ? Pinned : 0));
    public readonly ulong Address = address;

    public ClrRootKind Kind => (ClrRootKind)_kind;
    public bool IsInterior => (_flags & Interior) != 0;
    public bool IsPinned => (_flags & Pinned) != 0;
}

/// <summary>The size of an object of 4 GiB or more, which the graph's size column marks with <see cref="uint.MaxValue"/>.
/// Compares by id.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct LargeSize(int id, ulong size) : IComparable<LargeSize>
{
    public readonly int Id = id;
    public readonly ulong Size = size;

    public int CompareTo(LargeSize other) => Id.CompareTo(other.Id);
}

/// <summary>A heap graph's identity and what it was built from.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct GraphMeta(Guid id, ulong freeBytes, long freeCount, long sourceLength, long sourceModified)
{
    public readonly Guid Id = id;
    public readonly ulong FreeBytes = freeBytes;
    public readonly long FreeCount = freeCount;
    public readonly long SourceLength = sourceLength;
    public readonly long SourceModified = sourceModified;
}
