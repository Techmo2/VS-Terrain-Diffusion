namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// Where the pipeline's river-reading base model gets its rivers from when they are not routed by this
/// mod itself (<see cref="Core.OwnRivers"/>): the drawing of the world's river input sources
/// (<see cref="Api.RiverInputs"/>, drawn by <see cref="WorldGen.RiverInputDrawing"/>).
/// </summary>
public interface IRiverControlSource
{
    /// <summary>
    /// The rivers over native pixels [i0, i0 + size) x [j0, j0 + size), row-major: each pixel's Strahler
    /// order (0 for none), its water level in metres (NaN for none) and whether the drawing speaks there at
    /// all (1) or leaves the pixel to the model (0). The same window always gets the same answer.
    /// </summary>
    /// <param name="i0">First row (along Z).</param>
    /// <param name="j0">First column (along X).</param>
    /// <param name="size">Side.</param>
    /// <param name="orders">Receives size * size orders.</param>
    /// <param name="levels">Receives size * size levels; null when they are not wanted.</param>
    /// <param name="cover">Receives size * size cover flags.</param>
    void Window(int i0, int j0, int size, byte[] orders, float[] levels, byte[] cover);

    /// <summary>A line for the status report: the sources and what drawing has cost.</summary>
    string Status { get; }

    /// <summary>Forgets every drawing kept (the world changed).</summary>
    void Reset();
}
