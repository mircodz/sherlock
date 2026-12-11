using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using Sherlock.CLI.Rendering;
using Sherlock.Core;
using Sherlock.Core.Collection;
using Sherlock.Core.Store;
using Sherlock.Heap;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Sherlock.CLI.Commands;

/// <summary>Collects a memory dump from a live .NET process, optionally opening it in the analyzer.</summary>
public sealed class CollectCommand : Command<CollectCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandOption("-p|--pid <PID>")]
        [Description("Process id to dump.")]
        public int? Pid { get; init; }

        [CommandOption("-n|--name <NAME>")]
        [Description("Dump the process whose name matches (must be unambiguous).")]
        public string? Name { get; init; }

        [CommandOption("-l|--list")]
        [Description("List dumpable .NET processes and exit.")]
        public bool List { get; init; }

        [CommandOption("-t|--type <TYPE>")]
        [Description("Dump type: mini | heap | triage | full. Default: heap.")]
        [DefaultValue("heap")]
        public string Type { get; init; } = "heap";

        [CommandOption("-o|--output <FILE>")]
        [Description("Output dump path. Default: a temp file.")]
        public string? Output { get; init; }

        [CommandOption("--sample <DURATION>")]
        [Description("Sample allocations (~100 KiB EventPipe) for this duration (e.g. 10s, 1m) before dumping.")]
        public string? Sample { get; init; }

        [CommandOption("-a|--analyze")]
        [Description("Open the collected dump in the interactive analyzer.")]
        public bool Analyze { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellation)
    {
        IAnsiConsole console = AnsiConsole.Console;

        if (settings.List)
        {
            return ListProcesses(console);
        }

        if (!TryResolvePid(console, settings, out int pid))
        {
            return 1;
        }

        if (!TryParseKind(settings.Type, out DumpKind kind))
        {
            Output.Error(console, $"Unknown dump type '{settings.Type}'; use mini, heap, triage, or full.");
            return 1;
        }

        TimeSpan? sampleDuration = null;
        if (settings.Sample is not null)
        {
            if (!RunOptions.TryParseDuration(settings.Sample, out TimeSpan parsed))
            {
                Output.Error(console, $"Invalid --sample duration '{settings.Sample}'; use a positive duration like 10s, 500ms, or 2m.");
                return 1;
            }
            if (settings.Output is not null)
            {
                Output.Error(console, $"[bold]--sample[/] cannot be combined with [bold]--output[/] (sampled snapshots are stored in the library bundle).");
                return 1;
            }
            sampleDuration = parsed;
        }

        string? sourceName = ProcessLocator.NameOf(pid);

        string? provenancePath = null;
        string path;
        try
        {
            if (sampleDuration is { } duration)
            {
                provenancePath = Path.Combine(Path.GetTempPath(), $"sherlock-sample-{pid}-{Guid.NewGuid():N}.slab");
                console.Status().Start($"Sampling allocations from pid {pid} for {settings.Sample}…",
                    _ => AllocationSampler.Collect(pid, duration, provenancePath, cancellation));
            }

            path = console.Status().Start($"Collecting {kind} dump from pid {pid}…",
                _ => DumpCollector.Collect(pid, kind, settings.Output));
        }
        catch (OperationCanceledException)
        {
            TryDelete(provenancePath);
            Output.Warning(console, $"Collection cancelled.");
            return 1;
        }
        catch (DumpAnalysisException ex)
        {
            TryDelete(provenancePath);
            Output.Error(console, $"{ex.Message}");
            return 1;
        }

        // Own temporary dumps; reference user-chosen paths.
        using Workspace workspace = ReplHost.CreateWorkspace();
        Session session = workspace.Store.BeginSession(SessionKind.Collect, sourceName);
        SnapshotEntry entry = workspace.Store.AddSnapshot(
            session,
            sourcePath: path,
            moveIntoStore: settings.Output is null,
            sourcePid: pid,
            sourceName: sourceName,
            provenanceSource: provenancePath,
            sampled: sampleDuration.HasValue);

        Output.Success(console, $"Saved [bold]{entry.Id}[/] [{Palette.Muted}]({ByteSize.Format(entry.TotalSizeBytes)})[/]");

        if (settings.Analyze)
        {
            console.WriteLine();
            workspace.Load(session, entry);
            ReplHost.RunInteractive(console, workspace);
            return 0;
        }

        console.MarkupLineInterpolated($"    [{Palette.Muted}]next: sl {entry.Id}[/]");
        return 0;
    }

    private static void TryDelete(string? path)
    {
        if (path is null)
        {
            return;
        }
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static int ListProcesses(IAnsiConsole console)
    {
        IReadOnlyList<DotnetProcess> processes = ProcessLocator.List();
        if (processes.Count == 0)
        {
            Output.Info(console, $"No dumpable .NET processes found.");
            return 0;
        }

        var table = Theme.Table();
        table.AddColumn(new TableColumn("[bold]PID[/]").RightAligned());
        table.AddColumn("[bold]Process[/]");
        foreach (DotnetProcess process in processes)
        {
            table.AddRow(process.Pid.ToString(), Styled.Text(process.Name));
        }

        console.Write(table);
        return 0;
    }

    private static bool TryResolvePid(IAnsiConsole console, Settings settings, out int pid)
    {
        pid = 0;

        if (settings.Pid is int explicitPid)
        {
            pid = explicitPid;
            return true;
        }

        if (settings.Name is null)
        {
            Output.Error(console, $"Specify [bold]--pid[/] or [bold]--name[/], or use [bold]--list[/].");
            return false;
        }

        IReadOnlyList<DotnetProcess> matches = ProcessLocator.FindByName(settings.Name);
        switch (matches.Count)
        {
            case 0:
                Output.Error(console, $"No .NET process matches '{settings.Name}'.");
                return false;
            case 1:
                pid = matches[0].Pid;
                Output.Info(console, $"Matched [{Palette.Name}]{Printable.Escape(matches[0].Name)}[/] · pid {pid}");
                return true;
            default:
                Output.Error(console, $"'{settings.Name}' is ambiguous ({matches.Count} matches). Use [bold]--pid[/]:");
                foreach (DotnetProcess process in matches)
                {
                    console.MarkupLineInterpolated($"  [{Palette.Muted}]{process.Pid}[/]  {Printable.Escape(process.Name)}");
                }

                return false;
        }
    }

    private static bool TryParseKind(string text, out DumpKind kind)
    {
        switch (text.ToLowerInvariant())
        {
            case "mini": kind = DumpKind.Mini; return true;
            case "heap": kind = DumpKind.Heap; return true;
            case "triage": kind = DumpKind.Triage; return true;
            case "full": kind = DumpKind.Full; return true;
            default: kind = DumpKind.Heap; return false;
        }
    }
}
