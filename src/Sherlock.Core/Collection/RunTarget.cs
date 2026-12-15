using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sherlock.Heap;

namespace Sherlock.Core.Collection;

public sealed record RunTrigger(int Pid, string Name, string? ExitToken = null);

/// <summary>A launched process tree and its profiler connection.</summary>
public sealed class RunTarget : IDisposable
{
    private Process? _root;
    private readonly HashSet<string> _seenAllocations = [];

    private string? _captureDir;
    private string? _allocationTemplate;
    private bool _collectChildren;

    public string? AllocationPath { get; private set; }

    private bool _correlate;

    private ProfilerControl? _control;

    private readonly ConcurrentQueue<RunTrigger> _triggerHits = new();
    // Completes with null once the capture GC is parked, or with the profiler's error.
    private sealed record CoherentCaptureWaiter(int Pid, TaskCompletionSource<string?> Signal);
    private readonly ConcurrentDictionary<string, CoherentCaptureWaiter> _coherentCaptures = new();
    private static readonly TimeSpan CoherentReadyTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Bounds one snapshot capture. The profiler releases a parked GC or exit after the same budget.</summary>
    internal static readonly TimeSpan CaptureTimeout = TimeSpan.FromMinutes(30);

    // EventPipe session commands run managed code on a target's single diagnostics thread. During a coherent
    // capture that code waits for the parked GC, and the dump request queues behind it until the capture times
    // out. Counter sessions therefore start and stop only while no capture holds this gate. Not reentrant on purpose.
    private readonly SemaphoreSlim _diagnosticsGate = new(1, 1);
    private readonly ConcurrentDictionary<int, RuntimeCounters> _counters = new();
    private readonly ConcurrentDictionary<int, (string Error, DateTimeOffset RetryAt)> _counterFailures = new();
    private static readonly TimeSpan CounterRetryDelay = TimeSpan.FromSeconds(2);
    private AllocationSampler? _sampler;
    private readonly Lock _samplerLock = new();
    private int _samplerSequence;
    private readonly List<Timer> _timers = [];
    private bool _disposed;

    internal SemaphoreSlim DiagnosticsGate => _diagnosticsGate;

    private readonly ConcurrentDictionary<int, string> _names = new();
    private readonly ConcurrentDictionary<int, byte> _includedPids = new();
    private readonly ConcurrentDictionary<int, byte> _profiledPids = new(); // every process that loaded the profiler
    private string? _processSelectionError;

    public string? NameFor(int pid) => _names.TryGetValue(pid, out string? n) ? n : null;

    /// <summary>The app a command runs: "dotnet Orders.Api.dll --port 80" is Orders.Api, not dotnet.</summary>
    internal static string AppName(IReadOnlyList<string> command)
    {
        string host = Path.GetFileNameWithoutExtension(command[0]);
        if (host.Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            command.Skip(1).FirstOrDefault(arg => arg.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) is { } app)
        {
            return Path.GetFileNameWithoutExtension(app);
        }
        return Path.GetFileName(command[0]);
    }
    public int IncludedProcessCount => _includedPids.Count;
    public string? ProcessSelectionError => Volatile.Read(ref _processSelectionError);

    public bool IncludesProcess(int pid) =>
        !Options.HasProcessFilter ||
        (_includedPids.ContainsKey(pid) && _control?.Supports(pid, "process-filtered") == true);

    public void EnsureProcessIncluded(int pid)
    {
        if (!Options.HasProcessFilter)
        {
            return;
        }
        if (ProcessSelectionError is { } error)
        {
            throw new DumpAnalysisException(error);
        }
        if (!IncludesProcess(pid))
        {
            throw new DumpAnalysisException($"Process {pid} is excluded by --include-process or has not connected to the profiler yet.");
        }
    }

    public IReadOnlyList<RunProcess> CaptureProcesses() =>
        Processes().Where(process => process.IsDotnet && IncludesProcess(process.Pid)).ToList();

    public bool HasCorrelation => _correlate;
    public bool IsSampling => Options.IsSampling;

    public IReadOnlyList<string> Features => _control?.Features ?? [];

    public RunOptions Options { get; private set; } = null!;

    public bool HasExited => _root?.HasExited ?? false;

    public int? ExitCode => _root is { HasExited: true } process ? process.ExitCode : null;

    /// <summary>Whether the root's output has been read to its end. A child that inherited it keeps it open until the
    /// child exits.</summary>
    public bool OutputDrained => _stdoutDrained.Task.IsCompleted && _stderrDrained.Task.IsCompleted;

    /// <summary>Whether a process that loaded the profiler is still running. Its artifacts are complete once it exits:
    /// the profiler writes the allocation profile while the runtime shuts down, and an exit capture holds the process
    /// until the dump is written.</summary>
    public bool ProfiledProcessRunning() => _profiledPids.Keys.Any(ProcessLocator.IsAlive);

    public int Pid => _root?.Id ?? 0;

    public string Name { get; private set; } = "";

    /// <summary>The single app child when present, otherwise the first live .NET process.</summary>
    public int PrimaryPid
    {
        get
        {
            IReadOnlyList<RunProcess> dotnet = CaptureProcesses();
            List<RunProcess> children = dotnet.Where(p => !p.IsRoot).ToList();
            if (children.Count == 1)
            {
                return children[0].Pid;
            }
            if (dotnet.Count > 0)
            {
                return dotnet[0].Pid;
            }
            if (Options.HasProcessFilter)
            {
                throw new DumpAnalysisException(ProcessSelectionError ?? "No matching profiled process is connected. Wait for a matching child to start.");
            }
            return Pid;
        }
    }

    public string? LogPath { get; private set; }

    private StreamWriter? _log;
    private readonly Lock _logLock = new();
    private readonly TaskCompletionSource<bool> _stdoutDrained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _stderrDrained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private RunTarget() { }

    public static RunTarget Start(RunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        options = options with { Command = options.Command.ToArray(), IncludeProcesses = options.IncludeProcesses.ToArray() };

        var target = new RunTarget();
        try
        {
            target.StartCore(options);
            return target;
        }
        catch
        {
            target.Kill();
            target.Dispose();
            throw;
        }
    }

    private void StartCore(RunOptions options)
    {
        string? profilerPath = options.NeedsProfiler ? FindProfiler(options.ProfilerPath) : null;
        if (options.NeedsProfiler && profilerPath is null)
        {
            throw new DumpAnalysisException($"Profiler library ({ProfilerFileName}) not found. Build it with src/native/build.sh or set SHERLOCK_PROFILER_PATH.");
        }

        _captureDir = options.OutputDirectory is null ? null : Path.GetFullPath(options.OutputDirectory);
        if ((profilerPath is not null || options.IsSampling) && _captureDir is null)
        {
            _captureDir = Directory.CreateTempSubdirectory("sherlock-profile-").FullName;
        }
        if (_captureDir is not null)
        {
            Directory.CreateDirectory(_captureDir);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_captureDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        _collectChildren = options.CollectChildren || options.HasProcessFilter;
        _correlate = options.Correlate;
        Options = options with { OutputDirectory = _captureDir, ProfilerPath = profilerPath };
        var psi = StartInfo(options.Command);

        if (profilerPath is not null)
        {
            ConfigureProfiler(psi, profilerPath, options);
        }
        else if (options.IsSampling)
        {
            _allocationTemplate = Path.Combine(_captureDir!, "allocations.slab");
        }

        _root = Process.Start(psi) ?? throw new DumpAnalysisException($"Failed to start process: {options.Command[0]}");
        if (_allocationTemplate is not null)
        {
            AllocationPath = InsertPid(_allocationTemplate, _root.Id);
        }
        Name = AppName(options.Command);
        _names.TryAdd(_root.Id, Name);
        StartLog();
        if (options.IsSampling)
        {
            StartSampler(_root.Id);
        }
        StartTimers(options.TimerTriggers);
    }

    private void StartSampler(int pid)
    {
        _ = Task.Run(() =>
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(10) && !_disposed && !HasExited)
            {
                try
                {
                    AllocationSampler sampler = AllocationSampler.Start(pid);
                    lock (_samplerLock)
                    {
                        if (_disposed)
                        {
                            sampler.Dispose();
                            return;
                        }
                        _sampler = sampler;
                    }
                    return;
                }
                catch (DumpAnalysisException)
                {
                    Thread.Sleep(50);
                }
            }
        });
    }

    private void StartTimers(IReadOnlyList<TimerTrigger> triggers)
    {
        foreach (TimerTrigger trigger in triggers)
        {
            TimeSpan period = trigger.Repeat ? trigger.Interval : Timeout.InfiniteTimeSpan;
            var timer = new Timer(_ =>
            {
                if (_disposed || HasExited)
                {
                    return;
                }
                try
                {
                    int pid = PrimaryPid;
                    if (pid > 0 && ProcessLocator.IsAlive(pid))
                    {
                        _triggerHits.Enqueue(new RunTrigger(pid, trigger.Spec));
                    }
                }
                catch (DumpAnalysisException)
                {
                }
            }, null, trigger.Interval, period);
            _timers.Add(timer);
        }
    }

    private static ProcessStartInfo StartInfo(IReadOnlyList<string> command)
    {
        var psi = new ProcessStartInfo(command[0]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in command.Skip(1))
        {
            psi.ArgumentList.Add(arg);
        }
        return psi;
    }

    private void StartLog()
    {
        LogPath = _captureDir is not null ? Path.Combine(_captureDir, "run.log") : Path.Combine(Path.GetTempPath(), $"sherlock-run-{_root!.Id}.log");
        lock (_logLock)
        {
            _log = new StreamWriter(LogPath, append: false) { AutoFlush = true };
        }
        _root!.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) _stdoutDrained.TrySetResult(true);
            else WriteLog(e.Data);
        };
        _root.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) _stderrDrained.TrySetResult(true);
            else WriteLog(e.Data);
        };
        _root.BeginOutputReadLine();
        _root.BeginErrorReadLine();
    }

    // The runtime prefers the architecture-specific paths to CORECLR_PROFILER_PATH, and newer runtimes read the DOTNET_
    // names first, so inherited ones would replace Sherlock's profiler. Inherited Sherlock settings that sl run sets only
    // when asked would change what the profiler records. SHERLOCK_SAMPLE_BYTES is left alone: users set it on purpose.
    private static readonly string[] InheritedProfilerSettings =
    [
        "CORECLR_PROFILER_PATH_32", "CORECLR_PROFILER_PATH_64", "CORECLR_PROFILER_PATH_ARM32", "CORECLR_PROFILER_PATH_ARM64",
        "DOTNET_ENABLE_PROFILING", "DOTNET_PROFILER", "DOTNET_PROFILER_PATH",
        "DOTNET_PROFILER_PATH_32", "DOTNET_PROFILER_PATH_64", "DOTNET_PROFILER_PATH_ARM32", "DOTNET_PROFILER_PATH_ARM64",
        "SHERLOCK_SNAPSHOT_ON", "SHERLOCK_CORRELATE", "SHERLOCK_CORRELATE_OUT", "SHERLOCK_INCLUDE_PROCESSES",
    ];

    internal static void ClearInheritedProfilerSettings(IDictionary<string, string?> environment)
    {
        foreach (string name in InheritedProfilerSettings)
        {
            environment.Remove(name);
        }
    }

    private void ConfigureProfiler(ProcessStartInfo psi, string profilerPath, RunOptions options)
    {
        ClearInheritedProfilerSettings(psi.Environment);
        psi.Environment["CORECLR_ENABLE_PROFILING"] = "1";
        psi.Environment["CORECLR_PROFILER"] = "{cf0d821e-299b-5307-a3d8-b283c03916dd}";
        psi.Environment["CORECLR_PROFILER_PATH"] = profilerPath;
        _allocationTemplate = Path.Combine(_captureDir!, "allocations.slab");
        psi.Environment["SHERLOCK_PROFILE_OUT"] = _allocationTemplate;
        psi.Environment["SHERLOCK_LOG_LEVEL"] = options.ProfilerLogLevel.ToString().ToLowerInvariant();
        psi.Environment["SHERLOCK_CAPTURE_TIMEOUT_MS"] = ((long)CaptureTimeout.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (options.HasProcessFilter)
        {
            psi.Environment["SHERLOCK_INCLUDE_PROCESSES"] = string.Join('\n', options.IncludeProcesses);
        }

        if (options.ProfilerSnapshotOn is { } profilerSnapshotOn)
        {
            psi.Environment["SHERLOCK_SNAPSHOT_ON"] = profilerSnapshotOn;
        }
        if (options.Correlate)
        {
            psi.Environment["SHERLOCK_CORRELATE"] = "1";
            psi.Environment["SHERLOCK_CORRELATE_OUT"] = Path.Combine(_captureDir!, "provenance.slab");
        }

        _control = new ProfilerControl(ControlSocketPath(_captureDir));
        _control.ClientConnected += (pid, name) =>
        {
            _profiledPids.TryAdd(pid, 0);
            if (!options.HasProcessFilter)
            {
                return;
            }
            if (!_control.Supports(pid, "process-filtered"))
            {
                Volatile.Write(ref _processSelectionError,
                    $"The profiler in process {pid} did not apply --include-process. Rebuild or update the native profiler.");
                _control.Disconnect(pid);
                return;
            }
            _includedPids.TryAdd(pid, 0);
            if (!string.IsNullOrWhiteSpace(name))
            {
                string file = Path.GetFileName(name);
                _names[pid] = file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? file[..^4]
                    : file;
            }
        };
        _control.EventReceived += (pid, fields) =>
        {
            if (options.HasProcessFilter && !IncludesProcess(pid))
            {
                return;
            }
            if (fields.Length >= 3 && fields[1] == ProfilerControl.SnapshotTrigger)
            {
                _triggerHits.Enqueue(new RunTrigger(pid, fields[2]));
            }
            else if (fields.Length >= 3 && fields[1] == ProfilerControl.ExitCaptureReady)
            {
                _triggerHits.Enqueue(new RunTrigger(pid, "exit", fields[2]));
            }
            else if (fields.Length >= 3 && fields[1] == ProfilerControl.CoherentCaptureReady &&
                     _coherentCaptures.TryGetValue(fields[2], out CoherentCaptureWaiter? ready) &&
                     ready.Pid == pid)
            {
                ready.Signal.TrySetResult(null);
            }
            else if (fields.Length >= 4 && fields[1] == ProfilerControl.CoherentCaptureFailed &&
                     _coherentCaptures.TryGetValue(fields[2], out CoherentCaptureWaiter? failed) &&
                     failed.Pid == pid)
            {
                failed.Signal.TrySetResult(fields[3]);
            }
        };
        _control.ClientDisconnected += pid =>
        {
            foreach (CoherentCaptureWaiter capture in _coherentCaptures.Values)
            {
                if (capture.Pid == pid)
                {
                    capture.Signal.TrySetResult("profiler control channel disconnected");
                }
            }
        };
        psi.Environment["SHERLOCK_CONTROL_SOCKET"] = _control.SocketPath;
    }

    private void WriteLog(string line)
    {
        lock (_logLock)
        {
            _log?.WriteLine(line);
        }
    }

    /// <summary>Returns the last <paramref name="tail"/> lines of captured output.</summary>
    public IReadOnlyList<string> ReadLog(int tail)
    {
        if (LogPath is null || !File.Exists(LogPath))
        {
            return [];
        }

        lock (_logLock)
        {
            try
            {
                _log?.Flush();
                using var stream = new FileStream(
                    LogPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var lines = new List<string>();
                while (reader.ReadLine() is { } line)
                {
                    lines.Add(line);
                }
                return tail >= lines.Count ? lines : lines[^tail..];
            }
            catch (IOException)
            {
                return [];
            }
            catch (UnauthorizedAccessException)
            {
                return [];
            }
        }
    }

    /// <summary>Returns newly available exit-time allocation profiles.</summary>
    public IReadOnlyList<(int Pid, string Path)> PollAllocationProfiles()
    {
        if (AllocationPath is null || _root is null || !_root.HasExited)
        {
            return [];
        }

        if (Options.IsSampling)
        {
            if (!_seenAllocations.Add(AllocationPath))
            {
                return [];
            }
            AllocationSampler? sampler;
            lock (_samplerLock)
            {
                sampler = _sampler;
            }
            if (sampler is null)
            {
                return [];
            }
            sampler.Stop();
            if (sampler.SampleCount == 0)
            {
                return [];
            }
            sampler.WriteSnapshot(AllocationPath);
            return [(Pid, AllocationPath)];
        }

        if (!_collectChildren)
        {
            return File.Exists(AllocationPath) && _seenAllocations.Add(AllocationPath) ? [(Pid, AllocationPath)] : [];
        }

        string stem = Path.GetFileNameWithoutExtension(_allocationTemplate!);
        string ext = Path.GetExtension(_allocationTemplate!);
        var found = new List<(int, string)>();
        foreach (string file in Directory.EnumerateFiles(_captureDir!, $"{stem}.*{ext}"))
        {
            string inner = Path.GetFileNameWithoutExtension(file); // "allocations.<pid>"
            int dot = inner.LastIndexOf('.');
            if (dot >= 0 && int.TryParse(inner[(dot + 1)..], out int pid) &&
                (!Options.HasProcessFilter || _includedPids.ContainsKey(pid)) && _seenAllocations.Add(file))
            {
                found.Add((pid, file));
            }
        }
        return found;
    }

    internal static string InsertPid(string path, int pid)
    {
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(path);
        return Path.Combine(dir, $"{stem}.{pid}{Path.GetExtension(path)}");
    }

    private static string ControlSocketPath(string? preferredDirectory)
    {
        string name = $"sl-{Guid.NewGuid():N}.sock";
        string preferred = Path.Combine(preferredDirectory ?? Path.GetTempPath(), name);
        if (Encoding.UTF8.GetByteCount(preferred) <= 100)
        {
            return preferred;
        }

        string fallback = Path.Combine(Path.GetTempPath(), name);
        if (Encoding.UTF8.GetByteCount(fallback) <= 100)
        {
            return fallback;
        }

        if (!OperatingSystem.IsWindows() && Directory.Exists("/tmp"))
        {
            return Path.Combine("/tmp", name);
        }

        throw new DumpAnalysisException("The profiler control socket path exceeds the platform limit.");
    }

    public IReadOnlyList<RunTrigger> PollTriggers()
    {
        if (_root is null)
        {
            return [];
        }
        List<RunTrigger>? hits = null;
        while (_triggerHits.TryDequeue(out RunTrigger? hit))
        {
            (hits ??= []).Add(hit);
        }
        return (IReadOnlyList<RunTrigger>?)hits ?? [];
    }

    /// <summary>Latest runtime metrics for a .NET process of this run, with or without the profiler. The first call
    /// starts an EventPipe session that lasts until the process exits or this target is disposed.</summary>
    public RuntimeMetrics Metrics(int pid)
    {
        if (_counters.TryGetValue(pid, out RuntimeCounters? counters))
        {
            return new RuntimeMetrics(counters.Latest, null);
        }
        if (_counterFailures.TryGetValue(pid, out var failure) && DateTimeOffset.UtcNow < failure.RetryAt)
        {
            return new RuntimeMetrics(null, failure.Error);
        }
        if (!_diagnosticsGate.Wait(0))
        {
            return new RuntimeMetrics(null, null); // a capture holds the target; try again on the next read
        }
        try
        {
            if (!_disposed && !_counters.ContainsKey(pid))
            {
                _counters[pid] = RuntimeCounters.Start(pid, TimeSpan.FromSeconds(1));
                _counterFailures.TryRemove(pid, out _);
            }
            return new RuntimeMetrics(null, null);
        }
        catch (DumpAnalysisException ex)
        {
            string error = ex.InnerException is OperationCanceledException ? ex.Message : ex.InnerException?.Message ?? ex.Message;
            _counterFailures[pid] = (error, DateTimeOffset.UtcNow + CounterRetryDelay);
            return new RuntimeMetrics(null, error);
        }
        finally
        {
            _diagnosticsGate.Release();
        }
    }

    public (bool Ok, string Detail) ArmTrigger(int pid, string spec, TimeSpan timeout)
    {
        if (!IncludesProcess(pid))
        {
            return (false, ProcessSelectionError ?? $"Process {pid} is excluded by --include-process or has not connected yet.");
        }
        if (_control is null || !ProcessLocator.IsAlive(pid))
        {
            return (false, "no live profiler");
        }
        (bool ok, string[] fields) = Request(pid, ProfilerControl.ArmTrigger, timeout, spec);
        return (ok, fields.Length > 0 ? fields[0] : (ok ? "armed" : "failed"));
    }

    /// <summary>Captures the current cumulative allocation profile.</summary>
    public string CaptureAllocations(int pid, TimeSpan timeout)
    {
        EnsureProcessIncluded(pid);
        if (Options.IsSampling)
        {
            AllocationSampler? sampler;
            lock (_samplerLock)
            {
                sampler = _sampler;
            }
            if (sampler is null || sampler.Pid != pid)
            {
                throw new DumpAnalysisException($"Process {pid} has no active allocation sampler yet.");
            }
            int seq = Interlocked.Increment(ref _samplerSequence);
            string sampledPath = Path.Combine(_captureDir!, $"sampled-allocations.{pid}.{seq}.slab");
            sampler.WriteSnapshot(sampledPath);
            return sampledPath;
        }
        if (_control is null || !ProcessLocator.IsAlive(pid))
        {
            throw new DumpAnalysisException($"Process {pid} has no live profiler control channel.");
        }

        (bool ok, string[] fields) = Request(pid, ProfilerControl.FlushAllocations, timeout);
        string path = fields.Length > 0 ? fields[0] : "";
        if (ok && File.Exists(path))
        {
            return path;
        }
        throw new DumpAnalysisException(ok ? $"Profiler in process {pid} reported a missing allocation file." : fields.FirstOrDefault() ?? $"Profiler in process {pid} did not produce allocation data.");
    }

    /// <summary>Parks the target inside a forced GC, dumps it, then writes provenance for exactly that heap.</summary>
    public SnapshotCaptureResult CaptureCoherentSnapshot(int pid)
    {
        EnsureProcessIncluded(pid);
        if (!_correlate || _control is null || !ProcessLocator.IsAlive(pid))
        {
            throw new DumpAnalysisException($"Process {pid} has no live correlation control channel.");
        }

        string token = Guid.NewGuid().ToString("N");
        var signal = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_coherentCaptures.TryAdd(token, new CoherentCaptureWaiter(pid, signal)))
        {
            throw new InvalidOperationException("Could not register coherent capture.");
        }

        string? dumpPath = null;
        bool begun = false;
        _diagnosticsGate.Wait();
        try
        {
            (bool ok, string[] fields) = Request(pid, ProfilerControl.BeginCoherentCapture, TimeSpan.FromSeconds(10), token);
            if (!ok)
            {
                throw new DumpAnalysisException(fields.FirstOrDefault() ?? "Profiler could not start coherent capture.");
            }
            begun = true;

            string? error;
            try
            {
                error = signal.Task.WaitAsync(CoherentReadyTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                throw new DumpAnalysisException(
                    $"Profiler did not reach the coherent capture barrier within {CoherentReadyTimeout.TotalSeconds:0} seconds.",
                    ex);
            }
            if (error is not null)
            {
                throw new DumpAnalysisException($"Profiler could not park the capture GC: {error}");
            }

            dumpPath = DumpCollector.Collect(pid, DumpKind.Heap);
            (ok, fields) = Request(pid, ProfilerControl.CompleteCoherentCapture, CaptureTimeout, token);
            if (!ok || fields.Length == 0 || !File.Exists(fields[0]))
            {
                throw new DumpAnalysisException(fields.FirstOrDefault() ?? "Profiler could not complete coherent capture.");
            }
            return new SnapshotCaptureResult(dumpPath, fields[0]);
        }
        catch (Exception ex)
        {
            if (begun && _control.IsConnected(pid))
            {
                _ = Request(pid, ProfilerControl.AbortCoherentCapture, TimeSpan.FromSeconds(5), token);
            }
            if (dumpPath is null)
            {
                throw;
            }
            // The dump is still a valid heap snapshot; report it instead of deleting it.
            throw SnapshotCapture.Failure(pid, ex, dumpPath, provenancePath: null);
        }
        finally
        {
            _coherentCaptures.TryRemove(token, out _);
            _diagnosticsGate.Release();
        }
    }

    public (bool Ok, string Detail) ReleaseExitCapture(
        int pid,
        string token,
        TimeSpan timeout)
    {
        if (_control is null || !_control.IsConnected(pid))
        {
            return (false, "profiler control channel disconnected");
        }
        (bool ok, string[] fields) =
            Request(pid, ProfilerControl.ReleaseExitCapture, timeout, token);
        return (ok, fields.FirstOrDefault() ?? (ok ? "released" : "release failed"));
    }

    /// <summary>Returns the live process tree, root first.</summary>
    public IReadOnlyList<RunProcess> Processes()
    {
        if (_root is null)
        {
            return [];
        }

        IReadOnlyList<RunProcess> result = ProcessLocator.Tree(_root.Id);
        foreach (RunProcess process in result)
        {
            if (Options.HasProcessFilter)
            {
                _names.TryAdd(process.Pid, process.Name);
            }
            else
            {
                _names[process.Pid] = process.Name;
            }
        }
        return Options.HasProcessFilter
            ? result.Select(process => _includedPids.ContainsKey(process.Pid)
                ? process with { Name = NameFor(process.Pid) ?? process.Name, IsDotnet = true }
                : process).ToArray()
            : result;
    }

    public void Kill()
    {
        if (_root is { HasExited: false })
        {
            try { _root.Kill(entireProcessTree: true); }
            catch { /* already gone */ }
        }
    }

    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default)
    {
        await _root!.WaitForExitAsync(cancellationToken);
        await Task.WhenAll(_stdoutDrained.Task, _stderrDrained.Task)
            .WaitAsync(cancellationToken);
        return _root.ExitCode;
    }

    private (bool Ok, string[] Fields) Request(int pid, string cmd, TimeSpan timeout, params string[] args) =>
        _control!.RequestAsync(pid, cmd, timeout, args).GetAwaiter().GetResult();

    private static string ProfilerFileName => OperatingSystem.IsWindows() ? "SherlockProfiler.dll" : OperatingSystem.IsMacOS() ? "libSherlockProfiler.dylib" : "libSherlockProfiler.so";

    private static string? FindProfiler(string? configured)
    {
        configured ??= Environment.GetEnvironmentVariable("SHERLOCK_PROFILER_PATH");
        if (!string.IsNullOrEmpty(configured) && File.Exists(configured))
        {
            return Path.GetFullPath(configured);
        }

        string bundled = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeId(), "native", ProfilerFileName);
        if (File.Exists(bundled))
        {
            return bundled;
        }

        return null;
    }

    private static string RuntimeId()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        };
        return $"{os}-{arch}";
    }

    public void Dispose()
    {
        // Dispose releases handles; only Kill terminates the process tree.
        _diagnosticsGate.Wait();
        try
        {
            _disposed = true;
            foreach (Timer timer in _timers)
            {
                timer.Dispose();
            }
            _timers.Clear();
            lock (_samplerLock)
            {
                _sampler?.Dispose();
                _sampler = null;
            }
            foreach (RuntimeCounters counters in _counters.Values)
            {
                counters.Dispose();
            }
            _counters.Clear();
        }
        finally
        {
            _diagnosticsGate.Release();
        }
        lock (_logLock)
        {
            _log?.Dispose();
            _log = null;
        }
        _control?.Dispose();
        _root?.Dispose();
    }
}
