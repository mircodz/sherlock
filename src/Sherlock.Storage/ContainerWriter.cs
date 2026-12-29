using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sherlock.Storage;

/// <summary>Collects small sections in memory and writes them as one slab. <see cref="SlabBuilder"/> writes heap-sized
/// sections in place instead.</summary>
internal sealed class ContainerWriter(SlabKind kind, uint version)
{
    private readonly List<(SectionType Type, int RecordSize, byte[] Bytes)> _sections = [];

    /// <summary>A section of raw bytes, copied.</summary>
    public void AddBytes(SectionType type, ReadOnlySpan<byte> bytes) => AddRecords(type, bytes);

    /// <summary>A section of fixed-width records, copied.</summary>
    public void AddRecords<T>(SectionType type, ReadOnlySpan<T> records) where T : unmanaged
    {
        if (_sections.Exists(section => section.Type == type))
        {
            throw new InvalidOperationException($"Section {type} was already added.");
        }
        _sections.Add((type, Unsafe.SizeOf<T>(), MemoryMarshal.AsBytes(records).ToArray()));
    }

    /// <summary>Writes the slab, then atomically replaces the file at <paramref name="path"/>.</summary>
    public void Save(string path)
    {
        using var slab = new SlabBuilder(path, _sections.Count);
        foreach ((SectionType type, int recordSize, byte[] bytes) in _sections)
        {
            slab.Write(bytes, slab.Place(type, recordSize, bytes.Length / recordSize));
        }
        slab.Commit(kind, version);
    }
}
