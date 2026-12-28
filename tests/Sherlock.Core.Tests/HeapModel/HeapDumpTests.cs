using System;
using System.IO;
using Sherlock.Core.Tests.Common;
using Sherlock.Heap;
using Xunit;

namespace Sherlock.Core.Tests.HeapModel;

[Collection(TargetDumpCollection.Name)]
public sealed class HeapDumpTests(TargetDump dump) : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    // current -> releases/1, where latest.dmp has a relative target: resolving that against "current" as text would lead
    // to another folder.
    [Fact]
    public void OpensADumpThroughSymbolicLinks()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating a link needs a privilege on Windows.");
        string release = Directory.CreateDirectory(Path.Combine(_tmp.Path, "releases", "1")).FullName;
        File.CreateSymbolicLink(Path.Combine(release, "latest.dmp"), Path.GetRelativePath(release, dump.Path));
        Directory.CreateSymbolicLink(Path.Combine(_tmp.Path, "current"), Path.Combine("releases", "1"));

        using HeapDump heap = HeapDump.Open(Path.Combine(_tmp.Path, "current", "latest.dmp"), new HeapDumpOptions { CacheDirectory = _tmp.Path });

        Assert.Equal(new FileInfo(dump.Path).Length, heap.Info.FileSizeBytes);
        Assert.NotEmpty(heap.Histogram);
        Assert.NotEqual(0, heap.Dominators.ObjectCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a dump, though long enough to hold a header")]
    public void SaysWhenAFileIsNotADump(string content)
    {
        string path = _tmp.File(".dmp");
        File.WriteAllText(path, content);

        Assert.Contains(path, Assert.Throws<DumpAnalysisException>(() => HeapDump.Open(path)).Message);
    }

    // It may be a good dump that's still being written, so the caller can try again.
    [Fact]
    public void AFileInUseIsNotABadDump()
    {
        string path = _tmp.File(".dmp");
        using var writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

        Assert.Throws<IOException>(() => HeapDump.Open(path));
    }

    // A query that isn't guarded reads unmapped memory, which kills the test process rather than failing the test.
    [Fact]
    public void EveryQueryThrowsOnceTheDumpIsDisposed()
    {
        HeapDump heap = dump.Open();
        DominatorTree tree = heap.Dominators;
        ulong address = tree.TopDominators(1)[0].Address;
        ObjectValue value = heap.InspectValue(address);
        _ = heap.Histogram;
        heap.Dispose();

        Action[] queries =
        [
            () => _ = heap.Runtime,
            () => _ = heap.Info,
            () => _ = heap.Modules,
            () => _ = heap.Segments,
            () => _ = heap.Generations,
            () => _ = heap.Threads,
            () => _ = heap.Exceptions,
            () => _ = heap.Finalizers,
            () => _ = heap.Histogram,
            () => _ = heap.Dominators,
            () => heap.Roots(address),
            () => heap.Instances("Node"),
            () => heap.SizeDistribution("Node"),
            () => heap.DuplicateStrings(),
            () => heap.EventHandlerLeaks(),
            () => heap.Inspect(address),
            () => heap.InspectValue(address),
            () => heap.InspectChildren(value),
            () => _ = tree.ObjectCount,
            () => _ = tree.TotalReachableBytes,
            () => tree.TopDominators(1),
            () => tree.Find(address),
            () => tree.ImmediateChildren(address, 1),
            () => tree.BuildGraph(1),
            () => tree.RetainedByType(),
            () => tree.SimilarRetention("Node"),
            () => tree.SimilarRetention("Missing.Type"),
            () => tree.RetentionPath(address),
        ];

        Assert.All(queries, query => Assert.Throws<ObjectDisposedException>(query));
    }
}
