using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers;
using Sherlock.Core.Profiling;
using Sherlock.Heap;
using Sherlock.Storage;

namespace Sherlock.Core.Collection;

/// <summary>
/// Samples managed allocations (~100 KiB per tick) over EventPipe without injecting the native profiler.
/// Writes the same <c>provenance.slab</c> format as the profiler so every allocation view works identically.
/// </summary>
public sealed class AllocationSampler : IDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);
    private const int MaxFrames = 64;

    private readonly EventPipeSession _session;
    private readonly Task _reader;
    private readonly Lock _lock = new();
    private readonly Dictionary<SiteKey, SiteTotals> _sites = [];
    private readonly Dictionary<string, Guid> _moduleIds = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid Module, string Name), MethodFrame> _frames = [];
    private uint _nextSyntheticToken = 1;
    private long _sampleCount;
    private long _totalBytes;
    private int _stopped;
    private int _disposed;

    public int Pid { get; }

    private AllocationSampler(int pid, EventPipeSession session)
    {
        Pid = pid;
        _session = session;
        _reader = Task.Run(Read);
    }

    public long SampleCount => Volatile.Read(ref _sampleCount);
    public long TotalBytes => Volatile.Read(ref _totalBytes);

    /// <summary>Starts a live EventPipe allocation sampling session on <paramref name="pid"/>.</summary>
    /// <exception cref="DumpAnalysisException">The process has no reachable diagnostics port or did not respond.</exception>
    public static AllocationSampler Start(int pid)
    {
        EventPipeSession session;
        try
        {
            var provider = new EventPipeProvider(
                ClrTraceEventParser.ProviderName,
                EventLevel.Verbose,
                (long)(ClrTraceEventParser.Keywords.GC |
                       ClrTraceEventParser.Keywords.Jit |
                       ClrTraceEventParser.Keywords.Loader |
                       ClrTraceEventParser.Keywords.NGen |
                       ClrTraceEventParser.Keywords.StartEnumeration));
            using var timeout = new CancellationTokenSource(CommandTimeout);
            session = new DiagnosticsClient(pid)
                .StartEventPipeSessionAsync([provider], requestRundown: false, circularBufferMB: 64, timeout.Token)
                .GetAwaiter().GetResult();
        }
        catch (OperationCanceledException ex)
        {
            throw new DumpAnalysisException(
                $"Allocation sampling is unavailable for process {pid}: it did not respond within {CommandTimeout.TotalSeconds:0} seconds.", ex);
        }
        catch (Exception ex)
        {
            throw new DumpAnalysisException($"Allocation sampling is unavailable for process {pid}: {ex.Message}", ex);
        }

        return new AllocationSampler(pid, session);
    }

    /// <summary>Samples allocations from <paramref name="pid"/> for <paramref name="duration"/> and writes a profile slab.</summary>
    public static void Collect(int pid, TimeSpan duration, string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        using AllocationSampler sampler = Start(pid);
        try
        {
            Task.Delay(duration, cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stop cleanly and still persist what was sampled before cancellation, unless caller wants abort.
            sampler.Stop();
            throw;
        }
        sampler.Stop();
        sampler.WriteSnapshot(outputPath);
    }

    /// <summary>Writes the allocations sampled so far to <paramref name="outputPath"/>.</summary>
    public void WriteSnapshot(string outputPath)
    {
        List<(MethodFrame[] Frames, string TypeName, long Bytes, long Count)> snapshot;
        lock (_lock)
        {
            snapshot = new List<(MethodFrame[], string, long, long)>(_sites.Count);
            foreach (KeyValuePair<SiteKey, SiteTotals> entry in _sites)
            {
                snapshot.Add((entry.Key.Frames, entry.Key.TypeName, entry.Value.Bytes, entry.Value.Count));
            }
        }

        var provenance = new ProvenanceWriter();
        foreach ((MethodFrame[] frames, string typeName, long bytes, long count) in snapshot)
        {
            uint stackId = provenance.InternStack(frames);
            uint typeId = provenance.InternType(typeName);
            provenance.AddAllocation(stackId, typeId, (ulong)Math.Max(bytes, 0), (ulong)Math.Max(count, 0), 0, 0);
        }

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var container = new ContainerWriter(SlabKind.Profile, ProfileFormat.Version);
        provenance.WriteTo(container);
        container.Save(outputPath);
    }

    /// <summary>Stops the EventPipe session and waits for buffered events to drain.</summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            _reader.Wait(DrainTimeout);
            return;
        }
        try
        {
            _session.Stop();
        }
        catch (Exception)
        {
            // Target may have already exited.
        }
        _reader.Wait(DrainTimeout);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        Stop();
        _session.Dispose();
    }

    private void Read()
    {
        try
        {
            using TraceLogEventSource source = TraceLog.CreateFromEventPipeSession(_session);
            source.Clr.GCAllocationTick += e =>
            {
                long bytes = e.AllocationAmount64 > 0 ? e.AllocationAmount64 : e.AllocationAmount;
                if (bytes <= 0)
                {
                    return;
                }
                string typeName = string.IsNullOrEmpty(e.TypeName) ? "<unknown>" : e.TypeName;
                MethodFrame[] frames = ExtractFrames(e.CallStack());
                Record(frames, typeName, bytes);
            };
            source.Process();
        }
        catch (Exception)
        {
            // The stream ends abruptly when the target exits or the session is stopped.
        }
    }

    private MethodFrame[] ExtractFrames(TraceCallStack? callStack)
    {
        if (callStack is null)
        {
            return [];
        }

        // CallStack walks leaf -> root; Sherlock stores root -> leaf (capped at MaxFrames).
        var leafToRoot = new List<MethodFrame>(16);
        for (TraceCallStack? cs = callStack; cs is not null && leafToRoot.Count < MaxFrames; cs = cs.Caller)
        {
            TraceCodeAddress? code = cs.CodeAddress;
            TraceMethod? method = code?.Method;
            string? fullName = method?.FullMethodName;
            if (string.IsNullOrEmpty(fullName))
            {
                continue;
            }
            string module = code?.ModuleFile?.Name ?? "";
            uint token = method is { MethodToken: > 0 } ? (uint)method.MethodToken : 0;
            leafToRoot.Add(InternFrame(fullName, module, token));
        }

        if (leafToRoot.Count == 0)
        {
            return [];
        }
        leafToRoot.Reverse();
        return [.. leafToRoot];
    }

    private MethodFrame InternFrame(string fullName, string module, uint token)
    {
        lock (_lock)
        {
            Guid mvid = ModuleGuid(module);
            if (_frames.TryGetValue((mvid, fullName), out MethodFrame? existing))
            {
                return existing;
            }
            uint effectiveToken = token != 0 ? token : 0x80000000u | _nextSyntheticToken++;
            MethodFrame frame = ParseMethodFrame(fullName, module, mvid, effectiveToken);
            _frames[(mvid, fullName)] = frame;
            return frame;
        }
    }

    private Guid ModuleGuid(string module)
    {
        if (_moduleIds.TryGetValue(module, out Guid id))
        {
            return id;
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"sherlock-sample:{module}"));
        id = new Guid(hash.AsSpan(0, 16));
        _moduleIds[module] = id;
        return id;
    }

    private void Record(MethodFrame[] frames, string typeName, long bytes)
    {
        var key = new SiteKey(frames, typeName);
        lock (_lock)
        {
            if (!_sites.TryGetValue(key, out SiteTotals? totals))
            {
                totals = new SiteTotals();
                _sites[key] = totals;
            }
            totals.Bytes += bytes;
            totals.Count++;
        }
        Interlocked.Increment(ref _sampleCount);
        Interlocked.Add(ref _totalBytes, bytes);
    }

    /// <summary>Splits a TraceEvent <c>FullMethodName</c> (e.g. <c>App.Orders.Create(int, System.String)</c>) into
    /// <see cref="MethodFrame"/> parts.</summary>
    internal static MethodFrame ParseMethodFrame(string fullName, string module, Guid mvid, uint token)
    {
        string parameters = "";
        int paramStart = FindParameterListStart(fullName);
        string withoutParams;
        if (paramStart >= 0)
        {
            parameters = fullName[paramStart..];
            withoutParams = fullName[..paramStart];
        }
        else
        {
            withoutParams = fullName;
        }

        // Handle .ctor / .cctor suffixes cleanly.
        string name;
        string owner;
        if (withoutParams.EndsWith("..ctor", StringComparison.Ordinal))
        {
            name = ".ctor";
            owner = withoutParams[..^6];
        }
        else if (withoutParams.EndsWith("..cctor", StringComparison.Ordinal))
        {
            name = ".cctor";
            owner = withoutParams[..^7];
        }
        else
        {
            int methodDot = LastTopLevelDot(withoutParams);
            if (methodDot > 0)
            {
                owner = withoutParams[..methodDot];
                name = withoutParams[(methodDot + 1)..];
            }
            else
            {
                owner = "";
                name = withoutParams;
            }
        }

        string ns = "";
        string type = owner;
        if (owner.Length > 0)
        {
            int nsDot = LastNamespaceDot(owner);
            if (nsDot > 0)
            {
                ns = owner[..nsDot];
                type = owner[(nsDot + 1)..];
            }
        }

        return new MethodFrame(mvid, module, token, ns, type, name, "", parameters, parameters, "", "", null);
    }

    private static int FindParameterListStart(string fullName)
    {
        if (fullName.Length == 0 || fullName[^1] != ')')
        {
            return -1;
        }
        int depth = 0;
        for (int i = fullName.Length - 1; i >= 0; i--)
        {
            char c = fullName[i];
            if (c == ')') depth++;
            else if (c == '(' && --depth == 0) return i;
        }
        return -1;
    }

    private static int LastTopLevelDot(string text)
    {
        int angle = 0, bracket = 0;
        for (int i = text.Length - 1; i >= 0; i--)
        {
            switch (text[i])
            {
                case '>': angle++; break;
                case '<': if (angle > 0) angle--; break;
                case ']': bracket++; break;
                case '[': if (bracket > 0) bracket--; break;
                case '.' when angle == 0 && bracket == 0: return i;
            }
        }
        return -1;
    }

    private static int LastNamespaceDot(string owner)
    {
        // Stop before nested-type '+' or generic arguments '<' / '[' so we split the outermost type's namespace.
        int limit = owner.Length;
        for (int i = 0; i < owner.Length; i++)
        {
            if (owner[i] is '+' or '<' or '[')
            {
                limit = i;
                break;
            }
        }
        return owner.LastIndexOf('.', limit > 0 ? limit - 1 : 0);
    }

    private sealed class SiteTotals
    {
        public long Bytes;
        public long Count;
    }

    private readonly struct SiteKey(MethodFrame[] frames, string typeName) : IEquatable<SiteKey>
    {
        public readonly MethodFrame[] Frames = frames;
        public readonly string TypeName = typeName;

        public bool Equals(SiteKey other)
        {
            if (!string.Equals(TypeName, other.TypeName, StringComparison.Ordinal) || Frames.Length != other.Frames.Length)
            {
                return false;
            }
            for (int i = 0; i < Frames.Length; i++)
            {
                if (!ReferenceEquals(Frames[i], other.Frames[i]) && !Frames[i].Equals(other.Frames[i]))
                {
                    return false;
                }
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is SiteKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(TypeName, StringComparer.Ordinal);
            foreach (MethodFrame frame in Frames)
            {
                hash.Add(frame);
            }
            return hash.ToHashCode();
        }
    }
}
