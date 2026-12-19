using System;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Decides, as a world's generator is built, which river input sources its model reads: this mod's own
/// for the river mods that are running (Rivers, Algernon's Watersheds), and whatever other mods have
/// registered (<see cref="RiverInputs"/>). Then fixes that set for the world.
///
/// <para><b>Rivers</b> is drawn when its network can be read (<see cref="RiversCompat.CanSampleNetwork"/>)
/// and something cuts its channels into the world: this mod (<see cref="RiversCompat.Installed"/>), or
/// Watersheds, which takes Rivers in when both are installed. Either way the channel is cut at sea level,
/// where Rivers keeps its water, wherever the ground stands. So the model has to make the valley that
/// brings the ground down to it, or the channel is a sheer-walled trench as deep as the ground is high.
/// Watersheds hands Rivers the same ocean map the model is conditioned on, so the rivers reach the
/// model's coast either way.</para>
///
/// <para><b>Watersheds</b> is drawn when its streams can be read (<see cref="WatershedsStreams"/>). Its
/// network is then routed over the routing surface rather than the model's terrain; see
/// <see cref="WatershedsRiverSource"/>.</para>
///
/// <para>Only for a base model that reads rivers, and only while this mod's own routing is off
/// (<see cref="OwnRivers"/>): with its own routing on, the model reads that instead.</para>
/// </summary>
internal static class RiverInputSetup
{
    /// <summary>
    /// Registers this mod's sources for the river mods present (and withdraws them for those that are
    /// not, or cannot be read), then fixes the world's set.
    /// </summary>
    /// <param name="api">The server.</param>
    /// <param name="routing">The routing surface, asked for only once drawing begins.</param>
    /// <returns>The world's sources, or null when its model reads none.</returns>
    public static RiverInputSet ForWorld(ICoreServerAPI api, Func<RoutingSurface> routing)
    {
        if (OwnRivers.Enabled || !InferenceSettings.Current.BaseSpec.CarvesRivers)
        {
            RiverInputs.EndWorld();
            return null;
        }

        RegisterRivers(api);
        RegisterWatersheds(api, routing);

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
            if (WatershedsCompat.IsPresent(api))
            {
                api.Logger.Notification(
                    "[{0}] Rivers runs inside Algernon's Watersheds here: Watersheds cuts its channels at sea level, " +
                    "and they are drawn for the model so the ground comes down to meet them.",
                    DiffusionPaths.ModId);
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
    /// (<see cref="RiversCompat.Installed"/>), or Watersheds, which takes Rivers in whenever both are loaded.
    /// Drawing a network nothing cuts would make valleys with no river in them.
    /// </summary>
    private static bool RiversChannelsAreCut(ICoreServerAPI api) =>
        RiversCompat.Installed || (RiversCompat.IsPresent(api) && WatershedsCompat.IsPresent(api));

    /// <summary>Registers the Watersheds source when Watersheds generates this world and its streams can be read.</summary>
    private static void RegisterWatersheds(ICoreServerAPI api, Func<RoutingSurface> routing)
    {
        RiverInputs.Unregister(WatershedsRiverSource.SourceId);
        if (!WatershedsCompat.IsPresent(api)) return;

        WatershedsStreams streams = WatershedsStreams.TryBind(api, out string failure);
        if (streams == null)
        {
            api.Logger.Warning(
                "[{0}] Algernon's Watersheds' streams cannot be drawn for the model: {1}. It routes them over the " +
                "modelled landscape instead, as it does for a base model that reads no rivers.", DiffusionPaths.ModId, failure);
            return;
        }

        if (!streams.ReadsThroughPauses)
        {
            api.Logger.Warning(
                "[{0}] This Watersheds version does not mark chunk generation's threads the way this mod knows, so " +
                "streams drawn while the game pauses world generation (the pause menu, autosaves) may be left out " +
                "of the model, and the valleys there with them.", DiffusionPaths.ModId);
        }
        RiverInputs.Register(new WatershedsRiverSource(streams, routing, WatershedsCompat.ConfigJson()));
    }
}
