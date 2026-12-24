using System;
using Vintagestory.ServerMods;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The coarse model's sea (<see cref="CoarseSea"/>) as an ocean-map layer: what Watersheds is given to drain
/// its streams to (<c>WatershedsCoarseSea</c> in VSTDWatershedsCompat), so they end where the model's coast runs rather than
/// where the world's ocean map has it.
/// </summary>
/// <remarks>
/// <para><b>Values</b> are on the ocean map's scale: 0 on land, at least 1 at sea, rising to 255 at
/// <see cref="OpaqueDepthRoot"/> below sea level. Watersheds counts a stream's mouth as draining to the sea
/// when any pixel near it is above 0, and leaves a chunk to the open sea when its corners all read 254 or
/// more. So a mouth drains as soon as it reaches this coast, and the open sea starts a little offshore, as
/// the ocean map's own blurred edge has it.</para>
///
/// <para><b>Positions.</b> Pixel p's value stands at block p * <see cref="TerraGenConfig.oceanMapScale"/>:
/// Watersheds and the game blend between pixels as corners.</para>
///
/// <para>Thread safe and never waits on the inference device, as <see cref="CoarseSea"/>.</para>
/// </remarks>
public sealed class CoarseSeaOceanLayer : MapLayerBase
{
    /// <summary>Depth at which a pixel is open sea (255), in the coarse map's signed-square-root metres: 1 m.</summary>
    private const float OpaqueDepthRoot = 1f;

    /// <summary>The sea read.</summary>
    private readonly CoarseSea _sea;

    /// <summary>The model's origin, in blocks.</summary>
    private readonly int _originBlockX, _originBlockZ;

    /// <summary>Blocks along a native pixel's side.</summary>
    private readonly int _blocksPerPixel;

    /// <summary>The coarse sea as an ocean map.</summary>
    /// <param name="seed">The layer's seed (unused: the layer has no noise of its own).</param>
    /// <param name="sea">The coarse model's sea.</param>
    /// <param name="settings">The world's settings, for where the model's pixels fall.</param>
    public CoarseSeaOceanLayer(long seed, CoarseSea sea, DiffusionWorldSettings settings) : base(seed)
    {
        _sea = sea ?? throw new ArgumentNullException(nameof(sea));
        _originBlockX = settings.OriginBlockX;
        _originBlockZ = settings.OriginBlockZ;
        _blocksPerPixel = Math.Max(1, settings.Scale);
    }

    /// <inheritdoc/>
    public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        var values = new int[sizeX * sizeZ];
        if (values.Length == 0) return values;

        double step = (double)TerraGenConfig.oceanMapScale / _blocksPerPixel / _sea.CellPixels;
        float[] roots = _sea.ElevationRoots(Coordinate(zCoord, _originBlockZ), Coordinate(xCoord, _originBlockX),
                                            step, sizeZ, sizeX);
        for (int k = 0; k < values.Length; k++)
        {
            float depth = -roots[k];
            values[k] = depth > 0f ? Math.Clamp((int)MathF.Ceiling(255f * depth / OpaqueDepthRoot), 1, 255) : 0;
        }
        return values;
    }

    /// <summary>The coarse coordinate of an ocean-map pixel's corner block, along one axis.</summary>
    private double Coordinate(int pixel, int originBlock) =>
        ((double)pixel * TerraGenConfig.oceanMapScale - originBlock) / _blocksPerPixel / _sea.CellPixels - 0.5;
}
