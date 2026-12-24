using System;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Decides, as a world's generator is built, which river input sources its model reads: this mod's own
/// for Rivers, the ones a mod that generates the terrain itself draws (<see cref="ITerrainTakeover"/>:
/// Algernon's Watersheds, through its companion), and whatever other mods have registered
/// (<see cref="RiverInputs"/>). Then fixes that set for the world.
///
/// <para><b>Rivers</b> is drawn when its network can be read (<see cref="RiversCompat.CanSampleNetwork"/>)
/// and something cuts its channels into the world: this mod (<see cref="RiversCompat.Installed"/>), or
/// a mod that generates the terrain and takes Rivers in (Watersheds). Either way the channel is cut at sea level,
/// where Rivers keeps its water, wherever the ground stands. So the model has to make the valley that
/// brings the ground down to it, or the channel is a sheer-walled trench as deep as the ground is high.
/// Watersheds hands Rivers the same ocean map the model is conditioned on, so the rivers reach the
/// model's coast either way.</para>
///
/// <para>Only for a base model that reads rivers.</para>
/// </summary>
internal static class RiverInputSetup
{
    /// <summary>
    /// Registers this mod's sources for the river mods present (and withdraws them for those that are
    /// not, or cannot be read), then fixes the world's set.
    /// </summary>
    /// <param name="api">The server.</param>
    /// <param name="routing">The routing surface, asked for only once drawing begins.</param>
    /// <param name="settings">The world's settings.</param>
    /// <returns>The world's sources, or null when its model reads none.</returns>
    public static RiverInputSet ForWorld(ICoreServerAPI api, Func<RoutingSurface> routing, DiffusionWorldSettings settings)
    {
        if (!InferenceSettings.Current.BaseSpec.CarvesRivers)
        {
            RiverInputs.EndWorld();
            return null;
        }

        RegisterRivers(api);
        TerrainTakeovers.For(api)?.RegisterRiverInputs(api, routing, settings);

        RiverInputSet sources = RiverInputs.ForWorld(api.Logger);
        api.Logger.Notification(sources.IsEmpty
            ? "[{0}] The base model reads rivers, but no mod draws any for it (river inputs): it makes the terrain it would without them."
            : "[{0}] The base model makes valleys for the rivers these mods draw: {1}.",
            DiffusionPaths.ModId, string.Join(", ", sources.Ids));
        return sources;
    }

    /// <summary>
    /// Registers the Rivers source when Rivers' channels are cut into this world and its network can be read.
    /// </summary>
    private static void RegisterRivers(ICoreServerAPI api)
    {
        if (RiversChannelsAreCut(api) && RiversCompat.CanSampleNetwork)
        {
            RiverInputs.Register(new RiversRiverSource(api));
            if (TerrainTakeovers.For(api) is { TakesInRivers: true } takeover)
            {
                api.Logger.Notification(
                    "[{0}] Rivers runs inside {1} here: it cuts Rivers' channels at sea level, " +
                    "and they are drawn for the model so the ground comes down to meet them.",
                    DiffusionPaths.ModId, takeover.Name);
            }

            return;
        }

        RiverInputs.Unregister(RiversRiverSource.SourceId);
        if (RiversChannelsAreCut(api))
        {
            api.Logger.Warning(
                "[{0}] This Rivers version does not expose its river network, so its rivers are not drawn for the " +
                "model, and their channels are cut through whatever ground it makes.",
                DiffusionPaths.ModId);
        }
    }

    /// <summary>
    /// Whether something cuts Rivers' channels into this world: this mod, when it generates Rivers' rivers
    /// (<see cref="RiversCompat.Installed"/>), or a mod that generates the terrain and takes Rivers in
    /// (Watersheds, whenever both are loaded). Drawing a network nothing cuts would make valleys with no
    /// river in them.
    /// </summary>
    private static bool RiversChannelsAreCut(ICoreServerAPI api) =>
        RiversCompat.Installed || (RiversCompat.IsPresent(api) && TerrainTakeovers.For(api)?.TakesInRivers == true);
}
