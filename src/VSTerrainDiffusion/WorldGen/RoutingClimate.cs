using System;
using System.Globalization;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The rainfall the game's climate map would give a column if the terrain were the routing surface
/// (<see cref="RoutingSurface"/>), for mods that route rivers by rainfall before there is terrain to read
/// it from.
///
/// <para><b>Why not the climate map.</b> The climate map is read from terrain tiles
/// (<see cref="DiffusionClimateMapLayer"/>), and a tile waits for the rivers drawn into it: a river mod
/// asking the map where its rivers should run, while they are being drawn, would wait on itself. The
/// rainfall here is worked out the way a tile's is, but over the routing surface instead of the model's
/// ground: the pipeline's climate for the native pixels (<see cref="WorldPipeline.GetClimate(int, int, int, int, float[])"/>:
/// the coarse map's precipitation and seasonality interpolated, its temperature brought to the given
/// ground with the local lapse rate, story locations blended in), then the world's climate settings and
/// latitude bands (<see cref="DiffusionWorldSettings.WorldTemperature"/>,
/// <see cref="DiffusionWorldSettings.WorldPrecipitation"/>), then the climate map's own mapping onto the
/// rainfall byte (<see cref="RainfallScale"/>). It differs from the climate map only as far as the
/// finished ground stands above or below the routing surface, through the temperature that weighs the
/// moisture.</para>
///
/// <para><b>Regions.</b> Computed in fixed regions of <see cref="RegionPixels"/> native pixels, each always
/// over the same window, so every answer is the same however the questions arrive; a column takes the
/// value of the native pixel it lies in. Thread safe, and never waits on the inference scheduler or on a
/// river drawing: it reads only the coarse map and the routing surface.</para>
/// </summary>
internal sealed class RoutingClimate
{
    /// <summary>Native pixels per region side: 128 pixels of 30 m, 3.8 km.</summary>
    private const int RegionPixels = 128;

    /// <summary>Regions kept, 16 KB each.</summary>
    private const int CachedRegions = 256;

    /// <summary>The climate pipeline, for the coarse map's climate over native pixels.</summary>
    private readonly WorldPipeline _pipeline;

    /// <summary>The ground the climate is worked out for.</summary>
    private readonly RoutingSurface _surface;

    /// <summary>The world's grid and climate settings.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>The climate map's mapping of a column's climate onto its rainfall byte.</summary>
    private readonly RainfallScale _rainfall;

    /// <summary>Kept regions: each native pixel's rainfall byte, row-major, <see cref="RegionPixels"/> square.</summary>
    private readonly RegionCache<byte[]> _regions;

    /// <summary>The routing rainfall of one world.</summary>
    /// <param name="pipeline">The world's pipeline.</param>
    /// <param name="surface">The world's routing surface.</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="rainfall">The climate map's rainfall mapping.</param>
    public RoutingClimate(WorldPipeline pipeline, RoutingSurface surface, DiffusionWorldSettings settings,
                          RainfallScale rainfall)
    {
        _pipeline = pipeline;
        _surface = surface;
        _settings = settings;
        _rainfall = rainfall;
        _regions = new RegionCache<byte[]>(ComputeRegion, CachedRegions);
    }

    /// <summary>
    /// What the routing rainfall is, for a river input source's identity: the method, and the rainfall
    /// mapping the config sets, since rivers routed by rainfall move when either changes. The world's own
    /// climate settings are not in it: Terrain Diffusion keeps its stored terrain by those itself.
    /// </summary>
    /// <param name="rainfall">The climate map's rainfall mapping.</param>
    public static string IdentityFor(RainfallScale rainfall) => string.Create(CultureInfo.InvariantCulture,
        $"rainfall(region{RegionPixels},native,{rainfall.Identity})");

    /// <summary>The climate map's rainfall byte, 0 to 255, at a block column.</summary>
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
    /// One region's rainfall: the routing surface at the centre of each native pixel, the pipeline's climate
    /// for that ground, the world's settings, and the climate map's rainfall mapping, per pixel.
    /// </summary>
    private byte[] ComputeRegion(int regionRow, int regionColumn)
    {
        const int pixels = RegionPixels * RegionPixels;
        int scale = Math.Max(1, _settings.Scale);
        int i0 = regionRow * RegionPixels, j0 = regionColumn * RegionPixels;

        var elevation = new float[pixels];
        for (int r = 0; r < RegionPixels; r++)
        {
            int blockZ = PixelCentreBlock(_settings.OriginBlockZ, i0 + r, scale);
            for (int c = 0; c < RegionPixels; c++)
                elevation[r * RegionPixels + c] = _surface.ElevationAt(PixelCentreBlock(_settings.OriginBlockX, j0 + c, scale), blockZ);
        }

        // A coarse read that fails is reported, not retried, by whoever asked: no preemption part way.
        float[] climate;
        using (InferencePreemption.Suspend())
            climate = _pipeline.GetClimate(i0, j0, i0 + RegionPixels, j0 + RegionPixels, elevation);

        var rainfall = new byte[pixels];
        for (int r = 0; r < RegionPixels; r++)
        {
            int blockZ = PixelCentreBlock(_settings.OriginBlockZ, i0 + r, scale);
            for (int c = 0; c < RegionPixels; c++)
            {
                int index = r * RegionPixels + c;

                // As a tile takes its climate (TerrainDiffusionProvider.Generation), with the routing surface for the ground.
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
