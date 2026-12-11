using System;
using System.Collections.Generic;
using Sherlock.CLI.Tui;
using Sherlock.Core.Profiling;
using Sherlock.Heap;
using Xunit;

namespace Sherlock.CLI.Tests;

public sealed class DiffViewTests
{
    [Fact]
    public void ComputeFindsGrowthShrinkageAndNewTypesSortedByDeltaBytes()
    {
        IReadOnlyList<HeapTypeStat> baseline =
        [
            new("System.String", 100, 10_000),
            new("App.Cache", 10, 5_000),
            new("App.Temp", 50, 2_000),
            new("App.Steady", 5, 500),
        ];
        IReadOnlyList<HeapTypeStat> target =
        [
            new("System.String", 250, 30_000),
            new("App.Cache", 10, 5_000),
            new("App.Temp", 10, 400),
            new("App.Steady", 5, 500),
            new("App.NewLeak", 20, 4_000),
        ];

        List<TypeDiffRow> rows = DiffView.Compute(baseline, target);

        Assert.Equal(3, rows.Count);
        Assert.Equal("System.String", rows[0].TypeName);
        Assert.Equal(20_000, rows[0].DeltaBytes);
        Assert.Equal(150, rows[0].DeltaCount);
        Assert.False(rows[0].IsNew);

        Assert.Equal("App.NewLeak", rows[1].TypeName);
        Assert.Equal(4_000, rows[1].DeltaBytes);
        Assert.Equal(20, rows[1].DeltaCount);
        Assert.True(rows[1].IsNew);

        Assert.Equal("App.Temp", rows[2].TypeName);
        Assert.Equal(-1_600, rows[2].DeltaBytes);
        Assert.Equal(-40, rows[2].DeltaCount);
        Assert.False(rows[2].IsNew);
    }

    [Fact]
    public void AllocationProfileDiffSubtractsMatchingSitesAndKeepsNewOnes()
    {
        Guid mvid = Guid.NewGuid();
        var frameA = new MethodFrame(mvid, "App.dll", 1, "App", "Worker", "Run", "", "()", "()", "void", "void", null);
        var frameB = new MethodFrame(mvid, "App.dll", 2, "App", "Worker", "Parse", "", "()", "()", "void", "void", null);

        var baseline = new AllocationProfile(
        [
            new AllocationSite([frameA], "System.String", AllocBytes: 1_000, AllocCount: 10, SurvivedBytes: 400, SurvivedCount: 4),
            new AllocationSite([frameA], "App.Steady", AllocBytes: 500, AllocCount: 5, SurvivedBytes: 500, SurvivedCount: 5),
        ]);
        var target = new AllocationProfile(
        [
            new AllocationSite([frameA], "System.String", AllocBytes: 3_500, AllocCount: 35, SurvivedBytes: 900, SurvivedCount: 9),
            new AllocationSite([frameA], "App.Steady", AllocBytes: 500, AllocCount: 5, SurvivedBytes: 500, SurvivedCount: 5),
            new AllocationSite([frameA, frameB], "System.Byte[]", AllocBytes: 8_000, AllocCount: 2, SurvivedBytes: 0, SurvivedCount: 0),
        ]);

        AllocationProfile diff = AllocationProfile.Diff(baseline, target);

        Assert.Equal(2, diff.Sites.Count);
        Assert.Equal(10_500, diff.TotalAllocBytes);
        Assert.Equal(500, diff.TotalSurvivedBytes);
        Assert.Contains(diff.Sites, s => s.TypeName == "System.String" && s.AllocBytes == 2_500 && s.AllocCount == 25 && s.SurvivedBytes == 500);
        Assert.Contains(diff.Sites, s => s.TypeName == "System.Byte[]" && s.AllocBytes == 8_000 && s.AllocCount == 2);
    }
}
