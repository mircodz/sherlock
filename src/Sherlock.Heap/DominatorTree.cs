using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Sherlock.Heap.Analysis;

namespace Sherlock.Heap;

/// <summary>What each object keeps alive. X dominates Y when every path from a GC root to Y passes through X; X's retained
/// size includes everything it dominates. The tree belongs to its dump and can't be queried once that is disposed.</summary>
public sealed class DominatorTree
{
    private readonly HeapGraph _graph;
    private readonly DominatorAnalyzer.DominatorResult _result;
    private readonly IDisposable? _backing;
    private bool _disposed;

    internal DominatorTree(HeapGraph graph, DominatorAnalyzer.DominatorResult result, IDisposable? backing = null)
    {
        _graph = graph;
        _result = result;
        _backing = backing;
    }

    /// <summary>Number of reachable objects in the tree (excluding the synthetic root).</summary>
    public int ObjectCount => Result.Children.Length;

    // The columns are mapped, so reading them after disposal would crash instead of throwing; every query gets them here.
    internal DominatorAnalyzer.DominatorResult Result
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _result;
        }
    }

    /// <summary>Total retained memory reachable from all GC roots.</summary>
    public ulong TotalReachableBytes => Result.Retained.Span[_graph.Root];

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

    /// <summary>Reachable objects and retained bytes by type, most retained first. An instance nested under another of its
    /// type isn't counted again in what the type retains, so recursive structures such as linked lists aren't counted
    /// twice.</summary>
    public IReadOnlyList<DominatorTypeStat> RetainedByType(CancellationToken cancellationToken = default)
    {
        if (ObjectCount == 0)
        {
            return [];
        }

        // Types of two assemblies or load contexts can share a name. They're one row, so they nest as one type too.
        string[] names = [.. _graph.TypeNames.Distinct()];
        Dictionary<string, int> rowOf = names.Index().ToDictionary(name => name.Item, name => name.Index);
        int[] rows = Array.ConvertAll(_graph.TypeNames, name => rowOf[name]);
        var counts = new long[names.Length];
        var ownBytes = new ulong[names.Length];
        var retainedBytes = new ulong[names.Length];
        var depths = new int[names.Length];

        ReadOnlySpan<int> typeIds = _graph.TypeIds.Span;
        ReadOnlySpan<uint> sizes = _graph.Sizes.Span;
        ReadOnlySpan<ulong> retained = Result.Retained.Span;
        ReadOnlySpan<long> childOffsets = Result.ChildOffsets.Span;
        ReadOnlySpan<int> children = Result.Children.Span;

        // Iterative DFS: each frame holds (node, next child slot, row or -1 for the synthetic root).
        int root = _graph.Root;
        var stack = new List<(int Node, long Next, int Row)>(64) { (root, childOffsets[root], -1) };
        int visited = 0;
        while (stack.Count > 0)
        {
            (int node, long next, int row) = stack[^1];
            if (next == childOffsets[node + 1])
            {
                if (row >= 0)
                {
                    depths[row]--;
                }
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            if ((++visited & 0xffff) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            stack[^1] = (node, next + 1, row);
            int child = children[(int)next];
            int childRow = rows[typeIds[child]];
            counts[childRow]++;
            ownBytes[childRow] += sizes[child] != uint.MaxValue ? sizes[child] : _graph.SizeOf(child);
            if (depths[childRow]++ == 0)
            {
                retainedBytes[childRow] += retained[child];
            }
            stack.Add((child, childOffsets[child], childRow));
        }

        return [.. names.Select((name, row) => new DominatorTypeStat(name, counts[row], ownBytes[row], retainedBytes[row])).Where(stat => stat.Count > 0)
            .OrderByDescending(stat => stat.RetainedSize).ThenByDescending(stat => stat.OwnSize).ThenBy(stat => stat.TypeName, StringComparer.Ordinal)];
    }

    /// <summary>Groups the instances of <paramref name="typeName"/> by the types that dominate them, outermost holder first:
    /// a prefix tree, most retained first. Holders of one type in a row are one level, and whatever is below the 64th level
    /// counts there. An instance nested under another isn't counted, as the outer one already retains it.</summary>
    public IReadOnlyList<RetentionGroupNode> SimilarRetention(string typeName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(typeName);
        string[] names = _graph.TypeNames;
        bool[] matches = Array.ConvertAll(names, name => name == typeName);
        if (ObjectCount == 0 || !matches.Contains(true))
        {
            return [];
        }

        ReadOnlySpan<int> typeIds = _graph.TypeIds.Span;
        ReadOnlySpan<int> idom = Result.Idom.Span;
        ReadOnlySpan<ulong> retained = Result.Retained.Span;
        int root = _graph.Root;
        var roots = new RetentionGroup("<GC roots>", 0);
        // Every 64th holder down a long chain, with its group, or null under another instance. The objects along the chain
        // climb to the nearest one instead of each to the root.
        var known = new Dictionary<int, RetentionGroup?>();
        var climbed = new List<int>();
        for (int node = 0; node < _graph.ObjectCount; node++)
        {
            if ((node & 0xffff) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (!matches[typeIds[node]] || idom[node] < 0)
            {
                continue;
            }

            RetentionGroup? group = roots;
            climbed.Clear();
            for (int holder = idom[node]; holder != root; holder = idom[holder])
            {
                if (matches[typeIds[holder]])
                {
                    group = null;
                    break;
                }
                if (known.TryGetValue(holder, out RetentionGroup? passed))
                {
                    group = passed;
                    break;
                }
                climbed.Add(holder);
            }
            for (int i = climbed.Count - 1, steps = 1; i >= 0; i--, steps++)
            {
                group = group?.Child(names[typeIds[climbed[i]]]);
                if (steps % 64 == 0)
                {
                    known[climbed[i]] = group;
                }
            }
            (group == roots ? roots.Child("<GC root>") : group)?.Add(retained[node]);
        }
        return roots.ToNode().Children;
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
        ReadOnlySpan<int> idom = Result.Idom.Span;
        var chain = new List<(ulong, string)>();
        for (int cur = node; cur != _graph.Root; cur = idom[cur])
        {
            chain.Add((_graph.Addresses.Span[cur], _graph.TypeNameOf(cur)));
        }
        chain.Reverse();
        return chain;
    }

    /// <summary>Releases the tree's file. Only its dump does, since every caller shares the tree.</summary>
    internal void Dispose()
    {
        _disposed = true;
        _backing?.Dispose();
    }

    // The `count` largest objects by retained size, largest first, with their immediate dominators. Children are
    // sorted and never retain more than their parent, so taking the largest of the frontier (each expanded
    // object's first child and the next sibling of each taken one) yields objects in order.
    private IEnumerable<(int Node, int Parent)> Largest(int count)
    {
        ReadOnlySpan<long> starts = Result.ChildOffsets.Span;
        var frontier = new PriorityQueue<(int Parent, long Slot), ulong>(Comparer<ulong>.Create(static (a, b) => b.CompareTo(a)));
        Push(frontier, _graph.Root, starts[_graph.Root]);
        var taken = new List<(int, int)>();
        while (taken.Count < count && frontier.TryDequeue(out (int Parent, long Slot) entry, out _))
        {
            int node = Result.Children.Span[(int)entry.Slot];
            taken.Add((node, entry.Parent));
            Push(frontier, entry.Parent, entry.Slot + 1);
            Push(frontier, node, starts[node]);
        }
        return taken;
    }

    private void Push(PriorityQueue<(int Parent, long Slot), ulong> frontier, int parent, long slot)
    {
        if (slot < Result.ChildOffsets.Span[parent + 1])
        {
            frontier.Enqueue((parent, slot), Result.Retained.Span[Result.Children.Span[(int)slot]]);
        }
    }

    private ReadOnlySpan<int> ChildrenOf(int node)
    {
        ReadOnlySpan<long> starts = Result.ChildOffsets.Span;
        return Result.Children.Span[(int)starts[node]..(int)starts[node + 1]];
    }

    private bool Reachable(ulong address, out int node)
    {
        node = _graph.IndexOf(address);
        return node >= 0 && Result.Idom.Span[node] >= 0;
    }

    private DominatorNode NodeAt(int node) =>
        new(_graph.Addresses.Span[node], _graph.TypeNameOf(node), _graph.SizeOf(node), Result.Retained.Span[node]);

    /// <summary>A level of <see cref="SimilarRetention"/> being counted: a holder type, and the instances directly under it.</summary>
    private sealed class RetentionGroup(string typeName, int depth)
    {
        private const int MaxDepth = 64;

        private readonly Dictionary<string, RetentionGroup> _children = new(StringComparer.Ordinal);
        private long _objects;
        private ulong _bytes;

        public RetentionGroup Child(string holder)
        {
            if (holder == typeName || depth == MaxDepth)
            {
                return this;
            }
            if (!_children.TryGetValue(holder, out RetentionGroup? child))
            {
                _children[holder] = child = new RetentionGroup(holder, depth + 1);
            }
            return child;
        }

        public void Add(ulong bytes)
        {
            _objects++;
            _bytes += bytes;
        }

        public RetentionGroupNode ToNode()
        {
            RetentionGroupNode[] children = [.. _children.Values.Select(child => child.ToNode())
                .OrderByDescending(child => child.RetainedBytes).ThenByDescending(child => child.ObjectCount).ThenBy(child => child.TypeName, StringComparer.Ordinal)];
            return new RetentionGroupNode(typeName, _objects + children.Sum(child => child.ObjectCount), children.Aggregate(_bytes, (sum, child) => sum + child.RetainedBytes), children);
        }
    }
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
