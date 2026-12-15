using System.IO;
using Sherlock.Core.Collection;
using Spectre.Console;
using Xunit;

namespace Sherlock.CLI.Tests;

public sealed class RunLauncherTests
{
    private static RunOptions? Parse(params string[] args)
    {
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(TextWriter.Null),
            Ansi = AnsiSupport.No,
            Interactive = InteractionSupport.No,
        });
        return RunLauncher.Parse(args, console);
    }

    [Theory]
    [InlineData("--mode")]
    [InlineData("--snapshot-on")]
    [InlineData("--profiler-log")]
    [InlineData("--include-process")]
    public void MissingOptionValuesAreRejected(string option)
    {
        Assert.Null(Parse(option));
        Assert.Null(Parse(option, "--"));
        Assert.Null(Parse(option, "--children", "app"));
    }

    [Theory]
    [InlineData(false, 0, true, 0)]
    [InlineData(false, 3, true, 3)]
    [InlineData(false, 134, false, 134)]  // the target's failure wins over a failed capture
    [InlineData(false, 0, false, 1)]
    [InlineData(false, null, true, 0)]   // still running when a live session ends
    [InlineData(true, 137, true, 1)]     // interrupted: the tree was killed
    public void RunExitsWithAFailingTargetsExitCode(bool interrupted, int? targetExitCode, bool capturesSucceeded, int expected)
    {
        Assert.Equal(expected, Commands.RunCommand.ExitCode(interrupted, targetExitCode, capturesSucceeded));
    }

    [Fact]
    public void DoubleDashForwardsEveryRemainingTokenLiterally()
    {
        RunOptions options = Assert.IsType<RunOptions>(Parse("--mode", "correlate", "--", "--mode", "sample", "--snapshot-on", "exit", "--", ""));
        Assert.Equal(new[] { "--mode", "sample", "--snapshot-on", "exit", "--", "" }, options.Command);
        Assert.Equal(RunMode.Correlate, options.Mode);
        Assert.True(options.Correlate);
        Assert.Null(options.SnapshotOn);
    }

    [Fact]
    public void OptionsAfterTheExecutableBelongToTheTarget()
    {
        RunOptions options = Assert.IsType<RunOptions>(Parse("--mode", "profile", "app", "--mode", "correlate", "--snapshot-on", "--", "arg"));
        Assert.Equal(new[] { "app", "--mode", "correlate", "--snapshot-on", "--", "arg" }, options.Command);
        Assert.Equal(RunMode.Profile, options.Mode);
        Assert.False(options.Correlate);
        Assert.Null(options.SnapshotOn);
    }

    [Theory]
    [InlineData("sample", RunMode.Sample)]
    [InlineData("PROFILE", RunMode.Profile)]
    [InlineData("correlate", RunMode.Correlate)]
    public void ParsesKnownRunModes(string value, RunMode mode)
    {
        Assert.Equal(mode, Assert.IsType<RunOptions>(Parse("--mode", value, "app")).Mode);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("none")]
    [InlineData("1")]
    public void RejectsInvalidRunModes(string value)
    {
        Assert.Null(Parse("--mode", value, "app"));
    }

    [Theory]
    [InlineData("TRACE", ProfilerLogLevel.Trace)]
    [InlineData("info", ProfilerLogLevel.Info)]
    [InlineData("warning", ProfilerLogLevel.Warning)]
    [InlineData("error", ProfilerLogLevel.Error)]
    [InlineData("off", ProfilerLogLevel.Off)]
    public void ParsesKnownProfilerLogLevels(string value, ProfilerLogLevel level)
    {
        Assert.Equal(level, Assert.IsType<RunOptions>(Parse("--profiler-log", value, "app")).ProfilerLogLevel);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("99")]
    [InlineData("-1")]
    public void RejectsInvalidProfilerLogLevels(string value)
    {
        Assert.Null(Parse("--profiler-log", value, "app"));
    }

    [Fact]
    public void UsesSharedOptionValidation()
    {
        Assert.Null(Parse());
        Assert.Null(Parse("--"));
        Assert.Null(Parse(""));
        Assert.Null(Parse("--include-process", "bin/app", "app"));
        RunOptions options = Assert.IsType<RunOptions>(Parse("--include-process", "app*", "app"));
        Assert.True(options.HasProcessFilter);
    }

    [Fact]
    public void LiveAndUnknownOptionsAreNotMistakenForExecutables()
    {
        Assert.Null(Parse("--live", "app"));
        Assert.Null(Parse("--unknown", "app"));
        Assert.Equal(new[] { "--live" }, Assert.IsType<RunOptions>(Parse("--", "--live")).Command);
    }

    [Fact]
    public void ProcessIncludesAreRepeatableAndEnableProfiling()
    {
        RunOptions options = Assert.IsType<RunOptions>(Parse(
            "--include-process", "Sherlock.*.dll", "--include-process", "Worker?.exe", "--", "dotnet", "test"));

        Assert.Equal(new[] { "Sherlock.*.dll", "Worker?.exe" }, options.IncludeProcesses);
        Assert.Equal(new[] { "dotnet", "test" }, options.Command);
        Assert.True(options.NeedsProfiler);
    }

    [Fact]
    public void ProcessIncludesAfterDoubleDashBelongToTheTarget()
    {
        RunOptions options = Assert.IsType<RunOptions>(Parse("--", "app", "--include-process", "Sherlock.*.dll"));

        Assert.Empty(options.IncludeProcesses);
        Assert.Equal(new[] { "app", "--include-process", "Sherlock.*.dll" }, options.Command);
        Assert.False(options.NeedsProfiler);
    }

    [Theory]
    [InlineData("")]
    [InlineData("path/Worker.dll")]
    [InlineData("*.dll\n*.exe")]
    public void InvalidProcessIncludesAreRejected(string pattern)
    {
        Assert.Null(Parse("--include-process", pattern, "app"));
    }
}
