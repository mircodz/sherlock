using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sherlock.Heap.Analysis;

/// <summary>
/// X dominates Y when every GC-root path to Y passes through X; its retained size includes everything it
/// dominates. Each object's dominated children are kept largest first, and no child retains more than its
/// parent, so every query here reads only the objects it returns.
/// </summary>
public sealed class DominatorTree : IDisposable
{
    private readonly HeapGraph _graph;
    private readonly DominatorAnalyzer.DominatorResult _result;
    private readonly IDisposable? _backing;

    internal DominatorTree(HeapGraph graph, DominatorAnalyzer.DominatorResult result, IDisposable? backing = null)
    {
        _graph = graph;
        _result = result;
        _backing = backing;
    }

    /// <summary>Number of reachable objects in the tree (excluding the synthetic root).</summary>
    public int ObjectCount => _result.Children.Length;

    internal DominatorAnalyzer.DominatorResult Result => _result;

    /// <summary>Total retained memory reachable from all GC roots.</summary>
    public ulong TotalReachableBytes => _result.Retained.Span[_graph.Root];

    /// <summary>Objects ordered by retained size, largest first.</summary>
    public IReadOnlyList<DominatorNode> TopDominators(int count)
    {
        var nodes = new List<DominatorNode>();
        foreach ((int node, _) in Largest(count))
        {
            nodes.Add(NodeAt(node));
        }
        return nodes;
    }

    /// <summary>Looks up a single object's retained size, or null if it isn't reachable.</summary>
    public DominatorNode? Find(ulong address) => Reachable(address, out int node) ? NodeAt(node) : null;

    /// <summary>Immediate dominator-tree children, largest retained size first.</summary>
    public IReadOnlyList<DominatorNode> ImmediateChildren(ulong address, int count)
    {
        if (!Reachable(address, out int parent))
        {
            return [];
        }
        ReadOnlySpan<int> children = ChildrenOf(parent);
        var nodes = new List<DominatorNode>(Math.Min(count, children.Length));
        foreach (int child in children[..Math.Min(count, children.Length)])
        {
            nodes.Add(NodeAt(child));
        }
        return nodes;
    }

    /// <summary>
    /// Keeps the heaviest objects by retained size, attaching each to its immediate dominator, which is always
    /// among them, or to the synthetic GC root.
    /// </summary>
    public DominatorGraph BuildGraph(int maxNodes)
    {
        var nodes = new List<DominatorGraphNode>();
        foreach ((int node, int parent) in Largest(Math.Max(1, maxNodes)))
        {
            DominatorNode n = NodeAt(node);
            nodes.Add(new DominatorGraphNode(node, n.Address, n.TypeName, n.OwnSize, n.RetainedSize, parent == _graph.Root ? null : parent));
        }
        return new DominatorGraph(nodes, TotalReachableBytes);
    }

    /// <summary>
    /// Aggregates reachable objects and retained bytes by type in one DFS over the dominator tree, largest
    /// retained size first. Nested instances of the same type are counted once toward that type's retained size,
    /// so recursive structures (such as linked lists) are never double-counted.
    /// </summary>
    public IReadOnlyList<DominatorTypeStat> RetainedByType(CancellationToken cancellationToken = default)
    {
        int typeCount = _graph.TypeNames.Length;
        if (typeCount == 0 || ObjectCount == 0)
        {
            return [];
        }

        ReadOnlySpan<int> typeIds = _graph.TypeIds.Span;
        ReadOnlySpan<uint> sizes = _graph.Sizes.Span;
        ReadOnlySpan<ulong> retained = _result.Retained.Span;
        ReadOnlySpan<long> childOffsets = _result.ChildOffsets.Span;
        ReadOnlySpan<int> children = _result.Children.Span;

        var counts = new long[typeCount];
        var ownBytes = new ulong[typeCount];
        var retainedBytes = new ulong[typeCount];
        var depthByType = new int[typeCount];

        // Iterative DFS: each frame holds (node, next child slot, typeId or -1 for the synthetic root).
        int root = _graph.Root;
        var stack = new List<(int Node, long Next, int TypeId)>(64) { (root, childOffsets[root], -1) };
        int visited = 0;
        while (stack.Count > 0)
        {
            int topIdx = stack.Count - 1;
            (int node, long next, int typeId) = stack[topIdx];
            long end = childOffsets[node + 1];
            if (next < end)
            {
                stack[topIdx] = (node, next + 1, typeId);
                int child = children[(int)next];
                if ((++visited & 0xffff) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                int childType = typeIds[child];
                counts[childType]++;
                ownBytes[childType] += sizes[child] != uint.MaxValue ? sizes[child] : _graph.SizeOf(child);
                if (depthByType[childType] == 0)
                {
                    retainedBytes[childType] += retained[child];
                }
                depthByType[childType]++;
                stack.Add((child, childOffsets[child], childType));
            }
            else
            {
                if (typeId >= 0)
                {
                    depthByType[typeId]--;
                }
                stack.RemoveAt(topIdx);
            }
        }

        var merged = new Dictionary<string, (long Count, ulong Own, ulong Retained)>(StringComparer.Ordinal);
        string[] names = _graph.TypeNames;
        for (int t = 0; t < typeCount; t++)
        {
            if (counts[t] == 0)
            {
                continue;
            }
            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(merged, names[t], out _);
            entry = (entry.Count + counts[t], entry.Own + ownBytes[t], entry.Retained + retainedBytes[t]);
        }

        var stats = new List<DominatorTypeStat>(merged.Count);
        foreach (KeyValuePair<string, (long Count, ulong Own, ulong Retained)> kv in merged)
        {
            stats.Add(new DominatorTypeStat(kv.Key, kv.Value.Count, kv.Value.Own, kv.Value.Retained));
        }
        stats.Sort(static (a, b) => b.RetainedSize != a.RetainedSize ? b.RetainedSize.CompareTo(a.RetainedSize) : b.OwnSize.CompareTo(a.OwnSize));
        return stats;
    }

    /// <summary>
    /// Groups all reachable instances of <paramref name="typeName"/> by their dominator-chain type path
    /// (outermost holder first, consecutive identical types collapsed), returning a prefix tree sorted by
    /// retained bytes descending.
    /// </summary>
    public IReadOnlyList<RetentionGroupNode> SimilarRetention(string typeName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(typeName);
        string[] names = _graph.TypeNames;
        var targetTypeIds = new HashSet<int>();
        for (int t = 0; t < names.Length; t++)
        {
            if (names[t] == typeName)
            {
                targetTypeIds.Add(t);
            }
        }
        if (targetTypeIds.Count == 0 || ObjectCount == 0)
        {
            return [];
        }

        ReadOnlySpan<int> typeIds = _graph.TypeIds.Span;
        ReadOnlySpan<int> idom = _result.Idom.Span;
        ReadOnlySpan<ulong> retained = _result.Retained.Span;
        int root = _graph.Root;

        var rootBuilder = new RetentionBuilder("<GC roots>");
        var path = new List<string>(16);

        for (int node = 0; node < _graph.ObjectCount; node++)
        {
            if ((node & 0xffff) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (!targetTypeIds.Contains(typeIds[node]) || idom[node] < 0)
            {
                continue;
            }

            path.Clear();
            bool nestedSameType = false;
            for (int cur = idom[node]; cur != root && cur >= 0; cur = idom[cur])
            {
                int curType = typeIds[cur];
                if (targetTypeIds.Contains(curType))
                {
                    nestedSameType = true;
                    break;
                }
                string holderName = names[curType];
                if (path.Count == 0 || path[^1] != holderName)
                {
                    path.Add(holderName);
                }
            }
            if (nestedSameType)
            {
                continue;
            }

            ulong bytes = retained[node];
            if (path.Count == 0)
            {
                rootBuilder.Add("<GC root>", bytes);
                continue;
            }

            RetentionBuilder current = rootBuilder;
            for (int i = path.Count - 1; i >= 0; i--)
            {
                current = current.Add(path[i], bytes);
            }
        }

        return rootBuilder.BuildChildren();
    }

    private sealed class RetentionBuilder(string typeName)
    {
        private readonly Dictionary<string, RetentionBuilder> _children = new(StringComparer.Ordinal);
        public string TypeName { get; } = typeName;
        public long ObjectCount;
        public ulong RetainedBytes;

        public RetentionBuilder Add(string childType, ulong bytes)
        {
            if (!_children.TryGetValue(childType, out RetentionBuilder? child))
            {
                child = new RetentionBuilder(childType);
                _children[childType] = child;
            }
            child.ObjectCount++;
            child.RetainedBytes += bytes;
            return child;
        }

        public IReadOnlyList<RetentionGroupNode> BuildChildren()
        {
            if (_children.Count == 0)
            {
                return [];
            }
            var result = new List<RetentionGroupNode>(_children.Count);
            foreach (RetentionBuilder child in _children.Values)
            {
                result.Add(new RetentionGroupNode(child.TypeName, child.ObjectCount, child.RetainedBytes, child.BuildChildren()));
            }
            result.Sort(static (a, b) => b.RetainedBytes != a.RetainedBytes
                ? b.RetainedBytes.CompareTo(a.RetainedBytes)
                : b.ObjectCount.CompareTo(a.ObjectCount));
            return result;
        }
    }

    /// <summary>
    /// Returns the immediate-dominator chain, root-most object first and target last, excluding the
    /// synthetic root. Returns null when the target is unreachable from GC roots.
    /// </summary>
    /// <remarks>
    /// This is a dominator path, not necessarily a chain of direct object references.
    /// </remarks>
    public IReadOnlyList<(ulong Address, string TypeName)>? RetentionPath(ulong address)
    {
        if (!Reachable(address, out int node))
        {
            return null;
        }
        ReadOnlySpan<int> idom = _result.Idom.Span;
        var chain = new List<(ulong, string)>();
        for (int cur = node; cur != _graph.Root; cur = idom[cur])
        {
            chain.Add((_graph.Addresses.Span[cur], _graph.TypeNameOf(cur)));
        }
        chain.Reverse();
        return chain;
    }

    public void Dispose() => _backing?.Dispose();

    // The `count` largest objects by retained size, largest first, with their immediate dominators. Children are
    // sorted and never retain more than their parent, so taking the largest of the frontier (each expanded
    // object's first child and the next sibling of each taken one) yields objects in order.
    private IEnumerable<(int Node, int Parent)> Largest(int count)
    {
        ReadOnlySpan<long> starts = _result.ChildOffsets.Span;
        var frontier = new PriorityQueue<(int Parent, long Slot), ulong>(Comparer<ulong>.Create(static (a, b) => b.CompareTo(a)));
        Push(frontier, _graph.Root, starts[_graph.Root]);
        var taken = new List<(int, int)>();
        while (taken.Count < count && frontier.TryDequeue(out (int Parent, long Slot) entry, out _))
        {
            int node = _result.Children.Span[(int)entry.Slot];
            taken.Add((node, entry.Parent));
            Push(frontier, entry.Parent, entry.Slot + 1);
            Push(frontier, node, starts[node]);
        }
        return taken;
    }

    private void Push(PriorityQueue<(int Parent, long Slot), ulong> frontier, int parent, long slot)
    {
        if (slot < _result.ChildOffsets.Span[parent + 1])
        {
            frontier.Enqueue((parent, slot), _result.Retained.Span[_result.Children.Span[(int)slot]]);
        }
    }

    private ReadOnlySpan<int> ChildrenOf(int node)
    {
        ReadOnlySpan<long> starts = _result.ChildOffsets.Span;
        return _result.Children.Span[(int)starts[node]..(int)starts[node + 1]];
    }

    private bool Reachable(ulong address, out int node)
    {
        node = _graph.IndexOf(address);
        return node >= 0 && _result.Idom.Span[node] >= 0;
    }

    private DominatorNode NodeAt(int node) =>
        new(_graph.Addresses.Span[node], _graph.TypeNameOf(node), _graph.SizeOf(node), _result.Retained.Span[node]);
}

/// <summary>
/// A pruned graph node identified by its object id. <see cref="ParentId"/> is its immediate dominator, or null for
/// a child of the synthetic GC root.
/// </summary>
public sealed record DominatorGraphNode(
    int Id,
    ulong Address,
    string TypeName,
    ulong OwnSize,
    ulong RetainedSize,
    int? ParentId);

/// <summary>A pruned dominator tree ready for export (e.g. to Graphviz DOT).</summary>
public sealed record DominatorGraph(
    IReadOnlyList<DominatorGraphNode> Nodes,
    ulong TotalReachableBytes);

/// <summary>Reachable instances and retained bytes aggregated for one managed type.</summary>
public sealed record DominatorTypeStat(
    string TypeName,
    long Count,
    ulong OwnSize,
    ulong RetainedSize);

/// <summary>A holder type in a grouped dominator-chain retention tree for a target type.</summary>
public sealed record RetentionGroupNode(
    string TypeName,
    long ObjectCount,
    ulong RetainedBytes,
    IReadOnlyList<RetentionGroupNode> Children);
