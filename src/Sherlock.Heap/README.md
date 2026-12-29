# Sherlock.Heap

Fast analysis of the managed heap in .NET memory dumps. It's the engine behind
[Sherlock](https://github.com/mircodz/sherlock), built on [ClrMD](https://github.com/microsoft/clrmd): on a 14-core
laptop, a histogram of a 4 GB heap takes 0.5 s, against 7 s with ClrMD.

```bash
dotnet add package Sherlock.Heap
```

## Usage

```csharp
using Sherlock.Heap;

using HeapDump dump = HeapDump.Open("app.dmp");

// What fills the heap?
foreach (HeapTypeStat type in dump.Histogram.Take(10))
{
    Console.WriteLine($"{type.TotalSize,12:N0} B  {type.Count,9:N0}  {type.TypeName}");
}

// What retains the most memory, and what keeps it alive?
DominatorNode largest = dump.Dominators.TopDominators(1)[0];
Console.WriteLine($"{largest.TypeName} retains {largest.RetainedSize:N0} B");
foreach (GcRootPath path in dump.Roots(largest.Address))
{
    Console.WriteLine($"{path.Root.Kind} → {string.Join(" → ", path.Path.Select(node => node.TypeName))}");
}
```

## Queries

| Member | Answers |
|---|---|
| `Histogram` | objects by type |
| `Instances`, `SizeDistribution` | a type's largest objects, and how its sizes spread |
| `Inspect` | an object's fields, text, or elements |
| `Roots` | what keeps an object alive |
| `Dominators` | what each object retains |
| `DuplicateStrings` | strings stored more than once |
| `EventHandlerLeaks`, `Finalizers`, `Exceptions` | events with many subscribers, finalizable objects, exceptions |
| `Info`, `Threads`, `Modules`, `Segments`, `Generations` | the process and the layout of its heap |
| `Runtime` | ClrMD's `ClrRuntime`, for everything else |

## Notes

- Queries can run on several threads at once. Dispose the dump only when none is running.
- `Roots` and `Dominators` build indexes on disk, about 100 bytes per object on the heap. Set
  `HeapDumpOptions.CacheDirectory` to keep them between runs, with a separate directory for each open dump.
- Until 1.0, the API can change in any minor version.
