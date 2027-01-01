using System.Reflection;
using Vintagestory.API.Server;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The seed a world's ground is generated from, on any supported version of the game.
/// </summary>
/// <remarks>
/// <para>Up to 1.22 a world has one seed, <c>Seed</c>. From 1.23 it has two. <c>SeedWorldgen</c> is the one the
/// player typed, which world generation uses and only the server knows. <c>Seed</c> is random, sent to clients,
/// and drives what both sides must agree on: weather, temperature and the calendar. A world made before 1.23
/// keeps its old seed as <c>SeedWorldgen</c> and is given a new <c>Seed</c> the first time 1.23 opens it.</para>
///
/// <para>So everything that shapes the ground or its maps reads the seed here. Reading <c>Seed</c> instead would
/// give a 1.23 world terrain its typed seed does not reproduce, and an older world different terrain after the
/// upgrade. <see cref="DiffusionSeasons"/> does the opposite and must keep reading <c>Seed</c>: its
/// temperatures have to come out the same on the client.</para>
///
/// <para><c>SeedWorldgen</c> is looked up by name because the mod is built against 1.22, which has no such
/// property.</para>
/// </remarks>
public static class WorldgenSeed
{
    /// <summary>The game's separate world generation seed; null before 1.23.</summary>
    private static readonly PropertyInfo Separate = typeof(IWorldManagerAPI).GetProperty("SeedWorldgen", typeof(int));

    /// <summary>The seed the running world's ground is generated from.</summary>
    /// <param name="api">The server, with its save loaded.</param>
    public static int Of(ICoreServerAPI api) =>
        Separate == null ? api.WorldManager.Seed : (int)Separate.GetValue(api.WorldManager)!;
}
