using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Cellar.Layout;
using Cellar.Primitives;
using Cellar.Text;
using Cellar.Theming;
using Cellar.Widgets;
using Sherlock.Core;
using Sherlock.Heap;
using static Sherlock.CLI.Tui.ViewFormatting;
using static System.FormattableString;

namespace Sherlock.CLI.Tui;

internal sealed record TypeDiffRow(
    string TypeName,
    long DeltaBytes,
    long DeltaCount,
    ulong TargetBytes,
    long TargetCount,
    bool IsNew);

internal static class DiffView
{
    public static List<TypeDiffRow> Compute(IReadOnlyList<HeapTypeStat> baseline, IReadOnlyList<HeapTypeStat> target)
    {
        var baseMap = new Dictionary<string, HeapTypeStat>(baseline.Count, StringComparer.Ordinal);
        foreach (HeapTypeStat stat in baseline)
        {
            baseMap[stat.TypeName] = stat;
        }
        var targetMap = new Dictionary<string, HeapTypeStat>(target.Count, StringComparer.Ordinal);
        foreach (HeapTypeStat stat in target)
        {
            targetMap[stat.TypeName] = stat;
        }

        var rows = new List<TypeDiffRow>();
        foreach (string type in baseMap.Keys.Union(targetMap.Keys, StringComparer.Ordinal))
        {
            baseMap.TryGetValue(type, out HeapTypeStat? a);
            targetMap.TryGetValue(type, out HeapTypeStat? b);
            long dCount = (b?.Count ?? 0) - (a?.Count ?? 0);
            long dBytes = (long)(b?.TotalSize ?? 0) - (long)(a?.TotalSize ?? 0);
            if (dCount == 0 && dBytes == 0)
            {
                continue;
            }
            rows.Add(new TypeDiffRow(type, dBytes, dCount, b?.TotalSize ?? 0, b?.Count ?? 0, a is null));
        }
        rows.Sort(static (a, b) => b.DeltaBytes != a.DeltaBytes
            ? b.DeltaBytes.CompareTo(a.DeltaBytes)
            : b.DeltaCount.CompareTo(a.DeltaCount));
        return rows;
    }

    public static Widget Create(string baseId, string targetId, IReadOnlyList<TypeDiffRow> rows, Action<NavigationTarget> navigate, bool tabbed = false)
    {
        if (rows.Count == 0)
        {
            return Message($"Diff {baseId} \u2192 {targetId}", $"No differences between {baseId} and {targetId}.");
        }

        long netBytes = rows.Sum(r => r.DeltaBytes);
        long grewBytes = rows.Where(r => r.DeltaBytes > 0).Sum(r => r.DeltaBytes);
        long shrankBytes = rows.Where(r => r.DeltaBytes < 0).Sum(r => -r.DeltaBytes);
        int grewCount = rows.Count(r => r.DeltaBytes > 0);
        int shrankCount = rows.Count(r => r.DeltaBytes < 0);

        StyledText summary = StyledText.Of($"{baseId} \u2192 {targetId}").Bold().Fg(Theme.Current.Foreground)
            .Append("   Net ").Fg(Theme.Current.Muted)
            .Append(SignedBytes(netBytes)).Bold().Fg(netBytes > 0 ? Theme.Current.Success : Theme.Current.Muted)
            .Append($"   \u00b7   {grewCount} grew (+{ByteFormat.Human(grewBytes)})").Fg(Theme.Current.Muted);
        if (shrankCount > 0)
        {
            summary.Append($"   \u00b7   {shrankCount} shrank (-{ByteFormat.Human(shrankBytes)})").Fg(Theme.Current.Muted);
        }

        Table<TypeDiffRow> table = Table(rows,
            row =>
            {
                if (row.TypeName != "Free" && row.TargetCount > 0)
                {
                    navigate(new TypeTarget(row.TypeName));
                }
            },
            new TableColumn<TypeDiffRow>("Type", Constraint.Fill(3), row =>
            {
                StyledText name = StyledText.Of(Rendering.DisplayNames.Type(row.TypeName)).Fg(Theme.Current.Accent);
                return row.IsNew ? name.Append(" (new)").Fg(Theme.Current.Success) : name;
            }),
            NamespaceColumn<TypeDiffRow>(row => Rendering.DisplayNames.Namespace(row.TypeName)),
            new TableColumn<TypeDiffRow>("\u0394 Bytes", Constraint.Length(12),
                row => new StyledText(SignedBytes(row.DeltaBytes),
                    new Style(row.DeltaBytes > 0 ? Theme.Current.Success : Theme.Current.Muted, Color.Default)),
                Justify.Right)
            {
                SortKey = row => row.DeltaBytes,
            },
            new TableColumn<TypeDiffRow>("\u0394 Count", Constraint.Length(11),
                row => new StyledText(SignedCount(row.DeltaCount),
                    row.DeltaCount > 0 ? new Style(Theme.Current.Foreground, Color.Default) : Theme.Current.MutedStyle),
                Justify.Right)
            {
                SortKey = row => row.DeltaCount,
            },
            BytesColumn<TypeDiffRow>($"Size ({targetId})", row => (long)row.TargetBytes, Theme.Current.Foreground),
            CountColumn<TypeDiffRow>($"Count ({targetId})", row => row.TargetCount));

        var body = new Stack(Direction.Vertical)
            .Add(new Padding(new Label(summary), new Thickness(1, 0)), Constraint.Length(1))
            .Add(table, Constraint.Fill());

        return View($"Diff {baseId} \u2192 {targetId}", body, "Enter inspect type in target", tabbed: tabbed);
    }

    private static string SignedBytes(long delta) =>
        delta == 0 ? "0 B" : $"{(delta > 0 ? "+" : "-")}{ByteFormat.Human(Math.Abs(delta))}";

    private static string SignedCount(long delta) =>
        delta == 0 ? "0" : Invariant($"{(delta > 0 ? "+" : "-")}{Math.Abs(delta):N0}");
}
