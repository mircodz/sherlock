using System;
using Sherlock.Core.Profiling;

namespace Sherlock.CLI.Tui;

internal enum ObjectTab { Inspect, Roots, Allocation }
internal enum TypeTab { Instances, Allocations }

internal abstract record NavigationTarget
{
    private sealed class LinkBox(NavigationTarget target)
    {
        public NavigationTarget Target { get; } = target;
    }

    /// <summary>Wraps a target in a reference-distinct link payload so hovering one occurrence in a list/tree
    /// doesn't highlight every other row with an equal value-typed target.</summary>
    public static object Link(NavigationTarget target) => new LinkBox(target);

    public static NavigationTarget FromLink(object payload) => payload switch
    {
        LinkBox box => box.Target,
        NavigationTarget target => target,
        _ => throw new ArgumentException("Unknown explorer navigation target.", nameof(payload)),
    };
}

internal sealed record ObjTarget(ulong Address, ObjectTab Tab = ObjectTab.Inspect) : NavigationTarget;
internal sealed record TypeTarget(string Type, TypeTab Tab = TypeTab.Instances) : NavigationTarget;
internal sealed record MethodTarget(MethodFrame Method) : NavigationTarget;
internal sealed record DuplicateStringsTarget : NavigationTarget;
internal sealed record FinalizersTarget : NavigationTarget;
