using System.Diagnostics;
using System.Threading;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// How long shaping the river valleys into tiles has taken (<c>TerrainDiffusionProvider.ShapeValleys</c>): the
/// shaping itself, and apart from it the time spent reading the model's heights the floors are laid from (mostly the
/// pipeline's cache; a first read of new land runs the models). Thread safe.
/// </summary>
internal sealed class ValleyTiming
{
    /// <summary>Tiles shaped, and the stopwatch ticks spent shaping and reading heights.</summary>
    private long _tiles, _shapingTicks, _readingTicks;

    /// <summary>Counts one tile.</summary>
    /// <param name="shapingTicks">Stopwatch ticks spent shaping it, reading heights not included.</param>
    /// <param name="readingTicks">Stopwatch ticks spent reading the model's heights for it.</param>
    public void Add(long shapingTicks, long readingTicks)
    {
        Interlocked.Increment(ref _tiles);
        Interlocked.Add(ref _shapingTicks, shapingTicks);
        Interlocked.Add(ref _readingTicks, readingTicks);
    }

    /// <summary>One line: tiles shaped, and the mean milliseconds each spent shaping and reading heights.</summary>
    public override string ToString()
    {
        long tiles = Interlocked.Read(ref _tiles);
        if (tiles == 0) return "valleys 0 tiles";
        double perTile = 1000.0 / Stopwatch.Frequency / tiles;
        return $"valleys {tiles} tiles, {Interlocked.Read(ref _shapingTicks) * perTile:F1} ms each " +
               $"(+ {Interlocked.Read(ref _readingTicks) * perTile:F1} ms reading heights)";
    }
}
