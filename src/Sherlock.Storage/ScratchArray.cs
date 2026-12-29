using System;
using System.IO;
using System.IO.MemoryMappedFiles;

namespace Sherlock.Storage;

/// <summary>
/// A working array in a temporary file mapped for reading and writing, so a heap-sized array pages to disk instead of
/// growing the process. It starts zeroed, with its space on disk reserved, as <see cref="SlabBuilder.Map"/> does. The file
/// is unlinked at once on Unix, so nothing is left behind even if the process dies, and deleted on close on Windows.
/// </summary>
internal sealed unsafe class ScratchArray<T> : IDisposable where T : unmanaged
{
    private readonly FileStream _file;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private bool _disposed;

    public ScratchArray(string directory, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        Length = length;
        long bytes = Math.Max(checked(length * sizeof(T)), 1); // a mapping can't be empty
        string path = Path.Combine(directory, $".scratch-{Guid.NewGuid():N}");
        _file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 0,
            Options = OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None,
            PreallocationSize = bytes,
        });
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(path);
            }
            _file.SetLength(bytes);
            _map = MemoryMappedFile.CreateFromFile(_file, null, bytes, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            _view = _map.CreateViewAccessor(0, bytes, MemoryMappedFileAccess.ReadWrite);
            byte* pointer = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            Pointer = (T*)pointer;
        }
        catch
        {
            _view?.Dispose();
            _map?.Dispose();
            _file.Dispose();
            throw;
        }
    }

    public long Length { get; }

    /// <summary>The first element, valid until disposal.</summary>
    public T* Pointer { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.SafeMemoryMappedViewHandle.Dispose(); // first, as disposing a view that's still mapped writes it to disk
        _view.Dispose();
        _map.Dispose();
        _file.Dispose();
    }
}
