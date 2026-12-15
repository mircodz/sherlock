using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Cellar.Layout;
using Cellar.Primitives;
using Cellar.Text;
using Cellar.Theming;
using Cellar.Widgets;
using Cellar.Widgets.Charts;
using Cellar.Widgets.Charts.Trees;
using Sherlock.Core;
using Sherlock.Heap;
using Sherlock.Heap.Analysis;
using static Sherlock.CLI.Tui.ViewFormatting;
using static System.FormattableString;

namespace Sherlock.CLI.Tui;

internal static class RetentionView
{
    private const int Holders = 25;
    private const int ChildrenShown = 20;

    public static Widget Create(DominatorTree dominators, Action<NavigationTarget> navigate)
    {
        long total = Math.Max(1, (long)dominators.TotalReachableBytes);
        var tree = new TreeView<Row>
        {
            RenderLabel = node => node.Value.Holder is { } holder
                ? StyledText.Of(Rendering.DisplayNames.Type(holder.TypeName)).Fg(Theme.Current.Accent).Underline().Link(NavigationTarget.Link(new TypeTarget(holder.TypeName)))
                    .Append(" ").Fg(Theme.Current.Muted)
                    .Append($"0x{holder.Address:x}").Fg(Theme.Current.Secondary).Underline().Link(NavigationTarget.Link(new ObjTarget(holder.Address)))
                : new StyledText("\u2026 smaller holders", Theme.Current.MutedStyle),
            ShowHeader = true,
            ShowGuides = true,
            Striped = true,
            OnLinkClick = payload => navigate(NavigationTarget.FromLink(payload)),
            OnActivate = node =>
            {
                if (node.Value.Holder is { } holder)
                {
                    navigate(new ObjTarget(holder.Address));
                }
            },
        };
        tree.Columns.Add(new TreeColumn<Row>("Retained", 11,
            node => new StyledText(ByteFormat.Column(node.Value.Retained), new Style(Theme.Current.Success, Color.Default))));
        tree.Columns.Add(new TreeColumn<Row>("%", 6, node =>
        {
            double percent = 100.0 * (long)node.Value.Retained / total;
            Color color = percent >= 10 ? Theme.Current.Success : Theme.Current.Muted;
            return new StyledText(percent.ToString("0.0", CultureInfo.InvariantCulture), new Style(color, Color.Default));
        }));
        tree.Columns.Add(new TreeColumn<Row>("Own", 10,
            node => new StyledText(node.Value.Holder is { } holder ? ByteFormat.Column(holder.OwnSize) : "", Theme.Current.MutedStyle)));
        foreach (DominatorNode holder in dominators.TopDominators(Holders))
        {
            tree.AddRoot(new Row(holder, holder.RetainedSize), parent => Children(dominators, parent));
        }
        return View("Retention", tree, "\u2192\u2190 expand  \u00b7  Enter inspect");
    }

    public static Widget ByType(DominatorTree dominators, Action<NavigationTarget> navigate)
    {
        IReadOnlyList<DominatorTypeStat> types = dominators.RetainedByType();
        long total = Math.Max(1, (long)dominators.TotalReachableBytes);
        Table<DominatorTypeStat> table = Table(types, row => navigate(new TypeTarget(row.TypeName)),
            NameColumn<DominatorTypeStat>("Type", row => Rendering.DisplayNames.Type(row.TypeName)),
            NamespaceColumn<DominatorTypeStat>(row => Rendering.DisplayNames.Namespace(row.TypeName)),
            BytesColumn<DominatorTypeStat>("Retained", row => (long)row.RetainedSize, Theme.Current.Success),
            PercentColumn<DominatorTypeStat>(row => 100.0 * row.RetainedSize / total),
            BytesColumn<DominatorTypeStat>("Own", row => (long)row.OwnSize, Theme.Current.Foreground),
            CountColumn<DominatorTypeStat>("Count", row => row.Count));
        return View($"Retained types \u00b7 {Count(types.Count, "type")}", table, "Enter instances");
    }

    /// <summary>A flame graph of the dominator tree: width is retained bytes, stacked from GC roots down.</summary>
    public static Widget Flame(DominatorTree dominators)
    {
        ulong total = dominators.TotalReachableBytes;
        if (total == 0)
        {
            return Message("Retention map", "No reachable objects in this snapshot.");
        }

        ulong minBytes = Math.Max(1, total / 250); // prune subtrees under 0.4% so the map stays legible
        var root = new FlameNode<DominatorNode?>(null, "GC roots", Math.Max(1, (double)total));
        foreach (DominatorNode top in dominators.TopDominators(32))
        {
            if (top.RetainedSize < minBytes)
            {
                break;
            }
            root.Add(BuildFlameNode(dominators, top, minBytes, depth: 0));
        }

        var flame = new FlameGraph<DominatorNode?>
        {
            LabelSelector = node => node.Label,
            Root = root,
        };
        var info = new Label(StyledText.Empty());
        void ShowInfo()
        {
            FlameNode<DominatorNode?>? selected = flame.SelectedFrame;
            bool zoomed = flame.ZoomedFrame is not null && !ReferenceEquals(flame.ZoomedFrame, flame.Root);
            StyledText text = zoomed
                ? StyledText.Of("zoomed into ").Fg(Theme.Current.Muted).Append(flame.ZoomedFrame!.Label).Fg(Theme.Current.Accent).Append("      ")
                : StyledText.Empty();
            if (selected is not null)
            {
                long bytes = (long)selected.Weight;
                text.Append(selected.Label).Fg(Theme.Current.Foreground)
                    .Append($"   {ByteFormat.Human(bytes)}").Fg(Theme.Current.Success)
                    .Append(Invariant($"   {100.0 * bytes / Math.Max(1, (long)total):0.0}% of heap")).Fg(Theme.Current.Muted);
                if (selected.Value is { } node)
                {
                    text.Append($"   \u00b7   0x{node.Address:x}").Fg(Theme.Current.Secondary);
                }
            }
            info.Content = text;
        }
        flame.OnSelect = _ => ShowInfo();
        flame.OnZoom = _ => ShowInfo();
        ShowInfo();

        return new Stack(Direction.Vertical)
            .Add(new Padding(info, new Thickness(1, 0)), Constraint.Length(1))
            .Add(View("Retention map", new Padding(flame, new Thickness(1, 0)), "\u2190\u2191\u2193\u2192 move  \u00b7  Enter zoom in  \u00b7  Esc zoom out"),
                Constraint.Fill());
    }

    private static FlameNode<DominatorNode?> BuildFlameNode(DominatorTree dominators, DominatorNode node, ulong minBytes, int depth)
    {
        var frame = new FlameNode<DominatorNode?>(node, Rendering.DisplayNames.Type(node.TypeName), Math.Max(1, (double)node.RetainedSize));
        if (depth >= 12)
        {
            return frame;
        }
        foreach (DominatorNode child in dominators.ImmediateChildren(node.Address, 16))
        {
            if (child.RetainedSize < minBytes)
            {
                break;
            }
            frame.Add(BuildFlameNode(dominators, child, minBytes, depth + 1));
        }
        return frame;
    }

    /// <summary>Similar retention: groups all reachable instances of <paramref name="typeName"/> by their
    /// dominator-chain holder types so shared leak paths stand out immediately.</summary>
    public static Widget SimilarRetention(DominatorTree dominators, string typeName, Action<NavigationTarget> navigate)
    {
        IReadOnlyList<RetentionGroupNode> roots = dominators.SimilarRetention(typeName);
        if (roots.Count == 0)
        {
            return Message("Retention", $"No reachable instances of {Rendering.DisplayNames.Type(typeName)} in this snapshot.");
        }

        long totalObjects = Math.Max(1, roots.Sum(r => r.ObjectCount));
        ulong totalRetained = roots.Aggregate(0UL, (sum, r) => sum + r.RetainedBytes);

        var tree = new TreeView<RetentionGroupNode>
        {
            ShowHeader = true,
            ShowGuides = true,
            Striped = true,
            RenderLabel = node => node.Value.TypeName == "<GC root>"
                ? StyledText.Of("<GC root>").Fg(Theme.Current.Secondary)
                : StyledText.Of(Rendering.DisplayNames.Type(node.Value.TypeName)).Fg(Theme.Current.Accent),
            OnActivate = node =>
            {
                if (node.Value.TypeName != "<GC root>")
                {
                    navigate(new TypeTarget(node.Value.TypeName));
                }
            },
        };
        tree.Columns.Add(new TreeColumn<RetentionGroupNode>("Objects", 10,
            node => new StyledText(node.Value.ObjectCount.ToString("N0", CultureInfo.InvariantCulture), Theme.Current.MutedStyle)));
        tree.Columns.Add(new TreeColumn<RetentionGroupNode>("%", 6, node =>
        {
            double pct = 100.0 * node.Value.ObjectCount / totalObjects;
            Color color = pct >= 10 ? Theme.Current.Success : Theme.Current.Muted;
            return new StyledText(pct.ToString("0.0", CultureInfo.InvariantCulture), new Style(color, Color.Default));
        }));
        tree.Columns.Add(new TreeColumn<RetentionGroupNode>("Retained", 11,
            node => new StyledText(ByteFormat.Column(node.Value.RetainedBytes), new Style(Theme.Current.Success, Color.Default))));

        foreach (RetentionGroupNode root in roots.Take(30))
        {
            TreeNode<RetentionGroupNode> added = tree.AddRoot(root, parent => parent.Children.Take(16));
            added.Expand();
        }
        tree.MarkDirty();

        return View(Invariant($"Retention of {Rendering.DisplayNames.Type(typeName)} \u00b7 {totalObjects:N0} objects \u00b7 {ByteFormat.Human(totalRetained)}"),
            tree, "\u2192\u2190 expand  \u00b7  Enter open holder type");
    }

    // An object retains its own size plus what each child retains, so whatever the shown children don't account
    // for is held by the ones left out.
    private static IEnumerable<Row> Children(DominatorTree dominators, Row parent)
    {
        if (parent.Holder is not { } holder)
        {
            return [];
        }
        IReadOnlyList<DominatorNode> children = dominators.ImmediateChildren(holder.Address, ChildrenShown);
        var rows = children.Select(child => new Row(child, child.RetainedSize)).ToList();
        ulong shown = holder.OwnSize + children.Aggregate(0UL, (sum, child) => sum + child.RetainedSize);
        if (children.Count == ChildrenShown && holder.RetainedSize > shown)
        {
            rows.Add(new Row(null, holder.RetainedSize - shown));
        }
        return rows;
    }

    /// <summary>A holder, or the bytes held by the children too small to list (<see cref="Holder"/> is null).</summary>
    private sealed record Row(DominatorNode? Holder, ulong Retained);
}
