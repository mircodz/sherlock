using System;
using System.IO;
using System.Text;
using Sherlock.Storage;

namespace Sherlock.Heap;

/// <summary>Opens the heap graphs that <see cref="HeapGraphBuilder"/> writes.</summary>
internal static class HeapGraphStore
{
    public const uint Version = 3;

    private static readonly SectionType[] Required =
    [
        SectionType.GraphMeta, SectionType.GraphAddresses, SectionType.GraphSizes, SectionType.GraphTypeIds, SectionType.Strings,
        SectionType.Types, SectionType.GraphOffsets, SectionType.GraphEdges, SectionType.GraphRoots,
    ];

    /// <summary>Loads a graph if there's one to use: readable, and built from the dump at <paramref name="sourcePath"/>
    /// as it is now.</summary>
    public static HeapGraph? TryLoad(string path, string sourcePath)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            return Load(path, sourcePath);
        }
        catch
        {
            return null; // rebuilt over it
        }
    }

    /// <summary>Loads a graph that matches <paramref name="sourcePath"/>, or null when it doesn't. Columns stay in
    /// the mapping, which the graph owns.</summary>
    public static HeapGraph? Load(string path, string? sourcePath = null)
    {
        SlabFile slab = SlabFile.Open(path, SlabKind.Graph, Version);
        try
        {
            foreach (SectionType section in Required)
            {
                if (!slab.Has(section))
                {
                    throw new InvalidDataException($"The heap graph has no {section} section.");
                }
            }
            Column<GraphMeta> metaColumn = slab.GetColumn<GraphMeta>(SectionType.GraphMeta);
            if (metaColumn.Length != 1)
            {
                throw new InvalidDataException("The heap graph's metadata is malformed.");
            }
            GraphMeta meta = metaColumn[0];
            if (sourcePath is not null && SourceStamp(sourcePath) != (meta.SourceLength, meta.SourceModified))
            {
                slab.Dispose();
                return null;
            }

            return new HeapGraph(
                meta.Id,
                slab.GetColumn<ulong>(SectionType.GraphAddresses).AsMemory(),
                slab.GetColumn<uint>(SectionType.GraphSizes).AsMemory(),
                slab.GetColumn<LargeSize>(SectionType.GraphLargeSizes).AsMemory(),
                slab.GetColumn<long>(SectionType.GraphOffsets).AsMemory(),
                new EdgeColumn(slab.GetColumn<int>(SectionType.GraphEdges)),
                slab.GetColumn<int>(SectionType.GraphTypeIds).AsMemory(),
                DecodeNames(slab.Blob(SectionType.Strings), slab.GetColumn<TypeRecord>(SectionType.Types)),
                meta.FreeBytes,
                meta.FreeCount,
                slab.GetColumn<HeapRootRecord>(SectionType.GraphRoots).AsMemory(),
                slab);
        }
        catch
        {
            slab.Dispose();
            throw;
        }
    }

    /// <summary>What a graph records of its dump, to notice when the file has changed.</summary>
    public static (long Length, long Modified) SourceStamp(string path)
    {
        (long length, DateTime written) = MappedFile.Stat(path);
        return (length, written.Ticks);
    }

    public static (byte[] Strings, TypeRecord[] Types) EncodeNames(string[] names)
    {
        var types = new TypeRecord[names.Length];
        var strings = new MemoryStream();
        for (int i = 0; i < names.Length; i++)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(names[i]);
            types[i] = new TypeRecord { Name = new StringRef { Offset = checked((uint)strings.Length), Length = (uint)utf8.Length } };
            strings.Write(utf8);
        }
        return (strings.ToArray(), types);
    }

    private static string[] DecodeNames(byte[] strings, Column<TypeRecord> types)
    {
        var names = new string[types.Length];
        for (int i = 0; i < names.Length; i++)
        {
            StringRef name = types[i].Name;
            if ((ulong)name.Offset + name.Length > (ulong)strings.Length)
            {
                throw new InvalidDataException("A type name runs past the string table.");
            }
            names[i] = Encoding.UTF8.GetString(strings, (int)name.Offset, (int)name.Length);
        }
        return names;
    }
}
