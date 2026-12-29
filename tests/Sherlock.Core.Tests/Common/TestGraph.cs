using System;
using System.Linq;
using Microsoft.Diagnostics.Runtime;
using Sherlock.Heap;
using Sherlock.Storage;

namespace Sherlock.Core.Tests.Common;

/// <summary>Small heap graphs made in memory, and saved as the graph builder writes them.</summary>
internal static class TestGraph
{
    /// <summary>A graph whose GC roots are the synthetic root's successors. Without types, every object is of one unknown
    /// type.</summary>
    public static HeapGraph Create(ulong[] addresses, uint[] sizes, int[] offsets, int[] edges, int[]? typeIds = null, string[]? typeNames = null,
        ulong freeBytes = 0, long freeCount = 0)
    {
        HeapRootRecord[] roots = [.. edges[offsets[^2]..offsets[^1]].Select(id => new HeapRootRecord(id, 0, ClrRootKind.None, false, false))];
        return new HeapGraph(Guid.NewGuid(), addresses, sizes, default, Array.ConvertAll(offsets, offset => (long)offset), new EdgeColumn(edges),
            typeIds ?? new int[addresses.Length], typeNames ?? ["<unknown>"], freeBytes, freeCount, roots);
    }

    public static int[] Edges(HeapGraph graph) => graph.Edges.Slice(0, (int)graph.Offsets.Span[^1]).ToArray();

    public static void Save(string path, HeapGraph graph, string? dump = null)
    {
        (long length, long modified) = dump is null ? (0, 0) : HeapGraphStore.SourceStamp(dump);
        (byte[] strings, TypeRecord[] types) = HeapGraphStore.EncodeNames(graph.TypeNames);
        var writer = new ContainerWriter(SlabKind.Graph, HeapGraphStore.Version);
        writer.AddRecords<GraphMeta>(SectionType.GraphMeta, [new GraphMeta(graph.Id, graph.FreeBytes, graph.FreeCount, length, modified)]);
        writer.AddRecords(SectionType.GraphAddresses, graph.Addresses.Span);
        writer.AddRecords(SectionType.GraphSizes, graph.Sizes.Span);
        writer.AddRecords(SectionType.GraphLargeSizes, graph.LargeSizes.Span);
        writer.AddRecords(SectionType.GraphTypeIds, graph.TypeIds.Span);
        writer.AddBytes(SectionType.Strings, strings);
        writer.AddRecords<TypeRecord>(SectionType.Types, types);
        writer.AddRecords(SectionType.GraphOffsets, graph.Offsets.Span);
        writer.AddRecords<int>(SectionType.GraphEdges, Edges(graph));
        writer.AddRecords(SectionType.GraphRoots, graph.Roots.Span);
        writer.Save(path);
    }
}
