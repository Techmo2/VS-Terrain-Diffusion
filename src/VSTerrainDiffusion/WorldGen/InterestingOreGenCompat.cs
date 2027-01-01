using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Makes Interesting Ore Gen plan its deposits for the model's ground (written against 3.1.0).
///
/// <para><b>What goes wrong without it.</b> Interesting Ore Gen replaces vanilla's ore deposits with a few large ones at
/// fixed sites. It plans a whole deposit before the chunks it crosses exist, from the rock column it predicts at the
/// site: a surface height from its own copy of vanilla's terrain noise, filled by vanilla's rock strata. On this mod's
/// terrain that height is vanilla's, not the one being built: 50-150 blocks off at world height 512, mostly too high.
/// Vanilla thins sedimentary rock by half a block for every block the surface stands above the sea, so the predicted
/// columns lack rock that is there. Deposits of sedimentary rock - every coal among them - are not planned, or are
/// planned in rock that is not there and not placed. Over four seeds (256 km²) coal seams came out at 7 sites, none of
/// them on one seed. With the model's heights it is 17, as on vanilla's terrain, and the predicted rock matches the
/// generated rock in 99.9% of blocks. Ores of the deep igneous rock come out either way.</para>
///
/// <para><b>What is changed.</b></para>
/// <list type="bullet">
/// <item><b>Heights</b> (<see cref="BeforeColumnHeight"/>). Its terrain copy answers with
/// <see cref="TerrainDiffusionProvider.SampleSurfaceY"/>, the surface this mod builds. Always the full-resolution
/// one: a plan is made once per site and every chunk the deposit crosses must see the same one, so the height may not
/// depend on which tiles happen to be stored. With Watersheds installed it asks Watersheds instead, which the companion
/// mod answers from the model.</item>
/// <item><b>Planning deadlines</b> (<see cref="RemovePlanningDeadline"/>). Seam and blob planning discards a finished plan
/// that took over 200 ms, and then every chunk in reach of the site is left without any ore, for good. Those
/// 200 ms include reading heights, which here can mean making a terrain tile. (So does its own terrain copy, whose
/// climate and ocean maps are this mod's: 33 of 87 seam plans failed this way.) The limit is checked after the work, so it
/// saves no time; it is removed. Its other families read no heights inside a limit.</item>
/// <item><b>Chunk peeks</b> (<see cref="BeforeFeatures"/>). A translocator's search generates chunks only to look for
/// a ruin in them. Ore in those is thrown away, and planning it would make terrain kilometres from any player.</item>
/// </list>
///
/// <para>Like <see cref="TerrainSamplerCompat"/>, a patch that fails to attach is logged, not fatal: the terrain is
/// still correct, only its ores are not.</para>
/// </summary>
public static class InterestingOreGenCompat
{
    /// <summary>Interesting Ore Gen's mod ID.</summary>
    private const string OreGenModId = "interestingoregen";

    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = "vsterraindiffusion.interestingoregen";

    /// <summary>Interesting Ore Gen's copy of vanilla's terrain noise.</summary>
    private const string TerrainTypeName = "InterestingOreGen.Foundation.TerrainSampling.TerrainSamplerGenTerra";

    /// <summary>Its worldgen handlers.</summary>
    private const string ProductionTypeName = "InterestingOreGen.Foundation.FoundationProductionSystem";

    /// <summary>The types whose <c>Resolve</c> plans a deposit against a deadline that includes reading heights.</summary>
    private static readonly string[] DeadlineTypeNames =
    {
        "InterestingOreGen.Foundation.Planning.SurfaceSeamDiscovery",
        "InterestingOreGen.Foundation.Planning.BlobClusterProductionFamily"
    };

    /// <summary>The planning deadline, in milliseconds, as it stands in the code.</summary>
    private const double PlanningDeadlineMs = 200.0;

    /// <summary>
    /// The lowest surface Interesting Ore Gen plans under. Anything lower it reports as unsupported, which leaves the
    /// chunks around without ore.
    /// </summary>
    private const int LowestSurfaceY = 2;

    /// <summary>How far a deposit reaches from its site, at most: its <c>MaximumHorizontalReach</c>.</summary>
    private const int DepositReachBlocks = 672;

    /// <summary>
    /// How far from a chunk column planning its ore reads terrain: every site whose deposit could reach the column, and the
    /// ground over each of those deposits, with two chunks to spare for the loose ore scattered around them.
    /// </summary>
    private const int PlanningReachBlocks = 2 * DepositReachBlocks + 64;

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The world's terrain, which answers the heights.</summary>
    private static TerrainDiffusionProvider _provider;

    /// <summary>The coordinate type's X property.</summary>
    private static PropertyInfo _x;

    /// <summary>The coordinate type's Z property.</summary>
    private static PropertyInfo _z;

    /// <summary>How many deadlines the transpiler running now removed.</summary>
    [ThreadStatic] private static int _deadlinesRemoved;

    /// <summary>
    /// How far from a chunk column its ore reads terrain, in blocks; 0 without Interesting Ore Gen.
    /// </summary>
    public static int ReachBlocks => _provider != null ? PlanningReachBlocks : 0;

    /// <summary>Patches Interesting Ore Gen, if it is installed. Failing to is logged, not fatal.</summary>
    /// <param name="api">The server.</param>
    /// <param name="provider">The world's terrain.</param>
    public static void Install(ICoreServerAPI api, TerrainDiffusionProvider provider)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(OreGenModId)) return;

        _provider = provider;
        _harmony = new Harmony(HarmonyId);
        string version = api.ModLoader.GetMod(OreGenModId)?.Info.Version ?? "?";

        bool heights = Attach(api, version, PatchHeights,
            "it plans deposits for vanilla's terrain, so ores of sedimentary rock such as coal will be scarce or missing");
        Attach(api, version, PatchDeadlines,
            "chunks near a deposit whose terrain is slow to make may be left without ore");
        Attach(api, version, PatchFeatures,
            "translocator searches make more terrain than they need");

        if (heights)
        {
            api.Logger.Notification("[{0}] Interesting Ore Gen {1} is installed; it plans its deposits for the model's terrain.",
                DiffusionPaths.ModId, version);
        }
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _provider = null;
    }

    /// <summary>Runs one patch step, logging what its failure means for the world.</summary>
    /// <param name="api">The server, for the log.</param>
    /// <param name="version">The installed version of Interesting Ore Gen.</param>
    /// <param name="patch">The step; throws when it finds something else than it expects.</param>
    /// <param name="consequence">What the player gets without it.</param>
    /// <returns>Whether it attached.</returns>
    private static bool Attach(ICoreServerAPI api, string version, Action patch, string consequence)
    {
        try
        {
            patch();
            return true;
        }
        catch (Exception e)
        {
            api.Logger.Warning("[{0}] Interesting Ore Gen {1} could not be patched ({2}): {3}.",
                DiffusionPaths.ModId, version, e.Message, consequence);
            return false;
        }
    }

    /// <summary>Answers its terrain copy's column height from the model.</summary>
    private static void PatchHeights()
    {
        MethodInfo height = Required(TerrainTypeName, "GetBlockColumnHeight");
        ParameterInfo[] parameters = height.GetParameters();
        Type coordinate = parameters.Length == 1 ? parameters[0].ParameterType : null;
        _x = coordinate == null ? null : AccessTools.Property(coordinate, "X");
        _z = coordinate == null ? null : AccessTools.Property(coordinate, "Z");
        if (height.ReturnType != typeof(int) || _x?.PropertyType != typeof(int) || _z?.PropertyType != typeof(int))
            throw new MissingMethodException("its column height no longer takes a block position");

        _harmony.Patch(height, prefix: Method(nameof(BeforeColumnHeight)));
    }

    /// <summary>Removes the deadlines that include reading heights.</summary>
    private static void PatchDeadlines()
    {
        foreach (string typeName in DeadlineTypeNames)
        {
            MethodInfo resolve = Required(typeName, "Resolve");
            _deadlinesRemoved = 0;
            _harmony.Patch(resolve, transpiler: Method(nameof(RemovePlanningDeadline)));
            if (_deadlinesRemoved == 0) throw new MissingMethodException($"{resolve.DeclaringType?.Name} has no planning deadline");
        }
    }

    /// <summary>Skips its ore pass inside a chunk peek.</summary>
    private static void PatchFeatures() =>
        _harmony.Patch(Required(ProductionTypeName, "OnFeatures"), prefix: Method(nameof(BeforeFeatures)));

    /// <summary>A method of Interesting Ore Gen's that must be there.</summary>
    /// <exception cref="MissingMethodException">It is not.</exception>
    private static MethodInfo Required(string typeName, string methodName)
    {
        Type type = AccessTools.TypeByName(typeName);
        MethodInfo method = type == null ? null : AccessTools.Method(type, methodName);
        return method ?? throw new MissingMethodException($"{typeName}.{methodName} is missing");
    }

    /// <summary>One of this class's methods, as a patch.</summary>
    private static HarmonyMethod Method(string name) => new(typeof(InterestingOreGenCompat), name);

    /// <summary>
    /// Harmony prefix of its terrain copy's <c>GetBlockColumnHeight(WorldMapCoordinate)</c>: the surface the model gives the
    /// column. Makes the terrain tile if there is none yet, on the calling thread's own account, which is world
    /// generation's for a chunk being generated.
    /// </summary>
    private static bool BeforeColumnHeight(object[] __args, ref int __result)
    {
        TerrainDiffusionProvider provider = _provider;
        if (provider == null) return true;

        object coordinate = __args[0];
        int surfaceY = provider.SampleSurfaceY((int)_x.GetValue(coordinate)!, (int)_z.GetValue(coordinate)!, SurfaceSampleMode.Full);
        __result = Math.Max(LowestSurfaceY, surfaceY);
        return false;
    }

    /// <summary>Harmony prefix of its ore pass: runs it for chunks that are kept, not for a chunk peek's.</summary>
    private static bool BeforeFeatures() => !ChunkPeekScope.Active;

    /// <summary>
    /// Harmony transpiler: compares the planning time with infinity instead of <see cref="PlanningDeadlineMs"/>. The clock
    /// itself still runs, so the times Interesting Ore Gen's diagnostics report stay true.
    /// </summary>
    private static IEnumerable<CodeInstruction> RemovePlanningDeadline(IEnumerable<CodeInstruction> instructions)
    {
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Ldc_R8 && instruction.operand is PlanningDeadlineMs)
            {
                instruction.operand = double.PositiveInfinity;
                _deadlinesRemoved++;
            }
            yield return instruction;
        }
    }
}
