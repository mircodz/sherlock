using Sherlock.CLI.Commands;
using Spectre.Console.Cli;

var app = new CommandApp<AnalyzeCommand>();
app.Configure(config =>
{
    config.SetApplicationName("sl");
    config.UseStrictParsing();
    config.AddCommand<AnalyzeCommand>("analyze")
        .WithDescription("Open a .NET memory dump and analyze it interactively.")
        .WithExample("analyze", "app.dmp")
        .WithExample("analyze", "app.dmp", "--exec", "info");
    config.AddCommand<CollectCommand>("collect")
        .WithDescription("Collect a memory dump from a live .NET process.")
        .WithExample("collect", "--list")
        .WithExample("collect", "--pid", "1234", "--analyze");
    config.AddCommand<RunCommand>("run")
        .WithDescription("Run a process to completion, capturing snapshots and exit-time artifacts. Exits with the process's exit code when it fails.")
        .WithExample("run", "--", "./MyApp.dll", "arg1")
        .WithExample("run", "--mode", "correlate", "--snapshot-on", "throw:My.App.FatalException", "--", "./MyApp.dll");
    config.AddCommand<TuiCommand>("tui")
        .WithDescription("Explore the snapshot library in an interactive heap-explorer TUI.");
});

return app.Run(args);
