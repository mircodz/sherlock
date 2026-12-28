using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sherlock.Storage;

/// <summary>
/// A slab written in place: sections are placed in file order and filled with positional writes from any thread, or
/// through a mapping, then the file is synced and published by rename. Until then it's a temporary file beside its
/// destination.
/// </summary>
internal sealed unsafe class SlabBuilder : IDisposable
{
    private readonly List<(SectionType Type, uint RecordSize, long Offset, long Length)> _sections = [];
    private readonly string _path;
    private readonly string _temp;
    private readonly int _sectionCount;
    private FileStream? _stream;
    private MemoryMappedFile? _map;
    private MemoryMappedViewAccessor? _view;
    private bool _committed;

    public SlabBuilder(string path, int sectionCount)
    {
        _path = path;
        _sectionCount = sectionCount;
        _temp = $"{path}.{Guid.NewGuid():N}.tmp";
        Next = Align(ContainerFormat.HeaderSize + (long)sectionCount * ContainerFormat.SectionEntrySize);
    }

    public SafeFileHandle Handle => Stream.SafeFileHandle;

    /// <summary>Where the next placed section starts.</summary>
    public long Next { get; private set; }

    public long Place(SectionType type, int recordSize, long count)
    {
        if (_map is not null)
        {
            throw new InvalidOperationException("Sections can't be placed once the slab is mapped.");
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordSize);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (_sections.Exists(section => section.Type == type))
        {
            throw new InvalidOperationException($"Section {type} was already placed.");
        }
        long offset = Next;
        long length = checked(recordSize * count);
        _sections.Add((type, (uint)recordSize, offset, length));
        Next = Align(offset + length);
        return offset;
    }

    /// <summary>Pre-sizes the file so concurrent positional writes don't contend on extending it.</summary>
    public void Reserve(long length)
    {
        if (length > Stream.Length)
        {
            Stream.SetLength(length);
        }
    }

    public void Write(ReadOnlySpan<byte> bytes, long offset) => RandomAccess.Write(Handle, bytes, offset);

    /// <summary>Places a section and fills it.</summary>
    public void Add<T>(SectionType type, ReadOnlySpan<T> records) where T : unmanaged =>
        Write(MemoryMarshal.AsBytes(records), Place(type, sizeof(T), records.Length));

    /// <summary>Maps the placed sections for reading and writing, instead of writing to the file. Returns its first byte,
    /// valid until commit.</summary>
    public byte* Map()
    {
        if (_stream is not null)
        {
            throw new InvalidOperationException("The slab is already mapped or written to.");
        }
        _stream = Create(reserve: End);
        _stream.SetLength(End);
        _map = MemoryMappedFile.CreateFromFile(_stream, null, End, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        _view = _map.CreateViewAccessor(0, End, MemoryMappedFileAccess.ReadWrite);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        return pointer;
    }

    public void Commit(SlabKind kind, uint version)
    {
        if (_sections.Count != _sectionCount)
        {
            throw new InvalidOperationException($"The slab placed {_sections.Count} sections, not {_sectionCount}.");
        }
        _view?.Flush();
        Unmap();
        var header = new byte[ContainerFormat.HeaderSize + _sectionCount * ContainerFormat.SectionEntrySize];
        ContainerFormat.Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), ContainerFormat.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)kind);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), version);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)_sectionCount);
        for (int i = 0; i < _sectionCount; i++)
        {
            Span<byte> entry = header.AsSpan(ContainerFormat.HeaderSize + i * ContainerFormat.SectionEntrySize);
            BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)_sections[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], _sections[i].RecordSize);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], (ulong)_sections[i].Offset);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[16..], (ulong)_sections[i].Length);
        }
        Write(header, 0);
        Stream.SetLength(End);
        Stream.Flush(flushToDisk: true);
        Stream.Dispose();
        File.Move(_temp, _path, overwrite: true);
        _committed = true;
    }

    public void Dispose()
    {
        Unmap();
        _stream?.Dispose();
        if (!_committed)
        {
            try { File.Delete(_temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private FileStream Stream => _stream ??= Create(reserve: 0);

    // Space for mapped writes is reserved here, where a full disk is an IOException. Found later, by a write through the
    // mapping, it kills the process on Linux and loses the data on macOS.
    private FileStream Create(long reserve) => new(_temp, new FileStreamOptions
    {
        Mode = FileMode.CreateNew,
        Access = FileAccess.ReadWrite,
        Share = FileShare.None,
        BufferSize = 0,
        PreallocationSize = reserve,
    });

    private long End => _sections.Count == 0 ? ContainerFormat.HeaderSize : _sections[^1].Offset + _sections[^1].Length;

    private void Unmap()
    {
        if (_view is not null)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.SafeMemoryMappedViewHandle.Dispose(); // first, as disposing a view that's still mapped writes it to disk
            _view.Dispose();
            _view = null;
        }
        _map?.Dispose();
        _map = null;
    }

    private static long Align(long n) => (n + ContainerFormat.Alignment - 1) & ~((long)ContainerFormat.Alignment - 1);
}
