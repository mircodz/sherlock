using System.Collections.Generic;

namespace Sherlock.Heap;

/// <summary>What an <see cref="ObjectValue"/> holds. References and structs can be expanded.</summary>
public enum ObjectValueKind
{
    Number,
    Boolean,
    Character,
    String,
    Reference,
    Struct,
    Null,
    Pointer,
    Unreadable,
    Other
}

/// <summary>A bounded preview. Struct addresses point to interior data, not managed objects.</summary>
public sealed record ObjectValue(
    string Name,
    string TypeName,
    string Value,
    ObjectValueKind Kind,
    ulong? Address = null,
    ulong? Size = null,
    ulong? MethodTable = null,
    int? Offset = null)
{
    public bool CanExpand => Kind is ObjectValueKind.Reference or ObjectValueKind.Struct;
}

/// <summary>Some of a value's children, starting at <c>StartIndex</c>. For a collection, <c>CollectionCount</c> is how many
/// elements it holds and <c>Capacity</c> the length of the array behind it.</summary>
public sealed record InspectionPage(
    IReadOnlyList<ObjectValue> Items,
    int TotalCount,
    int StartIndex,
    int? CollectionCount = null,
    int? Capacity = null)
{
    /// <summary>Whether the collection's own fields can be listed instead.</summary>
    public bool HasRawFields { get; init; }

    public int NextIndex => StartIndex + Items.Count;
    public bool HasMore => NextIndex < TotalCount;
}
