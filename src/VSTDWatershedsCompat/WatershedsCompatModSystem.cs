using Vintagestory.API.Common;
using Vintagestory.API.Server;
using VSTDWatershedsCompat.Determinism;
using VSTDWatershedsCompat.Routing;
using VSTDWatershedsCompat.Scheduling;
using VSTDWatershedsCompat.Terrain;
using VSTDWatershedsCompat.WorldClimate;
using VSTerrainDiffusion.WorldGen;

namespace VSTDWatershedsCompat;

/// <summary>
/// Entry point of the companion mod that lets Algernon's Watersheds generate its rivers on VS Terrain Diffusion's
/// landscape. Installs its patches into Watersheds and registers the terrain takeover
/// (<see cref="WatershedsTakeover"/>) that the terrain mod hands each world's heights to.
/// </summary>
/// <remarks>
/// <para>The code is grouped by what it does:</para>
/// <list type="bullet">
/// <item><b>Terrain</b> - Watersheds builds its terrain from the model's heights (<see cref="WatershedsCompat"/>),
/// with the model's sea and coast, the valleys of the streams drawn into the model, and the model's dry
/// shallows.</item>
/// <item><b>Rivers</b> - Watersheds' streams drawn into a base model that reads rivers.</item>
/// <item><b>Routing</b> - what Watersheds' network reads while its streams are drawn into the model: only what the
/// routing owns or never waits on.</item>
/// <item><b>WorldClimate</b> - Watersheds' stream decorations, lake ice and terrain sampler answers follow the world's
/// climate.</item>
/// <item><b>Scheduling</b> - Watersheds' work keeps up with chunk generation without stalling it or giving
/// chunks up.</item>
/// <item><b>Determinism</b> - a world generates the same, whichever server process and whichever order its
/// workers ran in.</item>
/// </list>
/// <para>Everything is installed in <see cref="StartPre"/>, before Watersheds opens its databases and builds
/// anything in its own <c>StartServerSide</c>, and released once the chunk thread has stopped. The terrain mod's
/// <c>StartPre</c> runs after this one (<see cref="ExecuteOrder"/>), so the takeover is registered by the time it
/// decides how to treat Rivers.</para>
/// </remarks>
public sealed class WatershedsCompatModSystem : ModSystem
{
    /// <summary>This mod's ID, for its log lines and patch owners.</summary>
    public const string ModId = "vstdwatershedscompat";

    /// <summary>The mod ID of Algernon's Watersheds, which every patch here checks for before it patches.</summary>
    public const string WatershedsModId = "watersheds";

    /// <summary>The server, from <see cref="StartPre"/>.</summary>
    private ICoreServerAPI _api;

    /// <summary>The takeover registered with the terrain mod.</summary>
    private WatershedsTakeover _takeover;

    /// <summary>Before the terrain mod (0.5), whose <c>StartPre</c> reads the takeover.</summary>
    public override double ExecuteOrder() => 0.45;

    /// <summary>Server only: clients receive finished chunks.</summary>
    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    /// <summary>Installs the patches and registers the takeover.</summary>
    public override void StartPre(ICoreAPI api)
    {
        _api = (ICoreServerAPI)api;
        _takeover = new WatershedsTakeover();
        TerrainTakeovers.Register(_takeover);

        // Before Watersheds opens its databases, so every connection gets a cache of its own
        // (WatershedsContention); before it builds any stream map (WatershedsCoastFix); before its first work
        // item, so every chunk an item uses stays in memory (WatershedsChunkPins), the terrain it asks for is its
        // own share of the device (WatershedsTileCaller), what it reads does not depend
        // on when the game was paused (WatershedsPauseReads), and a chunk it gives up on stops the game instead
        // of becoming vanilla terrain (WatershedsGiveUpGuard).
        WatershedsContention.Install(api);
        WatershedsCoastFix.Install(api);
        WatershedsChunkPins.Install(api);
        WatershedsTileCaller.Install(api);
        WatershedsPauseReads.Install(api);
        WatershedsGiveUpGuard.Install(_api);
        WatershedsDryShallows.Install(api);

        // What it generates depends neither on which server process generated it (WatershedsStableHash) nor
        // on the order its workers ran in: flow (WatershedsLargeFlow), pathing (WatershedsPathScores,
        // WatershedsPathingReach), validation (WatershedsValidation) and how the streams over a column combine
        // (WatershedsStreamOrder).
        WatershedsStableHash.Install(api);
        WatershedsLargeFlow.Install(api);
        WatershedsPathScores.Install(api);
        WatershedsPathingReach.Install(api);
        WatershedsValidation.Install(api);
        WatershedsStreamOrder.Install(api);
    }

    /// <summary>
    /// Withdraws the takeover and, once the chunk thread has stopped (it may still be generating a column through
    /// Watersheds), removes every patch.
    /// </summary>
    public override void Dispose()
    {
        if (_takeover != null) TerrainTakeovers.Unregister(_takeover);
        _takeover = null;

        static void Release()
        {
            WatershedsCompat.Uninstall();
            WatershedsCoarseSea.Uninstall();
            WatershedsRoutingRainfall.Uninstall();
            WatershedsRoutingLandforms.Uninstall();
            WatershedsDecorationClimate.Uninstall();
            WatershedsTerrainClimate.Uninstall();
            WatershedsDryShallows.Uninstall();
            WatershedsContention.Uninstall();
            WatershedsCoastFix.Uninstall();
            WatershedsChunkPins.Uninstall();
            WatershedsTileCaller.Uninstall();
            WatershedsPauseReads.Uninstall();
            WatershedsGiveUpGuard.Uninstall();
            WatershedsStableHash.Uninstall();
            WatershedsLargeFlow.Uninstall();
            WatershedsPathScores.Uninstall();
            WatershedsPathingReach.Uninstall();
            WatershedsValidation.Uninstall();
            WatershedsStreamOrder.Uninstall();
        }

        if (_api == null) Release();
        else SaveDatabaseBackstop.ReleaseAfterChunkThread(_api, Release);
    }
}
