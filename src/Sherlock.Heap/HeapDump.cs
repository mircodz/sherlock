using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Diagnostics.Runtime;
using Sherlock.Heap.Analysis;

namespace Sherlock.Heap;

/// <summary>Options for opening a <see cref="HeapDump"/>.</summary>
public sealed class HeapDumpOptions
{
    /// <summary>Directory for persistent analysis caches (heap graph, inbound index, dominator tree) and scratch files.
    /// When null, a temporary directory is created and removed when the dump is disposed.</summary>
    public string? CacheDirectory { get; init; }
}

/// <summary>An opened dump's managed heap. Queries may run on several threads at once: each cached analysis is
/// computed once, and concurrent callers wait for it.</summary>
public sealed class HeapDump : IDisposable
{
    private readonly DataTarget _dataTarget;
    private readonly HeapGraphProvider _heapGraph;
    private readonly bool _ownsCacheDirectory;
    private readonly Once<DumpInfo> _info = new();
    private readonly Once<IReadOnlyList<ModuleInfo>> _modules = new();
    private readonly Once<IReadOnlyList<SegmentInfo>> _segments = new();
    private readonly Once<HeapGenerations> _generations = new();
    private readonly Once<IReadOnlyList<ThreadInfo>> _threads = new();
    private readonly Once<IReadOnlyList<ExceptionInfo>> _exceptions = new();
    private readonly Once<IReadOnlyList<HeapTypeStat>> _histogram = new();
    private readonly Once<DumpHeap> _dumpHeap = new();
    private readonly Once<InboundIndex> _inbound = new();
    private readonly Once<DominatorTree> _dominators = new();
    private readonly Once<FinalizerReport> _finalizers = new();
    private bool _disposed;

    private HeapDump(string path, DataTarget dataTarget, ClrInfo clrInfo, ClrRuntime runtime, string cacheDirectory, bool ownsCacheDirectory)
    {
        DumpPath = path;
        CacheDirectory = cacheDirectory;
        _ownsCacheDirectory = ownsCacheDirectory;
        _dataTarget = dataTarget;
        ClrInfo = clrInfo;
        Runtime = runtime;
        _heapGraph = new HeapGraphProvider(this);
    }

    public string DumpPath { get; }

    /// <summary>Where this dump's analysis caches and scratch files go. Together they can grow to about the heap's
    /// size.</summary>
    public string CacheDirectory { get; }
    public ClrRuntime Runtime { get; }

    internal DataTarget DataTarget => _dataTarget;
    internal ClrInfo ClrInfo { get; }

    public static HeapDump Open(string path, HeapDumpOptions? options = null)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Dump file not found.", path);
        }

        string? configured = options?.CacheDirectory;
        bool ownsCache = string.IsNullOrWhiteSpace(configured);
        string? cacheDirectory = ownsCache ? null : Path.GetFullPath(configured!);
        DataTarget? dataTarget = null;
        try
        {
            path = Path.GetFullPath(path);
            (dataTarget, ClrInfo clrInfo, ClrRuntime runtime) = LoadRuntime(path);
            if (ownsCache)
            {
                cacheDirectory = CreateTempCacheDirectory();
            }
            return new HeapDump(path, dataTarget, clrInfo, runtime, cacheDirectory!, ownsCache);
        }
        catch
        {
            dataTarget?.Dispose();
            if (ownsCache && cacheDirectory is not null)
            {
                TryDeleteDirectory(cacheDirectory);
            }
            throw;
        }
    }

    public DumpInfo Info => _info.Get(() => new DumpInspector(this).Inspect());
    public IReadOnlyList<ModuleInfo> Modules => _modules.Get(() => new RuntimeAnalyzer(this).GetModules());
    public IReadOnlyList<SegmentInfo> Segments => _segments.Get(() => new RuntimeAnalyzer(this).GetSegments());
    public HeapGenerations Generations => _generations.Get(() => new RuntimeAnalyzer(this).GetGenerations());
    public IReadOnlyList<ThreadInfo> Threads => _threads.Get(() => new ThreadAnalyzer(this).GetThreads());
    public IReadOnlyList<ExceptionInfo> Exceptions => GetExceptions();
    public IReadOnlyList<HeapTypeStat> Histogram => GetHistogram();
    public DominatorTree Dominators => GetDominatorTree();

    public IReadOnlyList<ExceptionInfo> GetExceptions(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _exceptions.Get(() => new ExceptionAnalyzer(this).FindExceptions(cancellationToken), cancellationToken);
    }

    /// <summary>Objects by type, largest first. Comes from the heap graph when one is cached; otherwise walks the heap.</summary>
    public IReadOnlyList<HeapTypeStat> GetHistogram(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _histogram.Get(() => BuildHistogram(cancellationToken), cancellationToken);
    }

    /// <summary>The heap's segments and types, with its bytes mapped from the dump, for parallel walks.</summary>
    internal DumpHeap GetDumpHeap(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _dumpHeap.Get(() => DumpHeap.Open(DumpPath, Runtime), cancellationToken);
    }

    public DominatorTree GetDominatorTree(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _dominators.Get(() => new DominatorAnalyzer(this).Build(cancellationToken), cancellationToken);
    }

    public ObjectDetail Inspect(ulong address)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new ObjectInspector(this).Inspect(address);
    }

    public ObjectValue InspectValue(ulong address)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new ObjectInspector(this).InspectValue(address);
    }

    public InspectionPage InspectChildren(ObjectValue value, int startIndex = 0, int count = 64, bool raw = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new ObjectInspector(this).InspectChildren(value, startIndex, count, raw);
    }
    public IReadOnlyList<GcRootPath> Roots(ulong address, CancellationToken cancellationToken = default) =>
        RootAnalyzer.Find(GetHeapGraph(cancellationToken), GetInbound(cancellationToken), CacheDirectory, address, cancellationToken);
    public InstanceListing Instances(string filter, int limit = 20, CancellationToken cancellationToken = default, bool exact = false) =>
        new HeapAnalyzer(this).ListInstances(filter, limit, cancellationToken, exact);

    public IReadOnlyList<SizeBucket> SizeDistribution(string typeName, CancellationToken cancellationToken = default) =>
        GetHeapGraph(cancellationToken).SizeDistribution(typeName, cancellationToken);

    public IReadOnlyList<DuplicateString> DuplicateStrings(int limit = 20, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new HeapAnalyzer(this).FindDuplicateStrings(limit, cancellationToken);
    }

    public FinalizerReport Finalizers(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _finalizers.Get(() => new FinalizerAnalyzer(this).Analyze(cancellationToken), cancellationToken);
    }

    public IReadOnlyList<EventSubscription> EventHandlerLeaks(int minSubscribers = 16, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new EventHandlerAnalyzer(this).Analyze(minSubscribers, cancellation: cancellationToken);
    }

    internal HeapGraph GetHeapGraph(CancellationToken cancellationToken = default) => _heapGraph.Get(cancellationToken);

    /// <summary>Who references each object, from the cache or built into it from the heap graph.</summary>
    internal InboundIndex GetInbound(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _inbound.Get(() =>
        {
            Directory.CreateDirectory(CacheDirectory);
            return InboundIndex.Open(GetHeapGraph(cancellationToken), Path.Combine(CacheDirectory, "inbound.slab"), cancellationToken);
        }, cancellationToken);
    }
    internal HeapGraph? TryGetCachedHeapGraph(CancellationToken cancellationToken = default) => _heapGraph.TryGetCachedOrOnDisk(cancellationToken);

    private IReadOnlyList<HeapTypeStat> BuildHistogram(CancellationToken cancellationToken)
    {
        if (TryGetCachedHeapGraph(cancellationToken) is not { } graph)
        {
            return HeapWalk.Histogram(GetDumpHeap(cancellationToken), cancellationToken);
        }

        var rows = graph.Histogram();
        var stats = new List<HeapTypeStat>(rows.Length);
        foreach ((string typeName, long count, ulong totalSize) in rows)
        {
            if (count > 0)
            {
                stats.Add(new HeapTypeStat(typeName, count, totalSize));
            }
        }
        stats.Sort((a, b) => b.TotalSize.CompareTo(a.TotalSize));
        return stats;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _dominators.Value?.Dispose();
        _inbound.Value?.Dispose();
        _heapGraph.Dispose();
        _dumpHeap.Value?.Dispose();
        Runtime.Dispose();
        _dataTarget.Dispose();
        if (_ownsCacheDirectory)
        {
            TryDeleteDirectory(CacheDirectory);
        }
    }

    private static (DataTarget DataTarget, ClrInfo ClrInfo, ClrRuntime Runtime) LoadRuntime(string dumpPath)
    {
        // Try local DACs first with symbol-server downloads disabled so offline machines never hang or fail
        // contacting msdl.microsoft.com when the matching runtime is already on disk.
        DataTarget offline = DataTarget.LoadDump(dumpPath, new DataTargetOptions { SymbolPaths = [] });
        try
        {
            if (offline.ClrVersions.Length == 0)
            {
                throw new DumpAnalysisException("No .NET runtime was found in this dump. Sherlock analyzes managed CLR dumps.");
            }
            ClrInfo clrInfo = offline.ClrVersions[0];
            if (TryCreateLocalRuntime(clrInfo, dumpPath) is { } localRuntime)
            {
                return (offline, clrInfo, localRuntime);
            }
        }
        catch
        {
            offline.Dispose();
            throw;
        }
        offline.Dispose();

        // Cross-machine dump whose DAC isn't installed locally: fall back to ClrMD's symbol cache/server.
        DataTarget online = DataTarget.LoadDump(dumpPath);
        try
        {
            if (online.ClrVersions.Length == 0)
            {
                throw new DumpAnalysisException("No .NET runtime was found in this dump. Sherlock analyzes managed CLR dumps.");
            }
            ClrInfo clrInfo = online.ClrVersions[0];
            return (online, clrInfo, clrInfo.CreateRuntime());
        }
        catch
        {
            online.Dispose();
            throw;
        }
    }

    internal static ClrRuntime? TryCreateLocalRuntime(ClrInfo clrInfo, string dumpPath)
    {
        foreach (string dacPath in LocalDacCandidates(clrInfo, dumpPath))
        {
            try
            {
                return clrInfo.CreateRuntime(dacPath, ignoreMismatch: false);
            }
            catch
            {
                // Version/architecture mismatch or unreadable DAC: try the next candidate.
            }
        }
        return null;
    }

    internal static IEnumerable<string> LocalDacCandidates(ClrInfo clrInfo, string dumpPath)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? moduleDir = Path.GetDirectoryName(clrInfo.ModuleInfo.FileName);
        string? dumpDir = Path.GetDirectoryName(dumpPath);
        string runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();

        foreach (DebugLibraryInfo lib in clrInfo.DebuggingLibraries.Where(l => l.Kind == DebugLibraryKind.Dac && !string.IsNullOrEmpty(l.FileName)))
        {
            string fileName = lib.FileName;
            if (Path.IsPathRooted(fileName))
            {
                if (seen.Add(fileName) && File.Exists(fileName))
                {
                    yield return fileName;
                }
                fileName = Path.GetFileName(fileName);
            }

            foreach (string? dir in new[] { moduleDir, dumpDir, runtimeDir })
            {
                if (string.IsNullOrEmpty(dir))
                {
                    continue;
                }
                string candidate = Path.Combine(dir, fileName);
                if (seen.Add(candidate) && File.Exists(candidate))
                {
                    yield return candidate;
                }
            }
        }
    }

    private static string CreateTempCacheDirectory()
    {
        string path = Directory.CreateTempSubdirectory("sherlock-heap-").FullName;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
