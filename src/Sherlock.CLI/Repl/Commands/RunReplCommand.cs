using System.Collections.Generic;
using Sherlock.CLI.Rendering;
using Sherlock.Core.Collection;
using Sherlock.Core.Store;
using Spectre.Console;

namespace Sherlock.CLI.Repl.Commands;

/// <summary>Launches a process under supervision; it runs in the background as a live target.</summary>
public sealed class RunReplCommand : IReplCommand
{
    public string Name => "run";
    public string Summary => "Launch a process and track it as a live target.";
    public string Usage => RunLauncher.Usage;
    public int MaxArgs => int.MaxValue;
    public IReadOnlyList<string>? Options => null;
    public string Category => "Live";

    public ReplResult Execute(ReplContext context, string[] args)
    {
        RunOptions? options = RunLauncher.Parse(args, context.Console);
        if (options is null)
        {
            return ReplResult.Failure;
        }
        if (options.SnapshotOnExit)
        {
            Output.Error(
                context.Console,
                $"[bold]--snapshot-on exit[/] is available only with the top-level [bold]sl run[/] command.");
            return ReplResult.Failure;
        }

        if (RunLauncher.Launch(context.Workspace, context.Console, options) is not { } launched)
        {
            return ReplResult.Failure;
        }

        Session session = launched.Session;
        if (options.SnapshotOn is not null)
        {
            Output.Info(context.Console, $"Snapshot trigger [bold]{options.SnapshotOn}[/] armed for [bold]{session.Id}[/].");
        }
        else if (options.Mode == RunMode.Correlate)
        {
            Output.Info(context.Console, $"Correlation enabled · use [bold]snapshot[/], then [bold]whoalloc <address>[/].");
        }
        else if (options.Mode == RunMode.Profile)
        {
            Output.Info(context.Console, $"Allocation profiler attached · artifacts in {session.Dir}.");
        }
        else if (options.Mode == RunMode.Sample)
        {
            Output.Info(context.Console, $"Allocation sampler attached (~100 KiB EventPipe) · use [bold]snapshot[/] or wait for exit.");
        }
        else
        {
            Output.Info(context.Console, $"Use [bold]ps[/], [bold]logs[/], or [bold]snapshot[/].");
        }
        return ReplResult.Success;
    }
}
