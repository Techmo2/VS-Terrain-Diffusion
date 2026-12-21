namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The shapes of the large boulders that lie on talus: blocks of rock a few metres across, too big to be
/// one of vanilla's loose-boulder decorations. Each is a mound of rock blocks stacked on the ground at
/// each column it covers, given as a height per column around its centre.
/// </summary>
/// <remarks>
/// Rockfall debris spans every size from grit to house-sized blocks, the numbers falling steeply as size
/// rises, so the sizes here are weighted heavily towards the smallest. Shapes are symmetric, and roughened
/// per column by the caller so no two look alike.
/// </remarks>
public static class TalusBoulders
{
    /// <summary>The furthest any boulder's blocks reach from its centre, in columns.</summary>
    public const int MaxRadius = 2;

    /// <summary>Width of a shape grid: centre plus <see cref="MaxRadius"/> each side.</summary>
    private const int Width = 2 * MaxRadius + 1;

    /// <summary>
    /// Heights in blocks by offset from the centre, row by row from -<see cref="MaxRadius"/> in Z, for each
    /// size: a single block, a five-column rock two high, and a thirteen-column boulder three high.
    /// </summary>
    private static readonly int[][] Heights =
    {
        new[]
        {
            0, 0, 0, 0, 0,
            0, 0, 0, 0, 0,
            0, 0, 1, 0, 0,
            0, 0, 0, 0, 0,
            0, 0, 0, 0, 0
        },
        new[]
        {
            0, 0, 0, 0, 0,
            0, 0, 1, 0, 0,
            0, 1, 2, 1, 0,
            0, 0, 1, 0, 0,
            0, 0, 0, 0, 0
        },
        new[]
        {
            0, 0, 1, 0, 0,
            0, 1, 2, 1, 0,
            1, 2, 3, 2, 1,
            0, 1, 2, 1, 0,
            0, 0, 1, 0, 0
        }
    };

    /// <summary>Running share of boulders up to each size: half single blocks, a third rocks, the rest boulders.</summary>
    private static readonly float[] CumulativeShare = { 0.5f, 0.85f, 1f };

    /// <summary>The size a uniform roll in [0, 1) picks.</summary>
    public static int SizeFor(float roll)
    {
        for (int size = 0; size < CumulativeShare.Length - 1; size++)
        {
            if (roll < CumulativeShare[size]) return size;
        }
        return CumulativeShare.Length - 1;
    }

    /// <summary>
    /// How many blocks high a boulder of <paramref name="size"/> stands at a column <paramref name="dx"/>,
    /// <paramref name="dz"/> from its centre; 0 where it does not reach.
    /// </summary>
    public static int HeightAt(int size, int dx, int dz)
    {
        if (dx < -MaxRadius || dx > MaxRadius || dz < -MaxRadius || dz > MaxRadius) return 0;
        return Heights[size][(dz + MaxRadius) * Width + dx + MaxRadius];
    }
}
