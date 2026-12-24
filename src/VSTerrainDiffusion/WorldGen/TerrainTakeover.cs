using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Another mod that generates the world's terrain itself and takes the model's heights for it, in place of this
/// mod's terrain handler: Algernon's Watersheds, through the VSTDWatershedsCompat companion mod.
/// </summary>
/// <remarks>
/// <para>Such a mod replaces vanilla's terrain pass outright, so the two generators cannot be layered: two fillers
/// of one column give the union of both landscapes with one mod's heightmaps recorded. Instead this mod hands over
/// its heights and stands aside from everything the other mod does: its terrain handler, its lakes, and Rivers'
/// channels when the other mod takes Rivers in.</para>
///
/// <para>A companion registers its takeover (<see cref="TerrainTakeovers.Register"/>) in its <c>StartPre</c>,
/// before this mod's runs (a lower execute order). For each world, in order, this mod then asks it to register its
/// river inputs (<see cref="RegisterRiverInputs"/>), when the base model reads rivers, and to take over
/// (<see cref="TakeOver"/>) once the world's terrain exists, before anything generates.</para>
/// </remarks>
internal interface ITerrainTakeover
{
    /// <summary>The generating mod's name, for the log.</summary>
    string Name { get; }

    /// <summary>Whether the generating mod is running in this game, so it generates the world's terrain.</summary>
    bool IsActive(ICoreAPI api);

    /// <summary>
    /// Whether the generating mod takes Rivers in and cuts Rivers' channels itself, so this mod reads Rivers'
    /// network but leaves its generation alone.
    /// </summary>
    bool TakesInRivers { get; }

    /// <summary>
    /// Registers the river input sources the generating mod draws for a base model that reads rivers, or
    /// withdraws them when they cannot be drawn (see <see cref="RiverInputs"/>).
    /// </summary>
    /// <param name="api">The server.</param>
    /// <param name="routing">The routing surface, asked for only once drawing begins.</param>
    /// <param name="settings">The world's settings.</param>
    void RegisterRiverInputs(ICoreServerAPI api, Func<RoutingSurface> routing, DiffusionWorldSettings settings);

    /// <summary>
    /// Hands the world's terrain to the generating mod, before anything generates. Throws (with
    /// <see cref="DiffusionFailure.Fatal(Vintagestory.API.Common.ILogger, string, Exception)"/>) when it cannot take the heights: standing aside would leave part of the
    /// world modelled and the rest not.
    /// </summary>
    /// <param name="api">The server.</param>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="riverInputs">The world's river input sources, or null when its model reads none.</param>
    /// <param name="settings">The world's settings.</param>
    void TakeOver(ICoreServerAPI api, TerrainDiffusionProvider provider, RiverInputSet riverInputs,
        DiffusionWorldSettings settings);

    /// <summary>Lines for <c>/tdiff status</c>, each <c>"Label: value"</c>.</summary>
    IEnumerable<string> Describe();
}

/// <summary>The terrain takeover a companion mod has registered, if any (see <see cref="ITerrainTakeover"/>).</summary>
internal static class TerrainTakeovers
{
    /// <summary>The mod ID of Algernon's Watersheds, which needs its companion to run beside this mod.</summary>
    private const string WatershedsModId = "watersheds";

    /// <summary>The companion that lets Algernon's Watersheds run beside this mod.</summary>
    private const string WatershedsCompanionName = "VS Terrain Diffusion: Watersheds Compatibility (VSTDWatershedsCompat)";

    private static volatile ITerrainTakeover _registered;

    /// <summary>Registers a companion's takeover, replacing any before it.</summary>
    public static void Register(ITerrainTakeover takeover) => _registered = takeover;

    /// <summary>Withdraws <paramref name="takeover"/>, if it is the one registered.</summary>
    public static void Unregister(ITerrainTakeover takeover)
    {
        if (_registered == takeover) _registered = null;
    }

    /// <summary>The takeover of this game's terrain, or null when this mod generates it.</summary>
    public static ITerrainTakeover For(ICoreAPI api) => _registered is { } takeover && takeover.IsActive(api) ? takeover : null;

    /// <summary>
    /// What to tell a player whose terrain pass another mod already took without a companion registered: the
    /// companion to install for a mod known to need one, or nothing.
    /// </summary>
    public static string MissingCompanionHint(ICoreAPI api) =>
        _registered == null && api.ModLoader.IsModEnabled(WatershedsModId)
            ? " Algernon's Watersheds runs beside this mod only with " + WatershedsCompanionName + " installed on the server."
            : "";
}
