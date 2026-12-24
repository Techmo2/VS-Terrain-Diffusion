using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Diagnostic, for proving that river drawings are reproducible: with the environment variable
/// <c>TDIFF_RIVER_DUMP</c> set to a directory, every window <see cref="RiverInputDrawing"/> draws is written there,
/// the canvas after each source and the drawing the model reads, and logged with their hashes. Two runs of the same
/// world can then be compared window by window and source by source; a window drawn twice in one run is compared
/// with its first drawing on the spot.
///
/// <para>Files, per window (first row, first column, side in native pixels):
/// <c>r{row}_c{column}_s{side}.{source}.canvas</c> (<see cref="RiverCanvas.WriteDiagnosticState"/>) and
/// <c>r{row}_c{column}_s{side}.final</c> (orders, levels, cover). A redrawing that differs is kept beside them
/// with <c>.redraw</c> added.</para>
///
/// <para>Off, as it is unless the variable is set, it costs one null check per source per window.</para>
/// </summary>
internal static class RiverDrawingDump
{
    /// <summary>Where the dump goes; null when off.</summary>
    private static readonly string Directory = Environment.GetEnvironmentVariable("TDIFF_RIVER_DUMP") is { Length: > 0 } path
        ? System.IO.Directory.CreateDirectory(path).FullName
        : null;

    /// <summary>Each window's first drawing's hash, to compare redrawings with.</summary>
    private static readonly ConcurrentDictionary<(int Row, int Column, int Size), ulong> FirstDrawings = new();

    /// <summary>Whether the dump is on.</summary>
    public static bool Enabled => Directory != null;

    /// <summary>
    /// Records the canvas once <paramref name="sourceId"/> has drawn on it. A retried window overwrites what its
    /// failed attempt recorded.
    /// </summary>
    /// <returns>The canvas's hash, for the window's log line.</returns>
    public static ulong Source((int Row, int Column, int Size) key, string sourceId, RiverCanvas canvas)
    {
        using (var writer = new BinaryWriter(File.Create(PathOf(key, $"{sourceId}.canvas.tmp"))))
            canvas.WriteDiagnosticState(writer);
        return canvas.DiagnosticFingerprint();
    }

    /// <summary>
    /// Records a window's finished drawing and logs it with its sources' hashes. Drawn before, it is compared with
    /// the first drawing: a difference is logged as a warning and kept as <c>.redraw</c> files.
    /// </summary>
    /// <param name="key">The window.</param>
    /// <param name="sourceHashes">"id=hash" per source, in drawing order.</param>
    /// <param name="orders">The orders the model reads.</param>
    /// <param name="levels">The levels.</param>
    /// <param name="cover">The cover.</param>
    /// <param name="ahead">Whether a worker drew it ahead of its tile.</param>
    /// <param name="logger">The server log.</param>
    public static void Final((int Row, int Column, int Size) key, string sourceHashes, byte[] orders, float[] levels,
                             byte[] cover, bool ahead, ILogger logger)
    {
        ulong hash = RiverCanvas.Fnv1a(14695981039346656037UL, orders);
        hash = RiverCanvas.Fnv1a(hash, MemoryMarshal.AsBytes(levels.AsSpan()));
        hash = RiverCanvas.Fnv1a(hash, cover);

        bool first = FirstDrawings.TryAdd(key, hash);
        bool same = first || FirstDrawings[key] == hash;
        string suffix = first ? "" : same ? null : ".redraw";
        if (suffix == null)
        {
            foreach (string temporary in System.IO.Directory.GetFiles(Directory, Name(key) + ".*.canvas.tmp"))
                File.Delete(temporary);
        }
        else
        {
            foreach (string temporary in System.IO.Directory.GetFiles(Directory, Name(key) + ".*.canvas.tmp"))
                File.Move(temporary, temporary[..^".tmp".Length] + suffix, overwrite: true);
            using var writer = new BinaryWriter(File.Create(PathOf(key, "final" + suffix)));
            writer.Write(orders);
            writer.Write(MemoryMarshal.AsBytes(levels.AsSpan()));
            writer.Write(cover);
        }

        string line = $"RIVERDUMP window {key.Row} {key.Column} {key.Size} {(ahead ? "ahead" : "here")} " +
                      $"{sourceHashes} final={hash:X16}{(first ? "" : same ? " redraw-same" : " REDRAW-DIFFERS")}";
        if (same) logger.Notification("[{0}] {1}", DiffusionPaths.ModId, line);
        else logger.Warning("[{0}] {1}", DiffusionPaths.ModId, line);
    }

    /// <summary>A window's file name stem.</summary>
    private static string Name((int Row, int Column, int Size) key) => $"r{key.Row}_c{key.Column}_s{key.Size}";

    /// <summary>A window's file of one kind.</summary>
    private static string PathOf((int Row, int Column, int Size) key, string kind) =>
        Path.Combine(Directory, $"{Name(key)}.{kind}");
}
