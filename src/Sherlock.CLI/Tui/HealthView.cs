using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Cellar.Layout;
using Cellar.Primitives;
using Cellar.Text;
using Cellar.Widgets;
using Cellar.Widgets.Charts;
using Sherlock.CLI.Rendering;
using Sherlock.Core;
using Sherlock.Core.Diagnostics;
using Sherlock.Heap;
using static Sherlock.CLI.Tui.ViewFormatting;
using static System.FormattableString;
using Theme = Cellar.Theming.Theme;

namespace Sherlock.CLI.Tui;

/// <summary>What Health shows when a snapshot opens: summary metrics, <see cref="HeapDoctor"/> findings,
/// generation layout, and top types.</summary>
/// <param name="Runtime">The runtime and GC mode, e.g. "Core 10.0.326.7603 · workstation GC".</param>
/// <param name="Captured">When and why the snapshot was taken, e.g. "10-10 00:59 · on exit".</param>
internal sealed record HeapOverview(
    string Id,
    IReadOnlyList<HeapTypeStat> Histogram,
    HeapGenerations? Generations = null,
    string? Runtime = null,
    string? Captured = null,
    IReadOnlyList<Finding>? Findings = null,
    bool IsSampled = false);

internal static class HealthView
{
    private const int TopTypesCount = 5;
    private const int MiniBarWidth = 14;
    private const string FreeType = "Free";

    public static Widget Create(HeapOverview overview, Action<NavigationTarget>? navigate = null)
    {
        var body = new Stack(Direction.Vertical)
            .Add(new Label(HeaderLine(overview)), Constraint.Length(1));

        if (overview.Findings is { } findings)
        {
            AddDiagnosisSection(body, findings, navigate);
        }

        if (overview.Generations is { Total: > 0 } generations)
        {
            (ProportionBar bar, Legend legend) = ByGeneration(generations);
            body.Add(new Label(StyledText.Empty()), Constraint.Length(1))
                .Add(Section("GENERATIONS"), Constraint.Length(1))
                .Add(bar, Constraint.Length(1))
                .Add(legend, Constraint.Length(1));
        }

        List<HeapTypeStat> topTypes = overview.Histogram
            .Where(stat => stat.TypeName != FreeType && stat.TotalSize > 0)
            .OrderByDescending(stat => stat.TotalSize)
            .Take(TopTypesCount)
            .ToList();
        if (topTypes.Count > 0)
        {
            long totalObjectBytes = Math.Max(1, overview.Histogram.Where(stat => stat.TypeName != FreeType).Sum(stat => (long)stat.TotalSize));
            ulong maxTypeBytes = Math.Max(1, topTypes[0].TotalSize);
            body.Add(new Label(StyledText.Empty()), Constraint.Length(1))
                .Add(Section("TOP TYPES"), Constraint.Length(1))
                .Add(TopTypesTable(topTypes, totalObjectBytes, maxTypeBytes, navigate), Constraint.Length(topTypes.Count + 1));
        }

        string hint = navigate is not null && overview.Findings is { Count: > 0 }
            ? "\u2191\u2193 select finding  \u00b7  Enter inspect"
            : "";

        return new Stack(Direction.Vertical)
            .Add(new Padding(body, new Thickness(2, 1)), Constraint.Fill())
            .Add(HintBar(hint), Constraint.Length(1));
    }

    private static StyledText HeaderLine(HeapOverview overview)
    {
        long heap = overview.Histogram.Sum(stat => (long)stat.TotalSize);
        long free = overview.Histogram.Where(stat => stat.TypeName == FreeType).Sum(stat => (long)stat.TotalSize);
        List<HeapTypeStat> types = overview.Histogram.Where(stat => stat.TypeName != FreeType).ToList();

        StyledText text = StyledText.Of(overview.Id).Bold().Fg(Theme.Current.Foreground)
            .Append("   ").Append(ByteFormat.Human(heap)).Bold().Fg(Theme.Current.Success)
            .Append(Invariant($"   {types.Sum(stat => stat.Count):N0}")).Fg(Theme.Current.Foreground).Append(" objs").Fg(Theme.Current.Muted)
            .Append(Invariant($" \u00b7 {types.Count:N0}")).Fg(Theme.Current.Foreground).Append(" types").Fg(Theme.Current.Muted);
        if (heap > 0)
        {
            text.Append($" \u00b7 {100.0 * free / heap:0}%").Fg(Theme.Current.Foreground).Append(" free").Fg(Theme.Current.Muted);
        }
        if (overview.Runtime is { } runtime)
        {
            text.Append($" \u00b7 {runtime}").Fg(Theme.Current.Muted);
        }
        if (overview.Captured is { } captured)
        {
            text.Append($" \u00b7 {captured}").Fg(Theme.Current.Muted);
        }
        if (overview.IsSampled)
        {
            text.Append(" \u00b7 ").Fg(Theme.Current.Muted).Append("sampled (~100 KiB)").Fg(Theme.Current.Secondary);
        }
        return text;
    }

    private static void AddDiagnosisSection(Stack body, IReadOnlyList<Finding> findings, Action<NavigationTarget>? navigate)
    {
        body.Add(new Label(StyledText.Empty()), Constraint.Length(1));
        if (findings.Count == 0)
        {
            body.Add(Section("DIAGNOSIS"), Constraint.Length(1))
                .Add(new Label(StyledText.Of("\u2713 No issues detected").Fg(Theme.Current.Success)), Constraint.Length(1));
            return;
        }

        int high = findings.Count(f => f.Severity == FindingSeverity.High);
        int warn = findings.Count(f => f.Severity == FindingSeverity.Warning);
        int info = findings.Count(f => f.Severity == FindingSeverity.Info);
        var parts = new List<string>(3);
        if (high > 0) parts.Add($"{high} high");
        if (warn > 0) parts.Add($"{warn} warn");
        if (info > 0) parts.Add($"{info} info");

        body.Add(Section($"DIAGNOSIS \u00b7 {string.Join(" \u00b7 ", parts)}"), Constraint.Length(1));

        var table = new Table<Finding>
        {
            ShowHeader = false,
            Striped = false,
            ShowScrollbar = true,
            Sortable = false,
            OnActivate = finding => OpenFinding(finding, navigate),
        };
        table.Columns.AddRange(
        [
            new TableColumn<Finding>("Severity", Constraint.Length(6), finding => SeverityBadge(finding.Severity)),
            new TableColumn<Finding>("Title", Constraint.Fill(2), finding => StyledText.Of(Printable.Escape(finding.Title)).Fg(Theme.Current.Foreground)),
            new TableColumn<Finding>("Detail", Constraint.Fill(4), finding => new StyledText(Printable.Escape(finding.Detail), Theme.Current.MutedStyle)),
            new TableColumn<Finding>("Metric", Constraint.Length(11), finding => MetricCell(finding), Justify.Right),
        ]);
        table.SetRows(findings);
        body.Add(table, Constraint.Length(Math.Min(findings.Count, 8)));
    }

    private static void OpenFinding(Finding finding, Action<NavigationTarget>? navigate)
    {
        if (navigate is null)
        {
            return;
        }
        if (finding.Address is { } address)
        {
            navigate(new ObjTarget(address, ObjectTab.Roots));
        }
        else if (!string.IsNullOrEmpty(finding.Type))
        {
            navigate(new TypeTarget(finding.Type));
        }
    }

    private static StyledText SeverityBadge(FindingSeverity severity) => severity switch
    {
        FindingSeverity.High => StyledText.Of("HIGH").Bold().Fg(Theme.Current.Error),
        FindingSeverity.Warning => StyledText.Of("WARN").Bold().Fg(Theme.Current.Warning),
        _ => StyledText.Of("INFO").Bold().Fg(Theme.Current.Accent),
    };

    private static StyledText MetricCell(Finding finding)
    {
        if (finding.Bytes is { } bytes)
        {
            return new StyledText(ByteFormat.Column(bytes), new Style(Theme.Current.Success, Color.Default));
        }
        if (finding.Count is { } count)
        {
            return new StyledText(count.ToString("N0", CultureInfo.InvariantCulture), Theme.Current.MutedStyle);
        }
        return StyledText.Empty();
    }

    private static Table<HeapTypeStat> TopTypesTable(
        IReadOnlyList<HeapTypeStat> types,
        long totalBytes,
        ulong maxBytes,
        Action<NavigationTarget>? navigate)
    {
        Color[] colors = Sherlock.CLI.Rendering.Theme.ChartColors();
        var indexByType = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < types.Count; i++)
        {
            indexByType[types[i].TypeName] = i;
        }

        var table = new Table<HeapTypeStat>
        {
            ShowHeader = false,
            Striped = false,
            ShowScrollbar = false,
            Sortable = false,
            OnActivate = stat => navigate?.Invoke(new TypeTarget(stat.TypeName)),
        };
        table.Columns.AddRange(
        [
            NameColumn<HeapTypeStat>("Type", stat => DisplayNames.Type(stat.TypeName), share: 3),
            new TableColumn<HeapTypeStat>("Bar", Constraint.Length(MiniBarWidth), stat =>
            {
                int filled = Math.Clamp((int)Math.Round((double)stat.TotalSize / maxBytes * MiniBarWidth), 1, MiniBarWidth);
                Color color = colors[indexByType.GetValueOrDefault(stat.TypeName) % colors.Length];
                return StyledText.Of(new string('\u2588', filled)).Fg(color)
                    .Append(new string('\u2591', MiniBarWidth - filled)).Fg(Theme.Current.Border);
            }),
            BytesColumn<HeapTypeStat>("Size", stat => (long)stat.TotalSize, Theme.Current.Success),
            PercentColumn<HeapTypeStat>(stat => 100.0 * stat.TotalSize / totalBytes),
            CountColumn<HeapTypeStat>("Count", stat => stat.Count),
        ]);
        table.SetRows(types);
        return table;
    }

    private static Rule Section(string name) => new(StyledText.Of(name).Bold().Fg(Theme.Current.Info))
    {
        LabelPosition = Justify.Left,
        Style = Theme.Current.BorderStyle,
    };

    private static Label HintBar(string hint) => new(new StyledText(
        "  " + string.Join("  \u00b7  ", new[] { hint, "Tab switch view", "Backspace back", "q quit" }.Where(part => !string.IsNullOrEmpty(part))),
        Theme.Current.MutedStyle));

    private static (ProportionBar, Legend) ByGeneration(HeapGenerations generations)
    {
        (string Name, ulong Bytes, string Color)[] parts =
        [
            ("gen0", generations.Gen0, Palette.Hot),
            ("gen1", generations.Gen1, Palette.Name),
            ("gen2", generations.Gen2, Palette.Heading),
            ("LOH", generations.Large, Palette.Magenta),
            ("POH", generations.Pinned, Palette.Address),
            ("frozen", generations.Frozen, Palette.Muted),
        ];
        var bar = new ProportionBar();
        var legend = new Legend { Horizontal = true };
        foreach ((string name, ulong bytes, string hex) in parts)
        {
            if (name == "frozen" && bytes == 0)
            {
                continue;
            }
            Color color = Color.Hex(hex);
            if (bytes > 0)
            {
                bar.Segments.Add(new Segment(name, (long)bytes, color));
            }
            legend.Items.Add(new LegendItem(name, color, ByteFormat.Human(bytes)));
        }
        return (bar, legend);
    }
}
