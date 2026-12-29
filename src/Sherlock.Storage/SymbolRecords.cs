using System;
using System.Runtime.InteropServices;

namespace Sherlock.Storage;

// Field for field, the records of the native storage/symbols.hpp. Heap graphs use only StringRef and TypeRecord.

/// <summary>A slice of the Strings section.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct StringRef
{
    public uint Offset;
    public uint Length;
}

/// <summary>A module: its version id and file name.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ModuleRecord
{
    public Guid Mvid;
    public StringRef Name;
}

/// <summary>A method by identity (module and token) with its name parts.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MethodRecord
{
    public uint Module;
    public uint Token;
    public StringRef Namespace;
    public StringRef Type;
    public StringRef Name;
    public StringRef GenericParameters;
    public StringRef Parameters;
    public StringRef QualifiedParameters;
    public StringRef ReturnType;
    public StringRef QualifiedReturnType;
    public StringRef Problem;
}

/// <summary>A type's name.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct TypeRecord
{
    public StringRef Name;
}

/// <summary>A stack: a slice of the StackFrames pool of method indices.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct StackRecord
{
    public uint FirstFrame;
    public uint FrameCount;
}
