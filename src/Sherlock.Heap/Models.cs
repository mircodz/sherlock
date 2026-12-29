using System.Collections.Generic;

namespace Sherlock.Heap;

/// <summary>High-level summary of the dump and its runtime.</summary>
public sealed record DumpInfo(
    string DumpPath,
    long FileSizeBytes,
    string ClrFlavor,
    string ClrVersion,
    string Architecture,
    string Platform,
    int? ProcessId,
    bool ServerGc,
    int HeapCount,
    ulong TotalHeapBytes,
    int ThreadCount,
    int ModuleCount);

/// <summary>Objects of one type: how many, and their total shallow size.</summary>
public sealed record HeapTypeStat(
    string TypeName,
    long Count,
    ulong TotalSize)
{
    public ulong AverageSize => Count == 0 ? 0 : TotalSize / (ulong)Count;
}

/// <summary>Count and total bytes of instances falling into a shallow-size range.</summary>
public sealed record SizeBucket(
    string Label,
    long Count,
    ulong TotalBytes);

/// <summary>One object. <c>Preview</c> is a string's text, escaped for display, or an array's length.</summary>
public sealed record ObjectInstance(
    ulong Address,
    string TypeName,
    ulong Size,
    string? Preview);

/// <summary>The largest matching objects, and totals over every match.</summary>
public sealed record InstanceListing(
    IReadOnlyList<ObjectInstance> Instances,
    long TotalMatched,
    ulong TotalMatchedSize);

/// <summary>One instance field of an inspected object.</summary>
public sealed record FieldValue(
    string Name,
    string TypeName,
    string Value,
    int Offset);

/// <summary>A bounded object preview: string contents, collection elements, or instance fields.</summary>
public sealed record ObjectDetail(
    ulong Address,
    string TypeName,
    ulong Size,
    bool IsArray,
    string? StringValue,
    int? ElementCount,
    IReadOnlyList<string> Elements,
    IReadOnlyList<FieldValue> Fields);

/// <summary>A dominator-tree node: an object plus its retained size (memory freed if it's collected).</summary>
public sealed record DominatorNode(
    ulong Address,
    string TypeName,
    ulong OwnSize,
    ulong RetainedSize);

/// <summary>A managed thread and its call stack.</summary>
public sealed record ThreadInfo(
    int ManagedThreadId,
    uint OsThreadId,
    bool IsAlive,
    bool IsGcThread,
    bool IsFinalizer,
    string? State,
    IReadOnlyList<StackFrameInfo> StackTrace);

/// <summary>A stack frame: its method's signature, or the runtime's name for a frame without a method.</summary>
public sealed record StackFrameInfo(
    ulong InstructionPointer,
    string Description);

/// <summary>A loaded module. <c>Name</c> is its path, or <c>&lt;dynamic&gt;</c> when it has none.</summary>
public sealed record ModuleInfo(
    string Name,
    ulong ImageBase,
    ulong Size,
    bool IsDynamic);

/// <summary>Bytes of the GC heap in each generation, from the segment layout; free space is included.</summary>
public sealed record HeapGenerations(ulong Gen0, ulong Gen1, ulong Gen2, ulong Large, ulong Pinned, ulong Frozen)
{
    public ulong Total => Gen0 + Gen1 + Gen2 + Large + Pinned + Frozen;
}

/// <summary>A segment or region of the GC heap. <c>Kind</c> names a ClrMD <c>GCSegmentKind</c>.</summary>
public sealed record SegmentInfo(
    ulong Start,
    ulong End,
    ulong Length,
    string Kind);

/// <summary>An exception object. <c>ThreadId</c> is the managed thread it's being thrown on, if any.</summary>
public sealed record ExceptionInfo(
    ulong Address,
    string TypeName,
    string? Message,
    int StackFrameCount,
    int? ThreadId);

/// <summary>Copies of one string. <c>Value</c> holds at most its first 65,536 characters, and <c>WastedBytes</c> is what
/// every copy but one takes up.</summary>
public sealed record DuplicateString(
    string Value,
    long Count,
    ulong TotalSize,
    ulong WastedBytes);

/// <summary>Objects of one type still registered for finalization.</summary>
public sealed record FinalizableTypeStat(
    string TypeName,
    long Count,
    ulong TotalBytes);

/// <summary>Totals for objects still registered for finalization.</summary>
public sealed record FinalizerReport(
    long TotalObjects,
    ulong TotalBytes,
    IReadOnlyList<FinalizableTypeStat> ByType);

/// <summary>One subscriber type on a delegate's invocation list, and how many handlers it holds.</summary>
public sealed record HandlerTarget(
    string TypeName,
    int Count);

/// <summary>A large delegate invocation list and the subscriber types it retains.</summary>
public sealed record EventSubscription(
    ulong DelegateAddress,
    string DelegateType,
    int SubscriberCount,
    IReadOnlyList<HandlerTarget> Targets);

/// <summary>A GC root that reaches an object, and a shortest path of references to it, both ends included.</summary>
public sealed record GcRootPath(
    GcRootInfo Root,
    IReadOnlyList<GcRootNode> Path);

/// <summary>A GC root that keeps an object alive.</summary>
public sealed record GcRootInfo(
    ulong Address,
    string Kind,
    bool IsInterior,
    bool IsPinned);

/// <summary>A node along a GC root path: an object address and its type.</summary>
public sealed record GcRootNode(
    ulong Address,
    string TypeName);
