using System;
using System.Collections.Generic;

namespace TerrainDiffusion.Water.Grid;

/// <summary>
/// Index tables shared by every tile of one size: the tile's perimeter, the cells beside each neighbour, and the
/// chunk layout. Built once per <see cref="RiverGraph"/>.
/// </summary>
/// <remarks>
/// A tile's cells are indexed row-major, <c>row · Size + column</c>. Neighbour slots follow the D8 code order
/// (see <see cref="D8"/>): slot 0 is the tile up and to the left (row − 1, column − 1), slot 7 down and to the
/// right.
/// </remarks>
internal sealed class TileGeometry
{
    /// <summary>Per neighbour slot (D8 order), the cells of the tile beside that neighbour.</summary>
    private readonly int[][] edgeCellsBySlot;

    /// <summary>Builds the tables for tiles of <paramref name="size"/> cells split into
    /// <paramref name="chunksPerSide"/> chunks per side.</summary>
    /// <param name="size">Tile side in cells.</param>
    /// <param name="chunksPerSide">Chunks per tile side; must divide <paramref name="size"/>.</param>
    public TileGeometry(int size, int chunksPerSide)
    {
        Size = size;
        CellCount = size * size;
        ChunksPerSide = chunksPerSide;
        ChunkSize = size / chunksPerSide;
        Perimeter = BuildPerimeter(size);
        edgeCellsBySlot = new int[D8.NeighbourCount][];
        for (int slot = 0; slot < D8.NeighbourCount; slot++)
        {
            edgeCellsBySlot[slot] = BuildEdgeCells(size, D8.RowStep[slot], D8.ColumnStep[slot]);
        }
        PortOfCell = new int[CellCount];
        Array.Fill(PortOfCell, -1);
        for (int port = 0; port < Perimeter.Length; port++)
        {
            PortOfCell[Perimeter[port]] = port;
        }
        (PortLinkStart, PortLinkSlot, PortLinkPort, PortLinkCode) = BuildPortLinks();
    }

    /// <summary>Tile side in cells.</summary>
    public int Size { get; }

    /// <summary>Cells per tile (<c>Size²</c>).</summary>
    public int CellCount { get; }

    /// <summary>Chunks per tile side.</summary>
    public int ChunksPerSide { get; }

    /// <summary>Chunk side in cells.</summary>
    public int ChunkSize { get; }

    /// <summary>The cells on the tile's border, in row-major order.</summary>
    public int[] Perimeter { get; }

    /// <summary>The cells of this tile that touch the neighbour in <paramref name="slot"/>, row-major: a whole
    /// row or column for an edge neighbour, one corner cell for a diagonal one.</summary>
    /// <param name="slot">Neighbour slot 0-7 (D8 order).</param>
    /// <returns>Cell indices within the tile.</returns>
    public ReadOnlySpan<int> EdgeCellsFacing(int slot) => edgeCellsBySlot[slot];

    /// <summary>Ports per tile: one per cell of <see cref="Perimeter"/>, numbered in its order.</summary>
    public int PortCount => Perimeter.Length;

    /// <summary>Per cell, its port number (its index in <see cref="Perimeter"/>), or −1 for an inner cell.</summary>
    public int[] PortOfCell { get; }

    /// <summary>Per port, where its links start in <see cref="PortLinkSlot"/> and <see cref="PortLinkPort"/>
    /// (<c>PortCount + 1</c> offsets): a port on an edge has 3 links, a corner port 5.</summary>
    public int[] PortLinkStart { get; }

    /// <summary>Per link, the neighbour slot (D8 order) of the tile holding the cell across the seam.</summary>
    public int[] PortLinkSlot { get; }

    /// <summary>Per link, the port of that cell in its own tile (a cell beside a tile is on that tile's
    /// perimeter).</summary>
    public int[] PortLinkPort { get; }

    /// <summary>Per link, the direction code of the step from this tile's cell to the cell across the seam; the
    /// step back is <c>7 − code</c> (<see cref="D8.Opposite"/>).</summary>
    public int[] PortLinkCode { get; }

    /// <summary>The neighbour slot (D8 code) of the tile <paramref name="rowStep"/>, <paramref name="columnStep"/>
    /// away (each −1, 0 or 1, not both 0).</summary>
    /// <param name="rowStep">Row offset.</param>
    /// <param name="columnStep">Column offset.</param>
    /// <returns>The slot 0-7.</returns>
    public static int SlotOf(int rowStep, int columnStep)
    {
        int k = (rowStep + 1) * 3 + columnStep + 1;
        return k < 4 ? k : k - 1;
    }

    /// <summary>The cross-seam links of every port: each out-of-tile neighbour cell of a perimeter cell, as the
    /// slot of its tile and its port there (CSR layout).</summary>
    private (int[] Start, int[] Slot, int[] Port, int[] Code) BuildPortLinks()
    {
        int size = Size;
        var start = new int[Perimeter.Length + 1];
        var slots = new List<int>(3 * Perimeter.Length + 8);
        var ports = new List<int>(3 * Perimeter.Length + 8);
        var codes = new List<int>(3 * Perimeter.Length + 8);
        for (int port = 0; port < Perimeter.Length; port++)
        {
            start[port] = slots.Count;
            int row = Perimeter[port] / size, column = Perimeter[port] % size;
            for (int d = 0; d < D8.NeighbourCount; d++)
            {
                int r = row + D8.RowStep[d], c = column + D8.ColumnStep[d];
                int tileRow = r < 0 ? -1 : r >= size ? 1 : 0, tileColumn = c < 0 ? -1 : c >= size ? 1 : 0;
                if (tileRow == 0 && tileColumn == 0)
                {
                    continue;
                }
                int cell = (r - tileRow * size) * size + c - tileColumn * size;
                slots.Add(SlotOf(tileRow, tileColumn));
                ports.Add(PortOfCell[cell]);
                codes.Add(d);
            }
        }
        start[Perimeter.Length] = slots.Count;
        return (start, slots.ToArray(), ports.ToArray(), codes.ToArray());
    }

    /// <summary>The border cells of a tile, row-major.</summary>
    private static int[] BuildPerimeter(int size)
    {
        var cells = new List<int>(4 * size);
        for (int row = 0; row < size; row++)
        {
            for (int column = 0; column < size; column++)
            {
                if (row == 0 || column == 0 || row == size - 1 || column == size - 1)
                {
                    cells.Add(row * size + column);
                }
            }
        }
        return cells.ToArray();
    }

    /// <summary>The cells of a tile beside the neighbour one (<paramref name="rowStep"/>, <paramref name="columnStep"/>) away.</summary>
    private static int[] BuildEdgeCells(int size, int rowStep, int columnStep)
    {
        (int rowStart, int rowEnd) = rowStep switch { -1 => (0, 1), 1 => (size - 1, size), _ => (0, size) };
        (int columnStart, int columnEnd) = columnStep switch { -1 => (0, 1), 1 => (size - 1, size), _ => (0, size) };
        var cells = new List<int>(size);
        for (int row = rowStart; row < rowEnd; row++)
        {
            for (int column = columnStart; column < columnEnd; column++)
            {
                cells.Add(row * size + column);
            }
        }
        return cells.ToArray();
    }
}
