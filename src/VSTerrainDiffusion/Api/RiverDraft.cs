using System;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The model's draft of the terrain, read ahead over one route region and its margin: the ground a routed river
/// input source routes its rivers on (<see cref="IRoutedRiverSource.Route"/>).
///
/// <para><b>What it is.</b> The base model's first latent step, made before any river is drawn: the terrain's
/// large-scale shape - its ridges, valleys, basins and coast - at the model's latent resolution
/// (<see cref="BlocksPerPixel"/> blocks, 240 m), interpolated between pixel centres. The finished terrain keeps
/// this shape, sharpened by the second step and the decoder, with valleys made along the rivers drawn; rivers
/// that follow the draft's valleys therefore lie where the model would put valleys anyway.</para>
///
/// <para><b>Where it may be read.</b> Anywhere. Within <see cref="MinBlockX"/>..<see cref="MaxBlockX"/> and
/// <see cref="MinBlockZ"/>..<see cref="MaxBlockZ"/> (<see cref="Contains"/>: the region being routed and the
/// <see cref="RouteLayout.DraftMarginBlocks"/> around it), it was read ahead, and a read takes no lock. Beyond, it is
/// read from the world's draft (<see cref="DraftMap"/>), whose blocks not kept are computed on the device as they are
/// first read: a source whose rivers reach far (a basin draining to a distant coast) follows them as far as they go.
/// The values are the same either way, bit for bit, so a route never depends on how much was read ahead.</para>
///
/// <para>Immutable and thread safe: a source may read it from threads of its own.</para>
/// </summary>
public sealed class RiverDraft
{
    /// <summary>Elevation per latent pixel, metres, row-major over the stored pixels.</summary>
    private readonly float[] _elevation;

    /// <summary>The first stored latent row and column.</summary>
    private readonly int _row0, _column0;

    /// <summary>Stored latent pixels along Z and X.</summary>
    private readonly int _rows, _columns;

    /// <summary>The world's grid and height mapping.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>Native pixels per latent pixel.</summary>
    private readonly int _latentCompression;

    /// <summary>Reads a block of the world's draft, for reads beyond the stored pixels.</summary>
    private readonly Func<int, int, float[]> _blockAt;

    /// <summary>A view over stored latent pixels, read ahead within a box of blocks, and the world's draft beyond.</summary>
    /// <param name="elevation">Elevation per latent pixel, metres, row-major.</param>
    /// <param name="row0">The first stored latent row.</param>
    /// <param name="column0">The first stored latent column.</param>
    /// <param name="rows">Stored rows.</param>
    /// <param name="columns">Stored columns.</param>
    /// <param name="settings">The world's grid and height mapping.</param>
    /// <param name="latentCompression">Native pixels per latent pixel.</param>
    /// <param name="minBlockX">The readable box's least X.</param>
    /// <param name="minBlockZ">Its least Z.</param>
    /// <param name="maxBlockX">X past its last column.</param>
    /// <param name="maxBlockZ">Z past its last row.</param>
    /// <param name="blockAt">
    /// Reads a block of the world's draft by its row and column (<see cref="DraftGrid"/>), for reads beyond the stored
    /// pixels; may run the model.
    /// </param>
    internal RiverDraft(float[] elevation, int row0, int column0, int rows, int columns, DiffusionWorldSettings settings,
                        int latentCompression, int minBlockX, int minBlockZ, int maxBlockX, int maxBlockZ,
                        Func<int, int, float[]> blockAt)
    {
        _blockAt = blockAt ?? throw new ArgumentNullException(nameof(blockAt));
        _elevation = elevation;
        _row0 = row0;
        _column0 = column0;
        _rows = rows;
        _columns = columns;
        _settings = settings;
        _latentCompression = latentCompression;
        MinBlockX = minBlockX;
        MinBlockZ = minBlockZ;
        MaxBlockX = maxBlockX;
        MaxBlockZ = maxBlockZ;
    }

    /// <summary>The least block X read ahead.</summary>
    public int MinBlockX { get; }

    /// <summary>The least block Z read ahead.</summary>
    public int MinBlockZ { get; }

    /// <summary>Block X past the last read ahead.</summary>
    public int MaxBlockX { get; }

    /// <summary>Block Z past the last read ahead.</summary>
    public int MaxBlockZ { get; }

    /// <summary>Blocks along one of the draft's pixels: its resolution.</summary>
    public int BlocksPerPixel => _latentCompression * _settings.Scale;

    /// <summary>Whether a column was read ahead: reading it takes no lock and never runs the model.</summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    public bool Contains(int blockX, int blockZ) =>
        blockX >= MinBlockX && blockX < MaxBlockX && blockZ >= MinBlockZ && blockZ < MaxBlockZ;

    /// <summary>
    /// The draft's elevation at a column, metres above sea level (negative offshore): bilinear between the
    /// centres of the four draft pixels around the column's centre (<see cref="DraftGrid"/>), the same as
    /// <see cref="DraftMap.ElevationAt"/> gives anywhere in the world. Beyond the box read ahead it may wait for the
    /// model (see the class remarks).
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    public float ElevationAt(int blockX, int blockZ)
    {
        (int row, int column, float fu, float fv) = DraftGrid.Locate(_settings, _latentCompression, blockX, blockZ);
        int r = row - _row0, c = column - _column0;
        if (r >= 0 && c >= 0 && r + 1 < _rows && c + 1 < _columns)
        {
            int at = r * _columns + c;
            return DraftGrid.Blend(_elevation[at], _elevation[at + 1], _elevation[at + _columns],
                                   _elevation[at + _columns + 1], fu, fv);
        }

        return DraftGrid.Blend(DraftGrid.Pixel(_blockAt, row, column), DraftGrid.Pixel(_blockAt, row, column + 1),
                               DraftGrid.Pixel(_blockAt, row + 1, column), DraftGrid.Pixel(_blockAt, row + 1, column + 1),
                               fu, fv);
    }

    /// <summary>
    /// The draft's height at a column as a block Y: the top solid block the column would have if the terrain
    /// were the draft, in the world's own mapping of metres to blocks.
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    public int BlockYAt(int blockX, int blockZ) => _settings.ElevationToBlockY(ElevationAt(blockX, blockZ));

    /// <summary><see cref="BlockYAt"/> before it is cut to a whole block.</summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    public double ExactBlockYAt(int blockX, int blockZ) => _settings.ElevationToBlockYExact(ElevationAt(blockX, blockZ));

    /// <summary>
    /// The latent pixels a box read ahead needs stored: every pixel whose centre is next to one of the box's
    /// column centres, so <see cref="ElevationAt"/> finds its four there.
    /// </summary>
    /// <param name="settings">The world's grid.</param>
    /// <param name="latentCompression">Native pixels per latent pixel.</param>
    /// <param name="minBlockX">The box's least X.</param>
    /// <param name="minBlockZ">Its least Z.</param>
    /// <param name="maxBlockX">X past it.</param>
    /// <param name="maxBlockZ">Z past it.</param>
    /// <returns>First row, first column, row after the last, column after the last.</returns>
    internal static (int Row0, int Column0, int Row1, int Column1) PixelsFor(
        DiffusionWorldSettings settings, int latentCompression, int minBlockX, int minBlockZ, int maxBlockX, int maxBlockZ)
    {
        double pixelsPerBlock = 1.0 / (settings.Scale * (double)latentCompression);
        int Low(int block, int origin) => (int)Math.Floor((block + 0.5 - origin) * pixelsPerBlock - 0.5);
        int High(int block, int origin) => (int)Math.Floor((block - 0.5 - origin) * pixelsPerBlock - 0.5) + 2;
        return (Low(minBlockZ, settings.OriginBlockZ), Low(minBlockX, settings.OriginBlockX),
                High(maxBlockZ, settings.OriginBlockZ), High(maxBlockX, settings.OriginBlockX));
    }
}
