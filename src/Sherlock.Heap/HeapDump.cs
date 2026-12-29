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
    /// When null, a temporary directory is created and removed when the dump is disposed. Each open dump needs its own:
    /// two that share one, even two openings of the same file, replace each other's caches and fail.</summary>
    public string? CacheDirectory { get; init; }
}

/// <summary>An opened dump's managed heap. Queries may run on several threads at once: each cached analysis is
/// computed once, and concurrent callers wait for it. Dispose it only when no query is running: queries read mapped
/// files, and unmapping one in use crashes the process. Later queries throw <see cref="ObjectDisposedException"/>.</summary>
/// <remarks>Queries that walk the heap throw <see cref="DumpAnalysisException"/> when the dump was taken during a
/// garbage collection, and <see cref="InvalidDataException"/> when its heap is damaged.</remarks>
public sealed class HeapDump : IDisposable
{
    private readonly ClrRuntime _runtime;
    private readonly bool _ownsCacheDirectory;
    private readonly Once<DumpInfo> _info = new();
    private readonly Once<IReadOnlyList<ModuleInfo>> _modules = new();
    private readonly Once<IReadOnlyList<SegmentInfo>> _segments = new();
    private readonly Once<HeapGenerations> _generations = new();
    private readonly Once<IReadOnlyList<ThreadInfo>> _threads = new();
    private readonly Once<IReadOnlyList<ExceptionInfo>> _exceptions = new();
    private readonly Once<IReadOnlyList<HeapTypeStat>> _histogram = new();
    private readonly Once<FinalizerReport> _finalizers = new();
    private readonly Once<DumpHeap> _dumpHeap = new();
    private readonly Once<HeapGraph> _heapGraph = new();
    private readonly Once<InboundIndex> _inbound = new();
    private readonly Once<DominatorTree> _dominators = new();
    private bool _disposed;

    private HeapDump(string path, ClrRuntime runtime, string cacheDirectory, bool ownsCacheDirectory)
    {
        DumpPath = path;
        CacheDirectory = cacheDirectory;
        _runtime = runtime;
        _ownsCacheDirectory = ownsCacheDirectory;
    }

    /// <summary>The dump file's full path.</summary>
    public string DumpPath { get; }

    /// <summary>Where this dump's analysis caches and scratch files go. Allow about 100 bytes of disk for each object on
    /// the heap. On a full disk a query throws <see cref="IOException"/>, as long as the file system can reserve space, as
    /// local ones can.</summary>
    public string CacheDirectory { get; }

    /// <summary>ClrMD's view of the same dump, for anything not covered here. The dump owns it: don't dispose it, or use it
    /// once the dump is disposed.</summary>
    public ClrRuntime Runtime
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _runtime;
        }
    }

    /// <summary>Opens a dump of a 64-bit .NET process: a Windows minidump, or a Linux or macOS core. Analyses run when
    /// they're first asked for.</summary>
    /// <exception cref="FileNotFoundException">There's no file at <paramref name="path"/>.</exception>
    /// <exception cref="DumpAnalysisException">The file isn't a complete dump, holds no .NET runtime, or needs the
    /// debugging library (DAC) of a runtime that isn't on this machine and can't be downloaded.</exception>
    public static HeapDump Open(string path, HeapDumpOptions? options = null)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Dump file not found.", path);
        }
        path = Path.GetFullPath(path);
        string? cacheDirectory = string.IsNullOrWhiteSpace(options?.CacheDirectory) ? null : Path.GetFullPath(options.CacheDirectory);

        ClrRuntime runtime;
        try
        {
            runtime = LoadRuntime(path);
        }
        // An I/O error isn't the dump's fault, unless it's that the file ends too soon.
        catch (Exception ex) when (ex is EndOfStreamException or not (DumpAnalysisException or IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            throw new DumpAnalysisException($"'{path}' can't be read as a dump: {ex.Message}", ex);
        }
        try
        {
            return new HeapDump(path, runtime, cacheDirectory ?? Directory.CreateTempSubdirectory("sherlock-heap-").FullName,
                ownsCacheDirectory: cacheDirectory is null);
        }
        catch
        {
            Close(runtime);
            throw;
        }
    }

    /// <summary>The dump and its runtime at a glance.</summary>
    public DumpInfo Info => Get(_info, () => DumpInspector.Inspect(DumpPath, Runtime));

    /// <summary>Loaded modules, by file name.</summary>
    public IReadOnlyList<ModuleInfo> Modules => Get(_modules, () => RuntimeAnalyzer.GetModules(Runtime));

    /// <summary>The GC heap's segments, by kind and address.</summary>
    public IReadOnlyList<SegmentInfo> Segments => Get(_segments, () => RuntimeAnalyzer.GetSegments(Runtime));

    /// <summary>Bytes of the GC heap in each generation.</summary>
    public HeapGenerations Generations => Get(_generations, () => RuntimeAnalyzer.GetGenerations(Runtime));

    /// <summary>Managed threads with their stacks.</summary>
    public IReadOnlyList<ThreadInfo> Threads => Get(_threads, () => ThreadAnalyzer.GetThreads(Runtime));

    /// <inheritdoc cref="GetExceptions"/>
    public IReadOnlyList<ExceptionInfo> Exceptions => GetExceptions();

    /// <inheritdoc cref="GetFinalizers"/>
    public FinalizerReport Finalizers => GetFinalizers();

    /// <inheritdoc cref="GetHistogram"/>
    public IReadOnlyList<HeapTypeStat> Histogram => GetHistogram();

    /// <inheritdoc cref="GetDominators"/>
    public DominatorTree Dominators => GetDominators();

    /// <summary>Exception objects on the heap, those being thrown on a thread first.</summary>
    public IReadOnlyList<ExceptionInfo> GetExceptions(CancellationToken cancellationToken = default) =>
        Get(_exceptions, () => ExceptionAnalyzer.FindExceptions(this, cancellationToken), cancellationToken);

    /// <summary>Objects still registered for finalization, by type.</summary>
    public FinalizerReport GetFinalizers(CancellationToken cancellationToken = default) =>
        Get(_finalizers, () => FinalizerAnalyzer.Analyze(Runtime, cancellationToken), cancellationToken);

    /// <summary>Objects by type, largest first, with free space as a type named "Free". Comes from the heap graph when one is
    /// cached; otherwise walks the heap.</summary>
    public IReadOnlyList<HeapTypeStat> GetHistogram(CancellationToken cancellationToken = default) =>
        Get(_histogram, () => TryGetCachedHeapGraph(cancellationToken)?.Histogram()
            ?? HeapWalk.Histogram(GetDumpHeap(cancellationToken), cancellationToken), cancellationToken);

    /// <summary>What each object keeps alive. The first call builds the heap graph and the tree into the cache; later ones,
    /// and later openings with the same <see cref="HeapDumpOptions.CacheDirectory"/>, reuse them.</summary>
    public DominatorTree GetDominators(CancellationToken cancellationToken = default) =>
        Get(_dominators, () => DominatorAnalyzer.Build(this, cancellationToken), cancellationToken);

    /// <summary>What keeps the object at <paramref name="address"/> alive: every GC root that reaches it, each with a
    /// shortest path. Empty when none does, or when no object starts there. The first call builds the heap graph and an
    /// index of referrers into the cache.</summary>
    public IReadOnlyList<GcRootPath> Roots(ulong address, CancellationToken cancellationToken = default) =>
        RootAnalyzer.Find(GetHeapGraph(cancellationToken), GetInbound(cancellationToken), CacheDirectory, address, cancellationToken);

    /// <summary>The largest objects whose type name contains <paramref name="filter"/>, or equals it when
    /// <paramref name="exact"/>, with totals over every match.</summary>
    public InstanceListing Instances(string filter, int limit = 20, bool exact = false, CancellationToken cancellationToken = default) =>
        HeapAnalyzer.ListInstances(this, filter, limit, exact, cancellationToken);

    /// <summary>How many instances of exactly <paramref name="typeName"/> fall in each size range. The first call builds
    /// the heap graph into the cache.</summary>
    public IReadOnlyList<SizeBucket> SizeDistribution(string typeName, CancellationToken cancellationToken = default) =>
        GetHeapGraph(cancellationToken).SizeDistribution(typeName, cancellationToken);

    /// <summary>String values that occur more than once, those wasting the most memory first.</summary>
    public IReadOnlyList<DuplicateString> DuplicateStrings(int limit = 20, CancellationToken cancellationToken = default) =>
        HeapAnalyzer.FindDuplicateStrings(this, limit, cancellationToken);

    /// <summary>Delegates with at least <paramref name="minSubscribers"/> handlers, the most first: events nobody
    /// unsubscribes from keep every subscriber alive.</summary>
    public IReadOnlyList<EventSubscription> EventHandlerLeaks(int minSubscribers = 16, int limit = 25, CancellationToken cancellationToken = default) =>
        EventHandlerAnalyzer.Analyze(this, minSubscribers, limit, cancellationToken);

    /// <summary>A preview of the object at <paramref name="address"/>: its string, first elements, or fields.</summary>
    /// <exception cref="DumpAnalysisException">No managed object starts there.</exception>
    public ObjectDetail Inspect(ulong address) => new ObjectInspector(Runtime).Inspect(address);

    /// <summary>The object at <paramref name="address"/> as a value to expand with <see cref="InspectChildren"/>.</summary>
    /// <exception cref="DumpAnalysisException">No managed object starts there.</exception>
    public ObjectValue InspectValue(ulong address) => new ObjectInspector(Runtime).InspectValue(address);

    /// <summary>A page of a value's fields, or of a collection's elements: at most 1024. <paramref name="raw"/> lists a
    /// collection's own fields instead of its elements.</summary>
    /// <exception cref="DumpAnalysisException">The value isn't in this dump.</exception>
    public InspectionPage InspectChildren(ObjectValue value, int startIndex = 0, int count = 64, bool raw = false) =>
        new ObjectInspector(Runtime).InspectChildren(value, startIndex, count, raw);

    /// <summary>The heap's segments and types, with its bytes mapped from the dump, for parallel walks.</summary>
    internal DumpHeap GetDumpHeap(CancellationToken cancellationToken = default) =>
        Get(_dumpHeap, () => DumpHeap.Open(DumpPath, Runtime), cancellationToken);

    /// <summary>The object graph, from the cache or built into it.</summary>
    internal HeapGraph GetHeapGraph(CancellationToken cancellationToken = default) =>
        Get(_heapGraph, () => HeapGraphStore.TryLoad(GraphPath, DumpPath) ?? BuildHeapGraph(cancellationToken), cancellationToken);

    /// <summary>The object graph if the cache has one. Doesn't build it, but waits for a build in progress.</summary>
    internal HeapGraph? TryGetCachedHeapGraph(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _heapGraph.TryGet(() => HeapGraphStore.TryLoad(GraphPath, DumpPath), cancellationToken);
    }

    /// <summary>Who references each object, from the cache or built into it from the heap graph.</summary>
    internal InboundIndex GetInbound(CancellationToken cancellationToken = default) =>
        Get(_inbound, () => InboundIndex.Open(GetHeapGraph(cancellationToken), Path.Combine(CacheDirectory, "inbound.slab"), cancellationToken), cancellationToken);

    private string GraphPath => Path.Combine(CacheDirectory, "heapgraph.slab");

    // The graph is written to the cache as it's built, then mapped like any cached graph.
    private HeapGraph BuildHeapGraph(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(CacheDirectory);
        HeapGraphBuilder.Build(GetDumpHeap(cancellationToken), DumpPath, GraphPath, cancellationToken);
        return HeapGraphStore.Load(GraphPath, DumpPath) ?? throw new InvalidDataException($"The heap graph written to '{GraphPath}' doesn't match its dump.");
    }

    // Checked before every query: once the dump is closed, reading ClrMD or a mapped file crashes instead of throwing.
    private T Get<T>(Once<T> result, Func<T> compute, CancellationToken cancellationToken = default) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        return result.Get(compute, cancellationToken);
    }

    /// <summary>Closes the dump, and deletes its caches when it was opened without a cache directory. No query may be
    /// running.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _dominators.Value?.Dispose();
        _inbound.Value?.Dispose();
        _heapGraph.TryGet(() => null)?.Dispose(); // waits for a build in progress, which reads the mapped dump
        _dumpHeap.Value?.Dispose();
        Close(_runtime);
        if (_ownsCacheDirectory)
        {
            try { Directory.Delete(CacheDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void Close(ClrRuntime runtime)
    {
        runtime.Dispose();
        runtime.DataTarget.Dispose();
    }

    private static ClrRuntime LoadRuntime(string dumpPath)
    {
        // Local DACs first, with downloads off, so an offline machine never hangs or fails contacting the symbol server
        // when the matching runtime is already on disk.
        DataTarget offline = DataTarget.LoadDump(dumpPath, new DataTargetOptions { SymbolPaths = [] });
        try
        {
            if (offline.ClrVersions.Length == 0)
            {
                throw new DumpAnalysisException("No .NET runtime was found in this dump. Sherlock analyzes managed CLR dumps.");
            }
            if (TryCreateLocalRuntime(offline.ClrVersions[0], dumpPath) is { } runtime)
            {
                return runtime;
            }
        }
        catch
        {
            offline.Dispose();
            throw;
        }
        offline.Dispose();

        // A dump from another machine, whose DAC isn't installed here: fall back to ClrMD's symbol cache and server.
        DataTarget online = DataTarget.LoadDump(dumpPath);
        try
        {
            return CreateDownloadedRuntime(online.ClrVersions[0], dumpPath);
        }
        catch
        {
            online.Dispose();
            throw;
        }
    }

    // ClrMD reports a DAC it can't find or download in terms of its own options; name the file to provide instead. It
    // wraps the failure when something other than .NET wrote the dump.
    private static ClrRuntime CreateDownloadedRuntime(ClrInfo clrInfo, string dumpPath)
    {
        try
        {
            return clrInfo.CreateRuntime();
        }
        catch (Exception ex)
        {
            IDataReader reader = clrInfo.DataTarget.DataReader;
            bool missing = (ex is ClrDiagnosticsException ? ex.InnerException : ex) is FileNotFoundException or InvalidOperationException;
            if (!missing || !RuntimeInformation.IsOSPlatform(reader.TargetPlatform) || reader.Architecture != RuntimeInformation.ProcessArchitecture)
            {
                throw new DumpAnalysisException($"The .NET runtime in this dump can't be read here: {ex.Message}", ex);
            }
            string dac = clrInfo.Flavor == ClrFlavor.Desktop ? "mscordacwks.dll"
                : OperatingSystem.IsWindows() ? "mscordaccore.dll"
                : OperatingSystem.IsMacOS() ? "libmscordaccore.dylib"
                : "libmscordaccore.so";
            throw new DumpAnalysisException($"Reading this dump needs {dac} from the runtime it was taken on, which isn't on this machine and couldn't be " +
                $"downloaded. Copy it from the folder of '{clrInfo.ModuleInfo.FileName}', where the process ran, to '{Path.GetDirectoryName(dumpPath)}'.", ex);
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

    private static IEnumerable<string> LocalDacCandidates(ClrInfo clrInfo, string dumpPath)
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
}
