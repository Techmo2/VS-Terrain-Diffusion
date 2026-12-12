using System;
using System.IO;
using TerrainDiffusion.Water.Valleys;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Study output: everything a box's solve reads, written beside the solved boxes (<see cref="DumpFolder"/>), so
/// the solver can be run again offline on exactly the same input.
/// </summary>
public sealed partial class WorldWater
{
    /// <summary>How many boxes out from a solved box the heights are written: enough to replay it at the largest
    /// reach.</summary>
    private const int CaptureHeightReach = 3;

    /// <summary>How many boxes out from a solved box the coarse order is written, beyond the reach.</summary>
    private const int CaptureOrderMargin = 2;

    /// <summary>
    /// Writes the solver settings (<c>settings.json</c>), the heights of every box within
    /// <see cref="CaptureHeightReach"/> of <paramref name="box"/> (<c>height_{row}_{column}.bin</c>, float32
    /// row-major, once each; generated if the solve did not read them) and the coarse order around it (<c>order_{row}_{column}.txt</c>: row, column, parent side, discharge, and the
    /// four "ranks below" flags per neighbour side, the basin lake level and the canyon level).
    /// </summary>
    private void Capture(BoxCoord box)
    {
        try
        {
            string settings = Path.Combine(DumpFolder, "settings.json");
            if (!File.Exists(settings)) File.WriteAllText(settings, System.Text.Json.JsonSerializer.Serialize(Solver));
            for (int row = -CaptureHeightReach; row <= CaptureHeightReach; row++)
            for (int column = -CaptureHeightReach; column <= CaptureHeightReach; column++)
            {
                if (Math.Abs(row) + Math.Abs(column) > CaptureHeightReach) continue;
                var read = new BoxCoord(box.Row + row, box.Column + column);
                string path = Path.Combine(DumpFolder, $"height_{read.Row}_{read.Column}.bin");
                if (File.Exists(path)) continue;
                // Beyond the solve's own reads too, so the box can be replayed at any reach
                if (!_inputs.TryGetValue(read, out BoxInput input)) input = ReadInput(read);
                var bytes = new byte[input.Heights.Length * sizeof(float)];
                Buffer.BlockCopy(input.Heights, 0, bytes, 0, bytes.Length);
                File.WriteAllBytes(path, bytes);
            }
            if (_coarse == null) return;
            int margin = CaptureHeightReach + CaptureOrderMargin;
            _coarse.Ensure(box.Row - margin, box.Column - margin, box.Row + margin, box.Column + margin);
            CaptureCoarse(box);
            using var order = new StreamWriter(Path.Combine(DumpFolder, $"order_{box.Row}_{box.Column}.txt"));
            for (int row = -(CaptureHeightReach + CaptureOrderMargin); row <= (CaptureHeightReach + CaptureOrderMargin); row++)
            for (int column = -(CaptureHeightReach + CaptureOrderMargin); column <= (CaptureHeightReach + CaptureOrderMargin); column++)
            {
                var at = new BoxCoord(box.Row + row, box.Column + column);
                order.Write($"{at.Row} {at.Column} {_coarse.ParentSide(at)} {_coarse.Discharge(at):R}");
                for (int side = 0; side < BoxSide.Count; side++) order.Write(_coarse.RanksBelow(at.Neighbour(side), at) ? " 1" : " 0");
                order.WriteLine($" {Number(_coarse.LakeLevel(at))} {Number(_coarse.CanyonLevel(at))}");
            }
        }
        catch (IOException)
        {
            // Study output only.
        }
    }

    /// <summary>A level as the replay reads it back: NaN, Infinity or round-trip digits.</summary>
    private static string Number(float value) => float.IsNaN(value) ? "NaN"
        : float.IsPositiveInfinity(value) ? "Infinity"
        : value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Coarse cells per side of a captured coarse square.</summary>
    private const int CaptureCoarseCells = 32;

    /// <summary>How many coarse squares out from a solved box's square are captured.</summary>
    private const int CaptureCoarseSquares = 4;

    /// <summary>
    /// Writes the coarse model around a box (<c>coarse_{row}_{column}.bin</c> per square of
    /// <see cref="CaptureCoarseCells"/>² cells, once each): mean elevation, fifth-percentile elevation (metres)
    /// and runoff (mm/yr), float32 row-major one after the other.
    /// </summary>
    private void CaptureCoarse(BoxCoord box)
    {
        int n = CaptureCoarseCells, cells = n * n;
        int si = FloorDiv(box.Row, n), sj = FloorDiv(box.Column, n);
        for (int ti = si - CaptureCoarseSquares; ti <= si + CaptureCoarseSquares; ti++)
        for (int tj = sj - CaptureCoarseSquares; tj <= sj + CaptureCoarseSquares; tj++)
        {
            string path = Path.Combine(DumpFolder, $"coarse_{ti}_{tj}.bin");
            if (File.Exists(path)) continue;
            float[] mean = new float[cells], low = new float[cells], rain = new float[cells], heat = new float[cells];
            if (!_provider.CoarseRegion(ti * n, tj * n, n, mean, rain, heat, low)) continue;
            var runoff = new float[cells];
            for (int k = 0; k < cells; k++) runoff[k] = mean[k] > 0f ? RiverGeometry.Runoff(rain[k], heat[k]) : 0f;
            var bytes = new byte[3 * cells * sizeof(float)];
            Buffer.BlockCopy(mean, 0, bytes, 0, cells * 4);
            Buffer.BlockCopy(low, 0, bytes, cells * 4, cells * 4);
            Buffer.BlockCopy(runoff, 0, bytes, 2 * cells * 4, cells * 4);
            File.WriteAllBytes(path, bytes);
        }
    }
}
