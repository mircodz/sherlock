using System;
using System.Threading;
using Sherlock.Core.Tests.Common;
using Sherlock.Heap;
using Sherlock.Heap.Analysis;
using Xunit;

namespace Sherlock.Core.Tests.HeapModel;

public sealed class DominatorTreeStoreTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly string _path;

    public DominatorTreeStoreTests() => _path = _tmp.File();

    public void Dispose() => _tmp.Dispose();

    // A diamond graph: root->A; A->B,C; B->D; C->D.
    private static HeapGraph DiamondGraph()
    {
        ulong[] addresses = [0x1000, 0x2000, 0x3000, 0x4000];
        uint[] sizes = [10, 20, 30, 40];
        int[] offsets = [0, 2, 3, 4, 4, 5];
        int[] edges = [1, 2, 3, 3, 0];
        return TestGraph.Create(addresses, sizes, offsets, edges);
    }

    private DominatorTree Compute(HeapGraph g)
    {
        using InboundIndex inbound = InboundIndex.Open(g, _tmp.File(), CancellationToken.None);
        return DominatorAnalyzer.Compute(g, inbound, _path, CancellationToken.None);
    }

    [Fact]
    public void ReopensTheTreeItWrote()
    {
        HeapGraph g = DiamondGraph();
        DominatorTree computed = Compute(g);

        DominatorTree loaded = DominatorTreeStore.Load(_path, g)!;

        Assert.Equal(computed.ObjectCount, loaded.ObjectCount);
        Assert.Equal(computed.TotalReachableBytes, loaded.TotalReachableBytes);
        Assert.Equal(computed.TopDominators(10), loaded.TopDominators(10));
        Assert.Equal(computed.ImmediateChildren(0x1000, 10), loaded.ImmediateChildren(0x1000, 10));
        computed.Dispose();
        loaded.Dispose();
    }

    [Fact]
    public void Load_RejectsATreeOfAnotherGraph()
    {
        Compute(DiamondGraph()).Dispose();

        Assert.Null(DominatorTreeStore.Load(_path, DiamondGraph()));
    }

    [Fact]
    public void AGraphKeepsItsIdWhenSavedAndLoaded()
    {
        HeapGraph g = DiamondGraph();
        string graphPath = _path + ".graph";
        TestGraph.Save(graphPath, g);
        using HeapGraph loaded = HeapGraphStore.Load(graphPath)!;

        Assert.Equal(g.Id, loaded.Id);
        Assert.NotEqual(g.Id, DiamondGraph().Id);
    }

    [Fact]
    public void RetainedByTypeGroupsDistributedHoldersWithoutDoubleCountingNestedTypes()
    {
        // root -> Node0 (10) -> Node1 (10) -> Byte[] (100)
        // root -> SessionA (20) -> PayloadA (50)
        // root -> SessionB (20) -> PayloadB (50)
        ulong[] addresses = [0x1000, 0x2000, 0x3000, 0x4000, 0x5000, 0x6000, 0x7000];
        uint[] sizes = [10, 10, 100, 20, 50, 20, 50];
        int[] offsets = [0, 1, 2, 2, 3, 3, 4, 4, 7];
        int[] edges = [1, 2, 4, 6, 0, 3, 5];
        int[] typeIds = [0, 0, 1, 2, 3, 2, 3];
        string[] typeNames = ["App.Node", "System.Byte[]", "App.Session", "App.Payload"];
        var g = TestGraph.Create(addresses, sizes, offsets, edges, typeIds, typeNames);

        DominatorTree tree = GraphAnalysis.Dominators(g);
        var byType = tree.RetainedByType();

        // Session: 2 instances, 40 own, 140 retained (70 + 70)
        // Node: 2 nested instances, 20 own, 120 retained (NOT 120 + 110 = 230!)
        // Byte[]: 1 instance, 100 own, 100 retained
        // Payload: 2 instances, 100 own, 100 retained
        Assert.Equal("App.Session", byType[0].TypeName);
        Assert.Equal(2, byType[0].Count);
        Assert.Equal(40UL, byType[0].OwnSize);
        Assert.Equal(140UL, byType[0].RetainedSize);

        Assert.Equal("App.Node", byType[1].TypeName);
        Assert.Equal(2, byType[1].Count);
        Assert.Equal(20UL, byType[1].OwnSize);
        Assert.Equal(120UL, byType[1].RetainedSize);

        var retention = tree.SimilarRetention("App.Payload");
        Assert.Single(retention);
        Assert.Equal("App.Session", retention[0].TypeName);
        Assert.Equal(2, retention[0].ObjectCount);
        Assert.Equal(100UL, retention[0].RetainedBytes);

        var buckets = g.SizeDistribution("App.Payload");
        Assert.Equal(7, buckets.Count);
        Assert.Equal(2, buckets[1].Count); // 50 B falls in 33–64 B
        Assert.Equal(100UL, buckets[1].TotalBytes);
    }

    // Two assemblies or load contexts can each define a type of one name; together they're one row, nested or not.
    [Fact]
    public void RetainedByTypeSeesNestingAcrossTypesSharingAName()
    {
        // root -> Node (10) -> the other Node (20)
        HeapGraph g = TestGraph.Create([0x1000, 0x2000], [10, 20], [0, 1, 1, 2], [1, 0], [0, 1], ["App.Node", "App.Node"]);

        DominatorTypeStat row = Assert.Single(GraphAnalysis.Dominators(g).RetainedByType());

        Assert.Equal(new DominatorTypeStat("App.Node", Count: 2, OwnSize: 30, RetainedSize: 30), row);
    }
}
