using System;
using System.IO;
using System.Runtime.InteropServices;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The canvas's state as bytes, for checking that a drawing is reproducible (<c>RiverDrawingDump</c>): what every
/// source has drawn so far, before the canvas turns it into what the model reads.
/// </summary>
public sealed partial class RiverCanvas
{
    /// <summary>
    /// Writes the canvas's drawn state: its side and origin, then per pixel the width, order, water flag, level and
    /// cover, plane after plane, and the cover-all flag.
    /// </summary>
    /// <param name="writer">Where to.</param>
    internal void WriteDiagnosticState(BinaryWriter writer)
    {
        writer.Write(_size);
        writer.Write(_row0);
        writer.Write(_column0);
        writer.Write(MemoryMarshal.AsBytes(_widthBlocks.AsSpan()));
        writer.Write(_order);
        writer.Write(MemoryMarshal.AsBytes(_water.AsSpan()));
        writer.Write(MemoryMarshal.AsBytes(_level.AsSpan()));
        writer.Write(MemoryMarshal.AsBytes(_covered.AsSpan()));
        writer.Write(_coverAll);
    }

    /// <summary>A 64-bit FNV-1a hash of <see cref="WriteDiagnosticState"/>'s planes: equal drawings, equal hashes.</summary>
    internal ulong DiagnosticFingerprint()
    {
        ulong hash = Fnv1a(14695981039346656037UL, MemoryMarshal.AsBytes(_widthBlocks.AsSpan()));
        hash = Fnv1a(hash, _order);
        hash = Fnv1a(hash, MemoryMarshal.AsBytes(_water.AsSpan()));
        hash = Fnv1a(hash, MemoryMarshal.AsBytes(_level.AsSpan()));
        hash = Fnv1a(hash, MemoryMarshal.AsBytes(_covered.AsSpan()));
        return Fnv1a(hash, _coverAll ? stackalloc byte[] { 1 } : stackalloc byte[] { 0 });
    }

    /// <summary>Continues a 64-bit FNV-1a hash over <paramref name="bytes"/>.</summary>
    internal static ulong Fnv1a(ulong hash, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) hash = (hash ^ b) * 1099511628211UL;
        return hash;
    }
}
