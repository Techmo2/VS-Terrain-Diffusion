using System;
using System.Globalization;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The rainfall rivers are routed by: the game's rainfall byte, worked out from the coarse map alone, for mods
/// that size or place rivers by rainfall while those rivers are drawn into the model.
///
/// <para><b>Why the coarse map.</b> The climate map is read from terrain tiles
/// (<see cref="DiffusionClimateMapLayer"/>), and a tile waits for the rivers drawn into it: a river mod asking
/// the map where its rivers should run, while they are being drawn, would wait on itself. The coarse map is the
/// model's own climate before any terrain, so it stays the truth while needing nothing a drawing could wait on.
/// Only river routing reads it; the game's climate map, and everything else that reads climate, keeps the full
/// climate over the model's terrain.</para>
///
/// <para><b>How.</b> As a tile takes its climate (<see cref="Device.TileBuilder"/>), but with no ground:
/// the pipeline's coarse climate (<see cref="WorldPipeline.GetCoarseClimate"/>: the coarse map's temperature,
/// precipitation and seasonality interpolated between cells, story locations blended in), then the world's
/// climate settings and latitude bands (<see cref="DiffusionWorldSettings.WorldTemperature"/>,
/// <see cref="DiffusionWorldSettings.WorldPrecipitation"/>), then the climate map's own mapping onto the rainfall
/// byte (<see cref="RainfallScale"/>). Precipitation is the climate map's exactly; the byte differs from the
/// map's only where the mapping weighs precipitation by temperature (the moisture basis), as far as the
/// finished ground stands above or below its coarse cell's mean elevation.</para>
///
/// <para><b>Regions.</b> Computed in fixed regions of <see cref="RegionPixels"/> native pixels, each always over
/// the same window, so every answer is the same however the questions arrive; a column takes the value of the
/// native pixel it lies in. Thread safe, and never waits on the inference device or on a river drawing: it
/// reads only the coarse map, on the calling thread.</para>
/// </summary>
internal sealed class RoutingClimate
{
    /// <summary>Native pixels per region side: 128 pixels of 30 m, 3.8 km.</summary>
    private const int RegionPixels = 128;

    /// <summary>Regions kept, 16 KB each.</summary>
    private const int CachedRegions = 256;

    /// <summary>The climate pipeline, for the coarse map's climate over native pixels.</summary>
    private readonly WorldPipeline _pipeline;

    /// <summary>The world's grid and climate settings.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>The climate map's mapping of a column's climate onto its rainfall byte.</summary>
    private readonly RainfallScale _rainfall;

    /// <summary>Kept regions: each native pixel's rainfall byte, row-major, <see cref="RegionPixels"/> square.</summary>
    private readonly RegionCache<byte[]> _regions;

    /// <summary>The routing rainfall of one world.</summary>
    /// <param name="pipeline">The world's pipeline.</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="rainfall">The climate map's rainfall mapping.</param>
    public RoutingClimate(WorldPipeline pipeline, DiffusionWorldSettings settings, RainfallScale rainfall)
    {
        _pipeline = pipeline;
        _settings = settings;
        _rainfall = rainfall;
        _regions = new RegionCache<byte[]>(ComputeRegion, CachedRegions);
    }

    /// <summary>
    /// What the routing rainfall is, for a river input source's identity: the method, and the rainfall mapping
    /// the config sets, since rivers routed by rainfall move when either changes. The world's own climate settings
    /// are not in it: Terrain Diffusion keeps its stored terrain by those itself.
    /// </summary>
    /// <param name="rainfall">The climate map's rainfall mapping.</param>
    public static string IdentityFor(RainfallScale rainfall) => string.Create(CultureInfo.InvariantCulture,
        $"rainfall(coarse,region{RegionPixels},native,{rainfall.Identity})");

    /// <summary>The routing rainfall byte, 0 to 255, at a block column.</summary>
    /// <param name="blockX">World block X.</param>
    /// <param name="blockZ">World block Z.</param>
    public int RainfallAt(int blockX, int blockZ)
    {
        int scale = Math.Max(1, _settings.Scale);
        int row = FloorDiv(blockZ - _settings.OriginBlockZ, scale);
        int column = FloorDiv(blockX - _settings.OriginBlockX, scale);
        int regionRow = FloorDiv(row, RegionPixels), regionColumn = FloorDiv(column, RegionPixels);
        byte[] rainfall = _regions.Get(regionRow, regionColumn);
        return rainfall[(row - regionRow * RegionPixels) * RegionPixels + (column - regionColumn * RegionPixels)];
    }

    /// <summary>
    /// One region's rainfall: the pipeline's coarse climate for the region, then the world's settings and the
    /// climate map's rainfall mapping, per native pixel.
    /// </summary>
    private byte[] ComputeRegion(int regionRow, int regionColumn)
    {
        const int pixels = RegionPixels * RegionPixels;
        int scale = Math.Max(1, _settings.Scale);
        int i0 = regionRow * RegionPixels, j0 = regionColumn * RegionPixels;

        // From the coarse map alone, on the calling thread (TerrainDiffusionProvider.CoarseSlice).
        float[] climate = _pipeline.GetCoarseClimate(i0, j0, i0 + RegionPixels, j0 + RegionPixels);

        var rainfall = new byte[pixels];
        for (int r = 0; r < RegionPixels; r++)
        {
            int blockZ = PixelCentreBlock(_settings.OriginBlockZ, i0 + r, scale);
            for (int c = 0; c < RegionPixels; c++)
            {
                int index = r * RegionPixels + c;

                // As a tile takes its climate (TileBuilder), with the coarse map's temperature for the ground's.
                float temperature = _settings.WorldTemperature(climate[ClimatePlane.Temperature * pixels + index], blockZ);
                float precipitation = Math.Max(0f, _settings.WorldPrecipitation(climate[ClimatePlane.Precipitation * pixels + index], blockZ));
                var bioclim = new Bioclim(temperature, climate[ClimatePlane.TemperatureSeasonality * pixels + index],
                                          precipitation, Math.Max(0f, climate[ClimatePlane.PrecipitationCv * pixels + index]));
                rainfall[index] = (byte)Math.Clamp(_rainfall.ToRainfall(bioclim), 0, 255);
            }
        }
        return rainfall;
    }

    /// <summary>The block column at the centre of a native pixel along one axis.</summary>
    /// <param name="originBlock">The block the axis's pixel 0 starts at.</param>
    /// <param name="pixel">The pixel.</param>
    /// <param name="scale">Blocks per native pixel.</param>
    private static int PixelCentreBlock(int originBlock, int pixel, int scale) => originBlock + pixel * scale + scale / 2;
}
