using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Sherlock.Core.Collection;
using Sherlock.Core.Profiling;
using Sherlock.Heap;
using Xunit;

namespace Sherlock.Core.Tests.Collection;

public sealed class AllocationSamplerTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("sherlock-sampler-test-").FullName;

    [Fact]
    public void ParseMethodFrameSplitsNamespaceTypeMethodAndParameters()
    {
        Guid mvid = Guid.NewGuid();
        MethodFrame frame = AllocationSampler.ParseMethodFrame(
            "App.Services.OrderService.Create(System.Int32, System.String)", "App.dll", mvid, 1);

        Assert.Equal("App.Services", frame.Namespace);
        Assert.Equal("OrderService", frame.Type);
        Assert.Equal("Create", frame.Name);
        Assert.Equal("(System.Int32, System.String)", frame.Parameters);
        Assert.Equal("OrderService.Create(System.Int32, System.String)", frame.Label);
    }

    [Fact]
    public void ParseMethodFrameHandlesConstructorsAndGenerics()
    {
        Guid mvid = Guid.NewGuid();
        MethodFrame ctor = AllocationSampler.ParseMethodFrame("App.Order..ctor(int)", "App.dll", mvid, 1);
        Assert.Equal("App", ctor.Namespace);
        Assert.Equal("Order", ctor.Type);
        Assert.Equal(".ctor", ctor.Name);
        Assert.Equal("(int)", ctor.Parameters);

        MethodFrame generic = AllocationSampler.ParseMethodFrame(
            "System.Collections.Generic.List`1[System.Byte[]].AddWithResize(System.Byte[])", "CoreLib.dll", mvid, 2);
        Assert.Equal("System.Collections.Generic", generic.Namespace);
        Assert.Equal("List`1[System.Byte[]]", generic.Type);
        Assert.Equal("AddWithResize", generic.Name);
        Assert.Equal("(System.Byte[])", generic.Parameters);
    }

    [Fact]
    public void SamplesLiveAllocationsAndWritesValidProvenanceSlab()
    {
        AllocationSampler sampler;
        try
        {
            sampler = AllocationSampler.Start(Environment.ProcessId);
        }
        catch (DumpAnalysisException ex) when (ex.Message.Contains("108", StringComparison.Ordinal) || ex.Message.Contains("socket", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip($"Diagnostics socket unavailable (TMPDIR may be too long): {ex.Message}");
            return;
        }

        string slabPath = Path.Combine(_tempDir, "sampled.slab");
        using (sampler)
        {
            AllocateSampledPayload();
            Thread.Sleep(200);
            sampler.Stop();
            sampler.WriteSnapshot(slabPath);
        }

        AllocationProfile profile = AllocationProfileReader.Read(slabPath);
        Assert.NotEmpty(profile.Sites);
        Assert.True(profile.TotalAllocBytes > 0);
        Assert.Contains(profile.Sites, site => site.TypeName == "System.Byte[]");
        Assert.Contains(profile.Sites, site => site.Frames.Any(f => f.Name.Contains(nameof(AllocateSampledPayload), StringComparison.Ordinal)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateSampledPayload()
    {
        var keep = new List<byte[]>(256);
        for (int i = 0; i < 256; i++)
        {
            keep.Add(new byte[32_768]);
        }
        GC.KeepAlive(keep);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }
}
