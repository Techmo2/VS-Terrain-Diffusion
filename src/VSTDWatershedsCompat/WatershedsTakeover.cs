using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using VSTDWatershedsCompat.Determinism;
using VSTDWatershedsCompat.Rivers;
using VSTDWatershedsCompat.Routing;
using VSTDWatershedsCompat.Scheduling;
using VSTDWatershedsCompat.Terrain;
using VSTDWatershedsCompat.WorldClimate;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;

namespace VSTDWatershedsCompat;

/// <summary>
/// Algernon's Watersheds taking over the terrain mod's world: it fills every chunk itself, from the model's
/// heights, and cuts its own rivers and Rivers' channels (see <see cref="ITerrainTakeover"/>).
/// </summary>
internal sealed class WatershedsTakeover : ITerrainTakeover
{
    /// <inheritdoc/>
    public string Name => "Algernon's Watersheds";

    /// <inheritdoc/>
    public bool IsActive(ICoreAPI api) => api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId);

    /// <summary>Watersheds takes Rivers in whenever both are loaded.</summary>
    public bool TakesInRivers => true;

    /// <summary>
    /// Registers Watersheds' streams as a river input source when they can be read, routed over the routing
    /// surface (see <see cref="WatershedsRiverSource"/>); otherwise withdraws the source and says why.
    /// </summary>
    public void RegisterRiverInputs(ICoreServerAPI api, Func<RoutingSurface> routing, DiffusionWorldSettings settings)
    {
        RiverInputs.Unregister(WatershedsRiverSource.SourceId);

        WatershedsStreams streams = WatershedsStreams.TryBind(api, out string failure);
        if (streams == null)
        {
            api.Logger.Warning(
                "[{0}] Algernon's Watersheds' streams cannot be drawn for the model: {1}. It routes them over the " +
                "modelled landscape instead, as it does for a base model that reads no rivers.",
                WatershedsCompatModSystem.ModId, failure);
            return;
        }

        // Without the mark, a stream read while the game pauses world generation comes back empty, so what
        // is drawn would depend on when the pause menu was open: never drawn is the same in every run.
        if (!streams.ReadsThroughPauses)
        {
            api.Logger.Warning(
                "[{0}] Algernon's Watersheds' streams cannot be drawn for the model: this version does not mark " +
                "chunk generation's threads the way this mod knows, so streams read while the game pauses world " +
                "generation would come back empty. It routes them over the modelled landscape instead.",
                WatershedsCompatModSystem.ModId);
            return;
        }
        RiverInputs.Register(new WatershedsRiverSource(streams, routing, WatershedsCompat.ConfigJson(), settings));
    }

    /// <summary>
    /// Hands Watersheds the model's heights (<see cref="WatershedsCompat"/>), the world's climate for its stream
    /// decorations, lake ice and terrain sampler answers (<see cref="WatershedsDecorationClimate"/>,
    /// <see cref="WatershedsTerrainClimate"/>) and the model's sea (<see cref="WatershedsCoarseSea"/>). With its
    /// streams drawn into the model, its network is routed over the provider's routing surface, reading only what the
    /// routing owns (<see cref="WatershedsRoutingRainfall"/>, <see cref="WatershedsRoutingLandforms"/>), and the
    /// ground is brought down to the drawn beds (<see cref="WatershedsBedValleys"/>); otherwise it is routed over the
    /// model's terrain.
    /// </summary>
    public void TakeOver(ICoreServerAPI api, TerrainDiffusionProvider provider, RiverInputSet riverInputs,
        DiffusionWorldSettings settings)
    {
        WatershedsRiverSource drawnStreams = riverInputs?.Sources.OfType<WatershedsRiverSource>().FirstOrDefault();
        RoutingSurface routing = drawnStreams == null ? null : provider.RoutingSurface;
        WatershedsBedValleys valleys = drawnStreams == null ? null : new WatershedsBedValleys(drawnStreams.BedsInChunk);
        if (!WatershedsCompat.TryInstall(api, provider, routing, valleys, out string failure))
        {
            throw DiffusionFailure.Fatal(api.Logger,
                "Algernon's Watersheds also generates terrain, and " + failure +
                ". Remove or update one of the two mods, or update " + WatershedsCompatModSystem.ModId + ".");
        }

        // Its stream decorations follow the world's climate, which the model fills (WatershedsDecorationClimate).
        if (!WatershedsDecorationClimate.TryInstall(out string decorationFailure))
        {
            api.Logger.Warning(
                "[{0}] Algernon's Watersheds decorates its streams by vanilla's climate noise rather than this world's " +
                "climate: {1}. Update {0}.", WatershedsCompatModSystem.ModId, decorationFailure);
        }

        // So do its lake ice and its answers to the terrain sampler (WatershedsTerrainClimate). With the model's climate
        // off, the world's climate map is vanilla's, which Watersheds reads already.
        if (settings.ClimateMode == DiffusionClimateMode.Off)
        {
            WatershedsTerrainClimate.Uninstall();
        }
        else if (!WatershedsTerrainClimate.TryInstall(api, provider, settings, out string terrainFailure))
        {
            api.Logger.Warning(
                "[{0}] Algernon's Watersheds freezes its water, and answers the terrain sampler's climate, by vanilla's " +
                "climate noise rather than this world's climate: {1}. Update {0}.", WatershedsCompatModSystem.ModId,
                terrainFailure);
        }

        api.Logger.Notification(
            "[{0}] Algernon's Watersheds is generating this world's terrain, so the model is " +
            "supplying its heights instead of filling chunks itself. " +
            (routing == null
                ? "Its rivers and streams are routed over the modelled landscape."
                : "Its streams are routed over the roughened coarse map and drawn into the model, which " +
                  "makes their valleys."), WatershedsCompatModSystem.ModId);

        // Drawn streams drain to the model's sea whatever the pin: their routing must not read Watersheds' own
        // ocean layer, a vanilla map layer other threads lock (WatershedsCoarseSea).
        bool sea = (settings.ModelSea || routing != null)
                   && WatershedsCoarseSea.Install(api, new CoarseSeaOceanLayer(WorldgenSeed.Of(api), provider.CoarseSea, settings));
        if (!sea) WatershedsCoarseSea.Uninstall();

        if (routing == null)
        {
            WatershedsRoutingRainfall.Uninstall();
            WatershedsRoutingLandforms.Uninstall();
            return;
        }

        // Drawn streams are a river input: the terrain waits for them, so routing them may read only what is owned by
        // the routing itself or never waits (the river input contract, docs/river-inputs.md): the model's sea, the
        // coarse map's rainfall, a private landform map.
        if (!sea || !WatershedsRoutingRainfall.TryInstall(provider.RoutingClimate, out failure)
                 || !WatershedsRoutingLandforms.TryInstall(api, out failure))
        {
            throw DiffusionFailure.Fatal(api.Logger,
                "Algernon's Watersheds' streams are drawn into the model, but routing them would read what other " +
                "threads lock while they wait for terrain: " + (sea ? failure : "its sea could not be replaced") +
                ". Update " + WatershedsCompatModSystem.ModId + ".");
        }
    }

    /// <inheritdoc/>
    public IEnumerable<string> Describe()
    {
        yield return $"Watersheds chunk pins: {WatershedsChunkPins.Describe() ?? "off"}";
        yield return $"Watersheds device share: {WatershedsTileCaller.Describe() ?? "counted with other mods"}";
        yield return $"Watersheds pause reads: {WatershedsPauseReads.Describe() ?? "off"}";
        yield return $"Watersheds validation: {WatershedsValidation.Describe() ?? "off"}";
        yield return $"Watersheds stream decoration climate: {WatershedsDecorationClimate.Describe() ?? "vanilla's climate noise"}";
        yield return $"Watersheds terrain and sampler climate: {WatershedsTerrainClimate.Describe() ?? "Watersheds' own"}";
        yield return $"Watersheds routing rainfall: {WatershedsRoutingRainfall.Describe() ?? "Watersheds' own"}";
        yield return $"Watersheds routing landforms: {WatershedsRoutingLandforms.Describe() ?? "Watersheds' own"}";
    }
}
