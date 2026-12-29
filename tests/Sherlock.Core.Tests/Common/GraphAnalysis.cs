using System.Collections.Generic;
using System.Threading;
using Sherlock.Heap;
using Sherlock.Heap.Analysis;

namespace Sherlock.Core.Tests.Common;

/// <summary>Runs the on-disk analyses over a small in-memory graph, in a temporary directory.</summary>
internal static class GraphAnalysis
{
    public static IReadOnlyList<GcRootPath> Roots(HeapGraph graph, ulong address)
    {
        using var tmp = new TempDir();
        using InboundIndex inbound = InboundIndex.Open(graph, tmp.File(), CancellationToken.None);
        return RootAnalyzer.Find(graph, inbound, tmp.Path, address, CancellationToken.None);
    }

    /// <summary>The graph's dominator tree, copied into memory.</summary>
    public static DominatorTree Dominators(HeapGraph graph)
    {
        using var tmp = new TempDir();
        using InboundIndex inbound = InboundIndex.Open(graph, tmp.File(), CancellationToken.None);
        DominatorTree tree = DominatorAnalyzer.Compute(graph, inbound, tmp.File(), CancellationToken.None);
        DominatorAnalyzer.DominatorResult mapped = tree.Result;
        var result = new DominatorAnalyzer.DominatorResult(mapped.Idom.ToArray(), mapped.Retained.ToArray(), mapped.ChildOffsets.ToArray(), mapped.Children.ToArray());
        tree.Dispose();
        return new DominatorTree(graph, result);
    }
}
