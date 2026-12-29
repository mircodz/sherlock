using System;
using System.Threading;

namespace Sherlock.Heap;

/// <summary>A value computed by its first caller and shared with every later one. Concurrent callers wait for that
/// computation instead of repeating it. A computation that throws or is cancelled leaves nothing behind, so the next
/// caller tries again.</summary>
internal sealed class Once<T> where T : class
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private T? _value;

    /// <summary>The value if it has been computed, without computing it.</summary>
    public T? Value => Volatile.Read(ref _value);

    /// <summary>The value, computing it with <paramref name="compute"/> if no caller has yet. Waiting for another
    /// caller's computation stops when <paramref name="cancellationToken"/> is cancelled.</summary>
    public T Get(Func<T> compute, CancellationToken cancellationToken = default) => TryGet(compute, cancellationToken)!;

    /// <summary>As <see cref="Get"/>, for a computation that may find nothing: null isn't kept, so the next caller
    /// tries again.</summary>
    public T? TryGet(Func<T?> compute, CancellationToken cancellationToken = default)
    {
        if (Value is { } value)
        {
            return value;
        }
        _gate.Wait(cancellationToken);
        try
        {
            if (_value is null)
            {
                Volatile.Write(ref _value, compute());
            }
            return _value;
        }
        finally
        {
            _gate.Release();
        }
    }
}
