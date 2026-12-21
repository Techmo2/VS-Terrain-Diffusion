using System;
using System.IO;
using TerrainDiffusion.Water.Valleys;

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

    /// <summary>
    /// Writes the solver settings (<c>settings.json</c>), the heights of every box within
    /// <see cref="CaptureHeightReach"/> of <paramref name="box"/> (<c>height_{row}_{column}.bin</c>, float32
    /// row-major, once each; generated if the solve did not read them).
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
        }
        catch (IOException)
        {
            // Study output only.
        }
    }
}
