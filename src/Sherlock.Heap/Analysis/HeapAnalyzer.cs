using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Diagnostics.Runtime;

namespace Sherlock.Heap.Analysis;

/// <summary>Lists instances and finds duplicate strings.</summary>
internal static class HeapAnalyzer
{
    private const int MaxValueLength = 65536;
    private const int PreviewLength = 256;

    /// <summary>The cached graph's largest matches when there is a graph, otherwise a parallel walk's. Previews are read for
    /// those listed only.</summary>
    public static InstanceListing ListInstances(HeapDump dump, string typeFilter, int limit, bool exact, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(typeFilter);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        cancellationToken.ThrowIfCancellationRequested();
        InstanceListing listing = dump.TryGetCachedHeapGraph(cancellationToken)?.ListInstances(typeFilter, limit, exact, cancellationToken)
            ?? HeapWalk.Instances(dump.GetDumpHeap(cancellationToken),
                name => exact ? name == typeFilter : name.Contains(typeFilter, StringComparison.OrdinalIgnoreCase), limit, cancellationToken);

        ClrHeap heap = dump.Runtime.Heap;
        var instances = new List<ObjectInstance>(listing.Instances.Count);
        foreach (ObjectInstance instance in listing.Instances)
        {
            cancellationToken.ThrowIfCancellationRequested();
            instances.Add(instance with { Preview = Preview(heap.GetObject(instance.Address)) });
        }
        return listing with { Instances = instances };
    }

    /// <summary>The strings wasting the most bytes, (count - 1) * size, then by address. A parallel walk compares values by
    /// a hash of their characters, so only those returned are read. Scratch files grow with the number of strings; memory
    /// doesn't.</summary>
    public static IReadOnlyList<DuplicateString> FindDuplicateStrings(HeapDump dump, int limit, CancellationToken cancellationToken)
    {
        long strings = dump.GetHistogram(cancellationToken).FirstOrDefault(t => t.TypeName == "System.String")?.Count ?? 0;
        Directory.CreateDirectory(dump.CacheDirectory);
        StringDuplicates.Group[] groups = StringDuplicates.Find(dump.GetDumpHeap(cancellationToken), strings, dump.CacheDirectory, limit, cancellationToken);
        ClrHeap heap = dump.Runtime.Heap;
        return [.. groups.Select(g => new DuplicateString(heap.GetObject(g.Address).AsString(MaxValueLength) ?? "", g.Count, (ulong)g.Count * g.Size, g.Wasted))];
    }

    // Strings are escaped so control characters in the dump can't drive the terminal.
    private static string? Preview(ClrObject obj)
    {
        if (obj.Type?.IsString == true)
        {
            return obj.AsString(PreviewLength + 1) is { } text ? Printable.Escape(text, PreviewLength, '"') : null;
        }
        return obj.IsArray ? $"length {obj.AsArray().Length.ToString("N0", CultureInfo.InvariantCulture)}" : null;
    }
}
