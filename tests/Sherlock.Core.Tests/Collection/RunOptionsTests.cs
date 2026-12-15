using System;
using Sherlock.Core.Collection;
using Xunit;

namespace Sherlock.Core.Tests.Collection;

public sealed class RunOptionsTests
{
    [Fact]
    public void RejectsAnEmptyCommand()
    {
        Assert.Throws<ArgumentException>(() => new RunOptions { Command = [] }.Validate());
        Assert.Throws<ArgumentException>(() => new RunOptions { Command = null! }.Validate());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void RejectsABlankExecutable(string executable)
    {
        Assert.Throws<ArgumentException>(() => new RunOptions { Command = [executable] }.Validate());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    [InlineData(99)]
    public void RejectsUndefinedProfilerLogLevels(int level)
    {
        var options = new RunOptions { Command = ["app"], ProfilerLogLevel = (ProfilerLogLevel)level };
        Assert.Throws<ArgumentException>(() => options.Validate());
    }

    [Fact]
    public void ValidOptionsPreserveCapturePolicyAndLiteralArguments()
    {
        var options = new RunOptions
        {
            Command = ["app", "", "--mode", "--"],
            Mode = RunMode.Correlate,
            SnapshotOn = "throw:Marker; exit; +10s; every:30s",
            ProfilerLogLevel = ProfilerLogLevel.Off,
        };
        options.Validate();
        Assert.True(options.NeedsProfiler);
        Assert.True(options.SnapshotOnExit);
        Assert.Equal("throw:Marker;exit", options.ProfilerSnapshotOn);
        Assert.Equal(2, options.TimerTriggers.Count);
        Assert.Equal(TimeSpan.FromSeconds(10), options.TimerTriggers[0].Interval);
        Assert.False(options.TimerTriggers[0].Repeat);
        Assert.Equal(TimeSpan.FromSeconds(30), options.TimerTriggers[1].Interval);
        Assert.True(options.TimerTriggers[1].Repeat);
        Assert.Equal(new[] { "app", "", "--mode", "--" }, options.Command);
    }

    [Fact]
    public void SampleModeDoesNotNeedNativeProfilerAndAllowsTimerTriggers()
    {
        var options = new RunOptions
        {
            Command = ["dotnet", "app.dll"],
            Mode = RunMode.Sample,
            SnapshotOn = "+5s; every:1m",
        };
        options.Validate();

        Assert.True(options.IsSampling);
        Assert.False(options.NeedsProfiler);
        Assert.Null(options.ProfilerSnapshotOn);
        Assert.Equal(2, options.TimerTriggers.Count);
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("throw:System.Exception")]
    [InlineData("+5s; exit")]
    public void SampleModeRejectsProfilerOnlyTriggers(string snapshotOn)
    {
        var options = new RunOptions { Command = ["app"], Mode = RunMode.Sample, SnapshotOn = snapshotOn };
        Assert.Throws<ArgumentException>(() => options.Validate());
    }

    [Theory]
    [InlineData("+0s")]
    [InlineData("+abc")]
    [InlineData("every:0m")]
    [InlineData("every:")]
    public void RejectsMalformedTimerTriggers(string snapshotOn)
    {
        var options = new RunOptions { Command = ["app"], SnapshotOn = snapshotOn };
        Assert.Throws<ArgumentException>(() => options.Validate());
    }

    [Fact]
    public void TimerOnlySnapshotOnDoesNotRequireNativeProfiler()
    {
        var options = new RunOptions { Command = ["app"], SnapshotOn = "+10s" };
        options.Validate();
        Assert.False(options.NeedsProfiler);
        Assert.Single(options.TimerTriggers);
    }

    [Fact]
    public void ProcessIncludesEnableProfilingWithoutChangingCorrelation()
    {
        var options = new RunOptions { Command = ["dotnet", "test"], IncludeProcesses = ["Sherlock.*.dll", "Worker?.exe"] };

        options.Validate();

        Assert.True(options.HasProcessFilter);
        Assert.True(options.NeedsProfiler);
        Assert.False(options.Correlate);
        Assert.False(new RunOptions { Command = ["dotnet", "test"] }.NeedsProfiler);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("path/Sherlock.*.dll")]
    [InlineData("path\\Sherlock.*.dll")]
    [InlineData("Sherlock.*.dll\nOther.dll")]
    [InlineData("Sherlock.\t.dll")]
    [InlineData(null)]
    public void RejectsInvalidProcessFilenameGlobs(string? pattern)
    {
        var options = new RunOptions { Command = ["app"], IncludeProcesses = [pattern!] };
        Assert.Throws<ArgumentException>(() => options.Validate());
    }
}
