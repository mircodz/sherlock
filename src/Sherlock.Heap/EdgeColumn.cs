using System;
using System.Buffers;
using Sherlock.Storage;

namespace Sherlock.Heap;

/// <summary>A long-indexed edge column: one mapped section for a loaded graph, or one array for a small graph made in
/// memory, as in tests.</summary>
internal sealed class EdgeColumn
{
    private readonly Column<int>? _mapped;
    private readonly ReadOnlyMemory<int> _memory;

    /// <summary>Edges read from a mapped section, which the graph keeps open.</summary>
    public EdgeColumn(Column<int> mapped) => _mapped = mapped;

    public EdgeColumn(ReadOnlyMemory<int> edges) => _memory = edges;

    /// <summary><paramref name="length"/> edges at <paramref name="start"/>, without copying.</summary>
    public ReadOnlySpan<int> Slice(long start, int length) =>
        _mapped is { } mapped ? mapped.Slice(start, length) : _memory.Span.Slice(checked((int)start), length);

    /// <summary>The first edge, for walks over every row; valid while <paramref name="pin"/> is held and the graph is
    /// open.</summary>
    public unsafe int* Pin(out MemoryHandle pin)
    {
        if (_mapped is { } mapped)
        {
            pin = default;
            return mapped.Pointer;
        }
        pin = _memory.Pin();
        return (int*)pin.Pointer;
    }
}
