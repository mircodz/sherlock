using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cellar.Layout;
using Cellar.Primitives;
using Cellar.Terminal;
using Cellar.Text;
using Cellar.Theming;
using Cellar.Widgets;
using Cellar.Widgets.Charts.Trees;
using Sherlock.Core;
using Sherlock.Core.Profiling;
using Sherlock.Core.Store;
using Sherlock.Heap;
using static Sherlock.CLI.Tui.ViewFormatting;

namespace Sherlock.CLI.Tui;

/// <summary>The snapshot library, and the pages of the snapshot opened from it.</summary>
public static class SnapshotExplorer
{
    /// <summary>Goes back a page. A view sees it first, so a filter box can still delete with it.</summary>
    internal const Key BackKey = Key.Backspace;

    /// <summary>Quits, unless the view used the key: a filter box can type a q.</summary>
    internal static bool IsQuitKey(InputEvent input) => input is KeyEvent { IsChar: true } key && key.Rune.Value == 'q';

    public static async Task<int> Run()
    {
        Rendering.Theme.ApplyCellar();
        var store = SnapshotStore.Default();
        var sessionGroups = store.Sessions
            .OrderByDescending(session => session.CreatedAt)
            .Select(session => (
                Session: session,
                Entries: session.Processes
                    .SelectMany(process => process.Snapshots.Select(snapshot => new LibraryEntry(session, process, snapshot)))
                    .Where(entry => entry.Snapshot.Exists)
                    .OrderByDescending(entry => entry.Snapshot.CreatedAt)
                    .ToList()))
            .Where(group => group.Entries.Count > 0)
            .ToList();
        if (sessionGroups.Count == 0)
        {
            Console.Error.WriteLine("No snapshots in the library. Capture one with `sl collect` or `sl run` first.");
            return 1;
        }

        var navigation = new Navigator { BackKey = BackKey };
        OpenedSnapshot? current = null;
        LibraryEntry? diffBase = null;

        OpenedSnapshot EnsureOpened(SnapshotEntry entry)
        {
            // Opening the snapshot that's already open keeps what it has analyzed.
            if (current?.Entry.Id != entry.Id)
            {
                Snapshot snapshot = store.Open(entry.Id);
                current?.Close();
                current = new OpenedSnapshot(snapshot, entry);
            }
            return current;
        }

        void Open(SnapshotEntry entry)
        {
            OpenedSnapshot opened = EnsureOpened(entry);
            void Navigate(NavigationTarget target) => navigation.Push(Page(opened, target, Navigate));
            navigation.Push(new Page(entry.Id, Workspace(opened, Navigate)));
        }

        void OpenDiff(LibraryEntry baseline, LibraryEntry target)
        {
            if (baseline.Snapshot.CreatedAt > target.Snapshot.CreatedAt)
            {
                (baseline, target) = (target, baseline);
            }
            SnapshotEntry baseSnapEntry = baseline.Snapshot;
            SnapshotEntry targetSnapEntry = target.Snapshot;
            OpenedSnapshot opened = EnsureOpened(targetSnapEntry);
            void Navigate(NavigationTarget nav) => navigation.Push(Page(opened, nav, Navigate));
            // Cumulative allocation traffic deltas only make sense between two snapshots of the same process run.
            bool sameProcess = baseline.Session.Id == target.Session.Id && baseline.Process.Pid == target.Process.Pid;
            bool hasTraffic = sameProcess && baseSnapEntry.HasAllocations && targetSnapEntry.HasAllocations;
            Widget heapDiff = opened.Background((targetSnapshot, cancellation) =>
            {
                using Snapshot baseSnapshot = store.Open(baseSnapEntry.Id);
                List<TypeDiffRow> rows = DiffView.Compute(
                    baseSnapshot.Heap.GetHistogram(cancellation),
                    targetSnapshot.Heap.GetHistogram(cancellation));
                return DiffView.Create(baseSnapEntry.Id, targetSnapEntry.Id, rows, Navigate, tabbed: hasTraffic);
            });
            if (!hasTraffic)
            {
                navigation.Push(new Page($"Diff {baseSnapEntry.Id} \u2192 {targetSnapEntry.Id}", heapDiff));
                return;
            }

            bool sampled = baseSnapEntry.IsSampled || targetSnapEntry.IsSampled;
            var trafficGate = new Lock();
            AllocationProfile? cachedTraffic = null;
            AllocationProfile? Traffic(Snapshot targetSnapshot)
            {
                lock (trafficGate)
                {
                    if (cachedTraffic is not null)
                    {
                        return cachedTraffic;
                    }
                    using Snapshot baseSnapshot = store.Open(baseSnapEntry.Id);
                    if (baseSnapshot.Allocations is not { } baseAlloc || targetSnapshot.Allocations is not { } targetAlloc)
                    {
                        return null;
                    }
                    return cachedTraffic = AllocationProfile.Diff(baseAlloc, targetAlloc);
                }
            }

            Tabs tabs = Views()
                .Add("Heap \u0394", heapDiff)
                .Add("Traffic \u0394", opened.Background((snapshot, _) => AllocationsView.ByType(Traffic(snapshot), Navigate, sampled)))
                .Add("Traffic tree", opened.Background((snapshot, _) => AllocationsView.Flow(Traffic(snapshot))))
                .Add("Hot methods", opened.Background((snapshot, _) => AllocationsView.Hot(Traffic(snapshot), Navigate, sampled)));
            navigation.Push(new Page($"Diff {baseSnapEntry.Id} \u2192 {targetSnapEntry.Id}", tabs));
        }

        TreeView<CatalogRow> tree = BuildCatalogTree(sessionGroups, () => diffBase?.Snapshot.Id, Open);
        var libraryHint = new Label(LibraryHint(null));
        var libraryRoot = new Stack(Direction.Vertical)
            .Add(new Panel(tree, " Snapshots "), Constraint.Fill())
            .Add(libraryHint, Constraint.Length(1));
        navigation.Reset(new Page("Snapshots", libraryRoot));

        using var terminal = new AnsiTerminal();
        using var app = new App(terminal);
        app.Root = navigation;
        app.OnUnhandledEvent = input =>
        {
            if (navigation.Depth == 1 && input is KeyEvent key)
            {
                if (key.Key == Key.Escape && diffBase is not null)
                {
                    diffBase = null;
                    libraryHint.Content = LibraryHint(null);
                    return true;
                }
                if (key.IsChar && key.Rune.Value == 'd' && tree.SelectedNode?.Value.Entry is { } selected)
                {
                    if (diffBase is null)
                    {
                        diffBase = selected;
                        libraryHint.Content = LibraryHint(diffBase.Snapshot.Id);
                    }
                    else if (diffBase.Snapshot.Id == selected.Snapshot.Id)
                    {
                        diffBase = null;
                        libraryHint.Content = LibraryHint(null);
                    }
                    else
                    {
                        LibraryEntry baseline = diffBase;
                        diffBase = null;
                        libraryHint.Content = LibraryHint(null);
                        OpenDiff(baseline, selected);
                    }
                    return true;
                }
            }
            if (!IsQuitKey(input))
            {
                return false;
            }
            app.Quit();
            return true;
        };
        app.OnError = error =>
        {
            ShowError(app, error);
            return true;
        };
        try
        {
            await app.RunAsync();
            return 0;
        }
        finally
        {
            current?.Close();
        }
    }

    private static Page Page(OpenedSnapshot opened, NavigationTarget target, Action<NavigationTarget> navigate) => target switch
    {
        ObjTarget obj => new Page(Rendering.Addresses.Format(obj.Address), ObjectView.Create(opened, obj.Address, obj.Tab, navigate)),
        TypeTarget type => new Page(Rendering.DisplayNames.Type(type.Type), TypePage(opened, type, navigate)),
        MethodTarget method => new Page(method.Method.Label, AllocationsView.ForMethod(opened.Snapshot.Allocations, method.Method, navigate, opened.Entry.IsSampled)),
        DuplicateStringsTarget => new Page("Duplicate strings", opened.Background((snapshot, cancellation) => HealthView.DuplicateStrings(snapshot.Heap.DuplicateStrings(100, cancellation)))),
        FinalizersTarget => new Page("Finalizers", opened.Background((snapshot, cancellation) => HealthView.Finalizers(snapshot.Heap.Finalizers(cancellation), navigate))),
        _ => throw new ArgumentException("Unknown explorer navigation target.", nameof(target)),
    };

    private static Widget Workspace(OpenedSnapshot opened, Action<NavigationTarget> navigate)
    {
        SnapshotEntry entry = opened.Entry;
        Tabs tabs = Views()
            .Add("Health", opened.Background((snapshot, cancellation) => HealthView.Create(Overview(snapshot, entry, cancellation), navigate)))
            .Add("Types", opened.Background((snapshot, cancellation) => TypesView.Create(snapshot.Heap.GetHistogram(cancellation), navigate)))
            .Add("Retention", opened.Background((snapshot, cancellation) => RetentionView.Create(snapshot.Heap.GetDominatorTree(cancellation), navigate)))
            .Add("Retained types", opened.Background((snapshot, cancellation) => RetentionView.ByType(snapshot.Heap.GetDominatorTree(cancellation), navigate)))
            .Add("Retention map", opened.Background((snapshot, cancellation) => RetentionView.Flame(snapshot.Heap.GetDominatorTree(cancellation))));
        if (!entry.HasAllocations)
        {
            return tabs.Add("Allocations", AllocationsView.MissingProfile("Allocations"));
        }
        return tabs
            .Add("Allocations", opened.Background((snapshot, _) => AllocationsView.ByType(snapshot.Allocations, navigate, entry.IsSampled)))
            .Add("Call tree", opened.Background((snapshot, _) => AllocationsView.Flow(snapshot.Allocations)))
            .Add("Hot methods", opened.Background((snapshot, _) => AllocationsView.Hot(snapshot.Allocations, navigate, entry.IsSampled)));
    }

    private static Widget TypePage(OpenedSnapshot opened, TypeTarget target, Action<NavigationTarget> navigate)
    {
        Tabs tabs = Views()
            .Add("Instances", opened.Background((snapshot, cancellation) =>
                TypesView.Instances(snapshot.Heap.Instances(target.Type, 200, cancellation, exact: true), target.Type, navigate)))
            .Add("Retention", opened.Background((snapshot, cancellation) =>
                RetentionView.SimilarRetention(snapshot.Heap.GetDominatorTree(cancellation), target.Type, navigate)))
            .Add("Sizes", opened.Background((snapshot, cancellation) =>
                TypesView.SizeDistribution(snapshot.Heap.SizeDistribution(target.Type, cancellation), target.Type)))
            .Add("Call tree", opened.Background((snapshot, _) => AllocationsView.ForType(snapshot.Allocations, target.Type, navigate)));
        tabs.ActiveIndex = target.Tab == TypeTab.Allocations ? 3 : 0;
        return tabs;
    }

    private static StyledText LibraryHint(string? baseId) => baseId is null
        ? new StyledText("  \u2191\u2193 move  \u00b7  \u2192\u2190 expand  \u00b7  Enter open  \u00b7  d compare  \u00b7  q quit", Theme.Current.MutedStyle)
        : StyledText.Of($"  base: {baseId}").Bold().Fg(Theme.Current.Secondary)
            .Append("  \u00b7  move to target and press d to diff  \u00b7  Esc cancel").Fg(Theme.Current.Muted);

    private static TreeView<CatalogRow> BuildCatalogTree(
        IReadOnlyList<(Session Session, List<LibraryEntry> Entries)> groups,
        Func<string?> diffBaseId,
        Action<SnapshotEntry> openSnapshot)
    {
        TreeView<CatalogRow> tree = null!;
        tree = new TreeView<CatalogRow>
        {
            ShowHeader = true,
            ShowGuides = true,
            Striped = true,
            RenderLabel = node =>
            {
                CatalogRow row = node.Value;
                if (row.Entry is not { } entry)
                {
                    string title = row.Session.Root?.Name ?? row.Session.Command ?? row.Session.Kind.ToString().ToLowerInvariant();
                    return StyledText.Of(row.Session.Id).Bold().Fg(Theme.Current.Info)
                        .Append($"  {Printable.Escape(Rendering.TextUtil.Preview(title, 44))}").Fg(Theme.Current.Foreground);
                }
                StyledText label = StyledText.Of(entry.Snapshot.Id).Fg(Theme.Current.Secondary);
                if (diffBaseId() == entry.Snapshot.Id)
                {
                    label.Append(" *").Bold().Fg(Theme.Current.Success);
                }
                string appName = entry.Process.Name is { } name ? Printable.Escape(name) : "?";
                label.Append($"  {appName}").Fg(Theme.Current.Accent)
                    .Append($" ({entry.Process.Pid})").Fg(Theme.Current.Muted);
                if (entry.Snapshot.Label is { } tag)
                {
                    label.Append($"  [{Printable.Escape(tag)}]").Fg(Theme.Current.Foreground);
                }
                return label;
            },
            OnActivate = node =>
            {
                if (node.Value.Entry is { } entry)
                {
                    openSnapshot(entry.Snapshot);
                }
                else
                {
                    node.Toggle();
                    tree.MarkDirty();
                }
            },
        };
        tree.Columns.Add(new TreeColumn<CatalogRow>("When", 12, node =>
            new StyledText(
                node.Value.Entry is { } entry
                    ? When(entry.Snapshot)
                    : node.Value.Session.CreatedAt.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                Theme.Current.MutedStyle)));
        tree.Columns.Add(new TreeColumn<CatalogRow>("On disk", 11, node =>
            new StyledText(ByteFormat.Column(node.Value.TotalSizeBytes), new Style(Theme.Current.Success, Color.Default))));
        tree.Columns.Add(new TreeColumn<CatalogRow>("Contents", 38, node =>
            new StyledText(
                node.Value.Entry is { } entry
                    ? SnapshotContents(entry.Snapshot)
                    : Count(node.Value.SnapshotCount, "snapshot"),
                Theme.Current.MutedStyle)));

        for (int i = 0; i < groups.Count; i++)
        {
            (Session session, List<LibraryEntry> entries) = groups[i];
            long totalSize = entries.Sum(e => e.Snapshot.TotalSizeBytes);
            var root = new TreeNode<CatalogRow>(new CatalogRow(session, null, entries.Count, totalSize));
            foreach (LibraryEntry entry in entries)
            {
                root.AddChild(new CatalogRow(session, entry, 1, entry.Snapshot.TotalSizeBytes));
            }
            if (i < 3)
            {
                root.Expand();
            }
            tree.AddRoot(root);
        }
        return tree;
    }

    private static string When(SnapshotEntry snapshot) => snapshot.CreatedAt.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static HeapOverview Overview(Snapshot snapshot, SnapshotEntry entry, CancellationToken cancellation)
    {
        DumpInfo info = snapshot.Heap.Info;
        string gc = info.ServerGc ? $"server GC, {info.HeapCount} heaps" : "workstation GC";
        string captured = When(entry) + (entry.Reason is { } reason ? $" \u00b7 on {reason}" : "");
        return new HeapOverview(
            entry.Id,
            snapshot.Heap.GetHistogram(cancellation),
            snapshot.Heap.Generations,
            $"{info.ClrFlavor} {info.ClrVersion} \u00b7 {gc}",
            captured,
            snapshot.Diagnose(cancellation),
            entry.IsSampled);
    }

    /// <summary>Shows what went wrong over the page, such as a snapshot that won't open, instead of ending the explorer.
    /// Esc closes it.</summary>
    private static void ShowError(App app, Exception error)
    {
        bool expected = error is DumpAnalysisException or IOException or InvalidDataException or UnauthorizedAccessException;
        string message = expected ? error.Message : $"{error.GetType().Name}: {error.Message}";
        var text = new Label(StyledText.Of(message).Fg(Theme.Current.Foreground).Append("\n\nEsc to close").Fg(Theme.Current.Muted), wrap: true);
        app.PushOverlay(new Overlay(new Panel(text, " Error "))
        {
            WidthPercent = 60,
            Height = 9,
        });
    }

    private sealed record LibraryEntry(Session Session, ProcessRecord Process, SnapshotEntry Snapshot);
    private sealed record CatalogRow(Session Session, LibraryEntry? Entry, int SnapshotCount, long TotalSizeBytes);
}
