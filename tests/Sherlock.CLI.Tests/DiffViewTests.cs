using System.Collections.Generic;
using Sherlock.CLI.Tui;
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
}
