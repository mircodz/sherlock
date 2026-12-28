using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Diagnostics.Runtime;

namespace Sherlock.Heap.Analysis;

/// <summary>Summarizes objects still registered for finalization, grouped by type.</summary>
internal static class FinalizerAnalyzer
{
    public static FinalizerReport Analyze(ClrRuntime runtime, CancellationToken cancellationToken)
    {
        var byType = new Dictionary<string, (long Count, ulong Bytes)>(StringComparer.Ordinal);
        long total = 0;
        ulong totalBytes = 0;

        foreach (ClrObject obj in runtime.Heap.EnumerateFinalizableObjects())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (obj.Type is not { } type)
            {
                continue;
            }

            string name = type.Name ?? "<unknown>";
            (long Count, ulong Bytes) cur = byType.GetValueOrDefault(name);
            byType[name] = (cur.Count + 1, cur.Bytes + obj.Size);
            total++;
            totalBytes += obj.Size;
        }

        List<FinalizableTypeStat> ranked = byType
            .Select(kv => new FinalizableTypeStat(kv.Key, kv.Value.Count, kv.Value.Bytes))
            .OrderByDescending(s => s.Count)
            .ToList();

        return new FinalizerReport(total, totalBytes, ranked);
    }
}
