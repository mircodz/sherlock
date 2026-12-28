using System;

namespace Sherlock.Heap;

/// <summary>The dump can't be opened or walked, or the object asked about isn't in it.</summary>
public sealed class DumpAnalysisException : Exception
{
    public DumpAnalysisException(string message) : base(message) { }
    public DumpAnalysisException(string message, Exception inner) : base(message, inner) { }
}
