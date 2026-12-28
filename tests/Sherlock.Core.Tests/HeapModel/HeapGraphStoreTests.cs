using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Runtime;
using Sherlock.Core.Tests.Common;
using Sherlock.Heap;
using Sherlock.Storage;
using Xunit;

namespace Sherlock.Core.Tests.HeapModel;

public sealed class HeapGraphStoreTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly string _path;

    public HeapGraphStoreTests() => _path = _tmp.File();

    public void Dispose() => _tmp.Dispose();

    // Diamond: root -> 0; 0 -> 1,2; 1 -> 3; 2 -> 3.
    private static HeapGraph SampleGraph()
    {
        ulong[] addresses = [0x1000, 0x2000, 0x3000, 0x4000];
        uint[] sizes = [16, 24, 24, 48];
        int[] offsets = [0, 2, 3, 4, 4, 5];
        int[] edges = [1, 2, 3, 3, 0];
        return TestGraph.Create(addresses, sizes, offsets, edges);
    }

    [Fact]
    public void RoundTrips_StructurallyIdentical()
    {
        HeapGraph original = SampleGraph();
        TestGraph.Save(_path, original);
        HeapGraph? loaded = HeapGraphStore.Load(_path);

        Assert.NotNull(loaded);
        Assert.Equal(original.Addresses.ToArray(), loaded!.Addresses.ToArray());
        Assert.Equal(original.Sizes.ToArray(), loaded.Sizes.ToArray());
        Assert.Equal(original.Offsets.ToArray(), loaded.Offsets.ToArray());
        Assert.Equal(TestGraph.Edges(original), TestGraph.Edges(loaded));
        Assert.Equal(original.ObjectCount, loaded.ObjectCount);
        Assert.Equal(original.Root, loaded.Root);
        Assert.Equal(original.NodeCount, loaded.NodeCount);
    }

    [Fact]
    public void RoundTrips_SuccessorsPreserved()
    {
        TestGraph.Save(_path, SampleGraph());
        HeapGraph loaded = HeapGraphStore.Load(_path)!;

        Assert.Equal([1, 2], loaded.Successors(0).ToArray());
        Assert.Equal([3], loaded.Successors(1).ToArray());
        Assert.Equal([3], loaded.Successors(2).ToArray());
        Assert.Equal([], loaded.Successors(3).ToArray());
        Assert.Equal([0], loaded.Successors(loaded.Root).ToArray()); // synthetic root -> GC roots
    }

    [Fact]
    public void LoadedColumnsStayInTheMapping()
    {
        TestGraph.Save(_path, SampleGraph());
        using HeapGraph loaded = HeapGraphStore.Load(_path)!;

        Assert.True(MemoryMarshal.TryGetMemoryManager(loaded.Addresses, out PointerMemory<ulong>? _));
        Assert.True(MemoryMarshal.TryGetMemoryManager(loaded.Sizes, out PointerMemory<uint>? _));
        Assert.True(MemoryMarshal.TryGetMemoryManager(loaded.Offsets, out PointerMemory<long>? _));
        Assert.True(MemoryMarshal.TryGetMemoryManager(loaded.Roots, out PointerMemory<HeapRootRecord>? _));
    }

    [Fact]
    public void RecordsHaveNoPadding()
    {
        Assert.Equal(16, Unsafe.SizeOf<HeapRootRecord>());
        Assert.Equal(16, Unsafe.SizeOf<LargeSize>());
        Assert.Equal(48, Unsafe.SizeOf<GraphMeta>());
    }

    [Fact]
    public void ObjectsOfFourGigabytesOrMoreKeepTheirSize()
    {
        const ulong large = 6UL << 30;
        ulong[] addresses = [0x1000, 0x2000];
        uint[] sizes = [24, uint.MaxValue];
        long[] offsets = [0, 0, 0, 0];
        var graph = new HeapGraph(Guid.NewGuid(), addresses, sizes, new LargeSize[] { new(1, large) }, offsets,
            new EdgeColumn(Array.Empty<int>()), new[] { 0, 1 }, ["App.Small", "System.Int64[]"], 0, 0, Array.Empty<HeapRootRecord>());

        TestGraph.Save(_path, graph);
        using HeapGraph loaded = HeapGraphStore.Load(_path)!;

        Assert.Equal(24UL, loaded.SizeOf(0));
        Assert.Equal(large, loaded.SizeOf(1));
        Assert.Equal(large, loaded.Histogram().Single(h => h.TypeName == "System.Int64[]").TotalSize);
        InstanceListing listing = loaded.ListInstances(".", 1);
        Assert.Equal(large, Assert.Single(listing.Instances).Size);
        Assert.Equal(large + 24, listing.TotalMatchedSize);
    }

    [Fact]
    public void RejectsALargeObjectTheSizeColumnDoesNotMark()
    {
        Assert.Throws<ArgumentException>(() => new HeapGraph(Guid.NewGuid(), new ulong[] { 0x1000 }, new uint[] { 24 },
            new LargeSize[] { new(0, 6UL << 30) }, new long[] { 0, 0, 0 }, new EdgeColumn(Array.Empty<int>()), new[] { 0 },
            ["App.Small"], 0, 0, Array.Empty<HeapRootRecord>()));
    }

    [Fact]
    public void RoundTripsEveryRootRecord()
    {
        HeapGraph graph = SampleGraph();
        HeapRootRecord[] roots =
        [
            new(0, 0xabc, ClrRootKind.Stack, true, false),
            new(0, 0xdef, ClrRootKind.PinnedHandle, false, true),
        ];
        var original = new HeapGraph(Guid.NewGuid(), graph.Addresses, graph.Sizes, default, graph.Offsets, graph.Edges,
            graph.TypeIds, graph.TypeNames, 0, 0, roots);

        TestGraph.Save(_path, original);
        using HeapGraph loaded = HeapGraphStore.Load(_path)!;

        Assert.Equal(2, loaded.Roots.Length);
        Assert.Equal(ClrRootKind.Stack, loaded.Roots.Span[0].Kind);
        Assert.True(loaded.Roots.Span[0].IsInterior);
        Assert.Equal(0xdefUL, loaded.Roots.Span[1].Address);
        Assert.True(loaded.Roots.Span[1].IsPinned);
    }

    [Fact]
    public void RoundTrips_AddressLookupPreserved()
    {
        TestGraph.Save(_path, SampleGraph());
        HeapGraph loaded = HeapGraphStore.Load(_path)!;

        Assert.Equal(0, loaded.IndexOf(0x1000));
        Assert.Equal(3, loaded.IndexOf(0x4000));
        Assert.Equal(-1, loaded.IndexOf(0x1500)); // between objects
        Assert.Equal(-1, loaded.IndexOf(0x9999)); // past the end
    }

    [Fact]
    public void LoadedGraph_IsMmapBacked_StaysValidUntilDisposed()
    {
        // Edge chunks borrow the slab mapping; the graph owns its lifetime.
        TestGraph.Save(_path, SampleGraphWithTypes());
        HeapGraph loaded = HeapGraphStore.Load(_path)!;

        Assert.Equal([0x1000, 0x2000, 0x3000, 0x4000], loaded.Addresses.ToArray());
        Assert.Equal([1, 2], loaded.Successors(0).ToArray());
        Assert.Equal("System.String", loaded.TypeNameOf(0));

        loaded.Dispose();
        Assert.Throws<ObjectDisposedException>(() => loaded.Successors(0));
        File.Delete(_path); // mapping released, so the file is deletable
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void EmptyGraph_RoundTrips()
    {
        // No objects: Offsets is [root_start, end] = [0, 0], no edges.
        var empty = TestGraph.Create([], [], [0, 0], []);
        TestGraph.Save(_path, empty);
        HeapGraph loaded = HeapGraphStore.Load(_path)!;

        Assert.Equal(0, loaded.ObjectCount);
        Assert.True(loaded.Addresses.IsEmpty);
        Assert.Empty(TestGraph.Edges(loaded));
    }

    [Fact]
    public void MissingFile_ReturnsNullOrThrows()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"nonexistent-{Guid.NewGuid():n}.slab");
        Assert.ThrowsAny<Exception>(() => HeapGraphStore.Load(missing));
    }

    // A graph with the optional type column: object type ids + a name table.
    private static HeapGraph SampleGraphWithTypes()
    {
        ulong[] addresses = [0x1000, 0x2000, 0x3000, 0x4000];
        uint[] sizes = [16, 24, 24, 48];
        int[] offsets = [0, 2, 3, 4, 4, 5];
        int[] edges = [1, 2, 3, 3, 0];
        int[] typeIds = [0, 1, 1, 2];               // obj0=String, obj1/2=Node, obj3=Byte[]
        string[] typeNames = ["System.String", "MyApp.Node", "System.Byte[]"];
        return TestGraph.Create(addresses, sizes, offsets, edges, typeIds, typeNames);
    }

    [Fact]
    public void RoundTrips_TypeColumnPreserved()
    {
        TestGraph.Save(_path, SampleGraphWithTypes());
        HeapGraph loaded = HeapGraphStore.Load(_path)!;

        Assert.Equal([0, 1, 1, 2], loaded.TypeIds.ToArray());
        Assert.Equal(["System.String", "MyApp.Node", "System.Byte[]"], loaded.TypeNames);
        Assert.Equal("System.String", loaded.TypeNameOf(0));
        Assert.Equal("MyApp.Node", loaded.TypeNameOf(1));
        Assert.Equal("System.Byte[]", loaded.TypeNameOf(3));
    }

    [Fact]
    public void GraphBuiltWithoutTypesHasOneUnknownType()
    {
        TestGraph.Save(_path, SampleGraph());
        HeapGraph loaded = HeapGraphStore.Load(_path)!;

        Assert.Equal(["<unknown>"], loaded.TypeNames);
        Assert.Equal("<unknown>", loaded.TypeNameOf(3));
    }

    [Fact]
    public void Histogram_FromTypeColumn_IsCorrect()
    {
        HeapGraph g = SampleGraphWithTypes();
        var byName = g.Histogram().ToDictionary(h => h.TypeName);
        Assert.Equal((1L, 16u), (byName["System.String"].Count, byName["System.String"].TotalSize));
        Assert.Equal((2L, 48u), (byName["MyApp.Node"].Count, byName["MyApp.Node"].TotalSize)); // 24+24
        Assert.Equal((1L, 48u), (byName["System.Byte[]"].Count, byName["System.Byte[]"].TotalSize));
    }

    [Fact]
    public void Histogram_CountsUntypedObjectsAsUnknown()
    {
        Assert.Equal(new HeapTypeStat("<unknown>", 4, 112), Assert.Single(SampleGraph().Histogram()));
    }

    // Two assemblies or load contexts can each define a type of one name, and each gets a type id of its own.
    [Fact]
    public void Histogram_ListsTypesSharingANameOnce()
    {
        using HeapGraph g = TestGraph.Create([0x1000, 0x2000, 0x3000], [16, 24, 100], new int[5], [], [0, 1, 2], ["App.Order", "App.Order", "App.Cart"]);

        Assert.Equal([new HeapTypeStat("App.Cart", 1, 100), new HeapTypeStat("App.Order", 2, 40)], g.Histogram());
    }

    [Fact]
    public void FreeBytes_RoundTripAndSyntheticFreeRow()
    {
        // The doctor's fragmentation check relies on the synthetic Free row.
        ulong[] addresses = [0x1000, 0x2000];
        uint[] sizes = [16, 24];
        int[] offsets = [0, 0, 0, 0];
        int[] edges = [];
        var g = TestGraph.Create(addresses, sizes, offsets, edges, [0, 0], ["MyApp.Node"],
            freeBytes: 4096, freeCount: 7);

        TestGraph.Save(_path, g);
        HeapGraph loaded = HeapGraphStore.Load(_path)!;
        Assert.Equal(4096u, loaded.FreeBytes);
        Assert.Equal(7L, loaded.FreeCount);

        HeapTypeStat free = loaded.Histogram().Single(h => h.TypeName == "Free");
        Assert.Equal(7L, free.Count);
        Assert.Equal(4096u, free.TotalSize);
    }

    [Fact]
    public void Constructor_RejectsMismatchedTypeArrays()
    {
        ulong[] addr = [0x1000, 0x2000];
        uint[] sizes = [8, 8];
        int[] offsets = [0, 0, 0, 0];
        int[] edges = [];
        // typeIds length must equal object count.
        Assert.Throws<ArgumentException>(() => TestGraph.Create(addr, sizes, offsets, edges, [0], ["T"]));
    }

    [Fact]
    public void LoadRejectsCacheFromAChangedDump()
    {
        string dump = _tmp.File(".dmp");
        File.WriteAllBytes(dump, [1, 2, 3]);
        TestGraph.Save(_path, SampleGraph(), dump);
        Assert.NotNull(HeapGraphStore.Load(_path, dump));

        File.WriteAllBytes(dump, [1, 2, 3, 4]);

        Assert.Null(HeapGraphStore.Load(_path, dump));
    }

    [Fact]
    public void LoadRejectsCacheWhenTheDumpBehindALinkChanges()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating a link needs a privilege on Windows.");
        string dump = _tmp.File(".dmp");
        File.WriteAllBytes(dump, [1, 2, 3]);
        string link = File.CreateSymbolicLink(_tmp.File(".dmp"), dump).FullName;
        TestGraph.Save(_path, SampleGraph(), link);
        Assert.NotNull(HeapGraphStore.Load(_path, link));

        File.WriteAllBytes(dump, [1, 2, 3, 4]);

        Assert.Null(HeapGraphStore.Load(_path, link));
    }
}
