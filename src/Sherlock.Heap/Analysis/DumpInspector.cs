using System.Linq;
using Microsoft.Diagnostics.Runtime;
using Sherlock.Storage;

namespace Sherlock.Heap.Analysis;

/// <summary>Builds the high-level <see cref="DumpInfo"/> summary.</summary>
internal static class DumpInspector
{
    public static DumpInfo Inspect(string dumpPath, ClrRuntime runtime)
    {
        ClrHeap heap = runtime.Heap;
        IDataReader reader = runtime.DataTarget.DataReader;

        ulong totalHeap = 0;
        int heapCount = 0;
        foreach (ClrSubHeap subHeap in heap.SubHeaps)
        {
            heapCount++;
            foreach (ClrSegment segment in subHeap.Segments)
            {
                totalHeap += segment.Length;
            }
        }

        int moduleCount = runtime.EnumerateModules().Count();
        int processId = reader.ProcessId;

        return new DumpInfo(
            DumpPath: dumpPath,
            FileSizeBytes: MappedFile.Stat(dumpPath).Length,
            ClrFlavor: runtime.ClrInfo.Flavor.ToString(),
            ClrVersion: runtime.ClrInfo.Version.ToString(),
            Architecture: reader.Architecture.ToString(),
            Platform: reader.TargetPlatform.ToString(),
            ProcessId: processId == 0 ? null : processId,
            ServerGc: heap.IsServer,
            HeapCount: heapCount,
            TotalHeapBytes: totalHeap,
            ThreadCount: runtime.Threads.Length,
            ModuleCount: moduleCount);
    }
}
