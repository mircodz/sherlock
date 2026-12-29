using System;
using System.IO;
using System.Runtime.InteropServices;
using Sherlock.Core.Tests.Common;
using Sherlock.Storage;
using Xunit;

namespace Sherlock.Core.Tests.Storage;

public sealed unsafe class SlabBuilderTests : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    [Fact]
    public void WritesSectionsInPlace()
    {
        string path = _tmp.File();
        using (var slab = new SlabBuilder(path, sectionCount: 2))
        {
            slab.Add<Guid>(SectionType.DomMeta, [Guid.Empty]);
            long idom = slab.Place(SectionType.DomIdom, sizeof(int), 3);
            slab.Write(MemoryMarshal.AsBytes<int>([8, 9]), idom + sizeof(int));
            slab.Write(MemoryMarshal.AsBytes<int>([7]), idom);
            Assert.False(File.Exists(path));
            slab.Commit(SlabKind.Dominators, 9);
        }

        using SlabFile written = SlabFile.Open(path, SlabKind.Dominators, 9);
        Assert.Equal(Guid.Empty, written.GetColumn<Guid>(SectionType.DomMeta)[0]);
        Assert.Equal([7, 8, 9], written.GetColumn<int>(SectionType.DomIdom).AsMemory().ToArray());
        Assert.Equal([path], Directory.GetFiles(_tmp.Path));
    }

    [Fact]
    public void WritesSectionsThroughTheMapping()
    {
        string path = _tmp.File();
        using (var slab = new SlabBuilder(path, sectionCount: 2))
        {
            long idom = slab.Place(SectionType.DomIdom, sizeof(int), 5000);
            slab.Place(SectionType.DomChildren, sizeof(int), 0);
            var ids = new Span<int>(slab.Map() + idom, 5000);
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = i * 7;
            }
            Assert.False(File.Exists(path));
            slab.Commit(SlabKind.Dominators, 9);
        }

        using SlabFile written = SlabFile.Open(path, SlabKind.Dominators, 9);
        Column<int> column = written.GetColumn<int>(SectionType.DomIdom);
        Assert.Equal(5000, column.Length);
        Assert.Equal(4999 * 7, column[4999]);
        Assert.Equal(0, written.GetColumn<int>(SectionType.DomChildren).Length);
        Assert.Equal([path], Directory.GetFiles(_tmp.Path));
    }

    [Fact]
    public void AnUncommittedSlabLeavesNothing()
    {
        string path = _tmp.File();
        using (var slab = new SlabBuilder(path, sectionCount: 1))
        {
            slab.Place(SectionType.DomIdom, sizeof(int), 10);
            slab.Map()[0] = 1;
        }

        Assert.Empty(Directory.GetFiles(_tmp.Path));
    }

    [Fact]
    public void RefusesToPublishMissingSections()
    {
        using var slab = new SlabBuilder(_tmp.File(), sectionCount: 2);
        slab.Place(SectionType.DomIdom, sizeof(int), 1);

        Assert.Throws<InvalidOperationException>(() => slab.Commit(SlabKind.Dominators, 1));
    }
}
