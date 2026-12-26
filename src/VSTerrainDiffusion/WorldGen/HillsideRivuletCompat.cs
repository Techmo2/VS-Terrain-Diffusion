using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Keeps vanilla's rivulets off hillsides. Springs that open into caves stay, water and lava alike.
///
/// <para><b>What vanilla does.</b> <c>GenRivulets</c> (vegetation pass) makes two kinds of rivulet in each chunk:</para>
/// <list type="bullet">
///   <item><c>tryGenRivulet</c> picks random blocks; one with five rock neighbours and one open side becomes a water
///   source, or lava deep down. Where the open side is a slope, water springs from the hillside and runs down
///   it.</item>
///   <item><c>tryGenMountainSideRivers</c> digs a few blocks into a slope and puts a source at the inner
///   end, so a stream pours out of the hillside.</item>
/// </list>
/// <para>On this mod's terrain, water belongs to its lakes and to the rivers drawn into it, so the hillside kinds are
/// removed:</para>
/// <list type="bullet">
///   <item><b>Springs that open outside</b> (<see cref="OpensOutside"/>) are not placed: once <c>tryGenRivulet</c> has
///   chosen its block, it returns before placing anything if an open side lies above the terrain surface of that side's
///   column, out in the open. A spring whose open side lies below its column's surface opens into a cave, and is
///   placed as vanilla places it. The block stays rock either way.</item>
///   <item><b>Mountainside streams</b> are not dug: each opens a slope by design.</item>
/// </list>
/// <para>Random numbers are drawn as vanilla draws them, so every spring that stays, water or lava, is where vanilla puts
/// it: a spring not placed has drawn its numbers already, and a stream not dug draws the two vanilla draws before
/// looking at the slope (<see cref="SkipStream"/>).</para>
/// <para>Installed for every world this mod makes terrain for, with no world setting: rivulets are single blocks, so
/// chunks made before keep theirs without a seam.</para>
/// </summary>
public static class HillsideRivuletCompat
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = "vsterraindiffusion.hillsiderivulets";

    /// <summary>Blocks along a chunk's side, and its height.</summary>
    private const int ChunkSize = GlobalConstants.ChunkSize;

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The world's blocks by id, for the material of a rivulet's neighbours.</summary>
    private static IList<Block> _blocks;

    /// <summary>Whether the last <see cref="Transpile"/> found where the spring's block is chosen.</summary>
    private static bool _found;

    /// <summary>Patches vanilla's rivulets, once, for this world's blocks.</summary>
    /// <param name="api">The server.</param>
    public static void Install(ICoreServerAPI api)
    {
        _blocks = api.World.Blocks;
        if (_harmony != null) return;
        _harmony = new Harmony(HarmonyId);

        System.Type rivulets = AccessTools.TypeByName("Vintagestory.ServerMods.GenRivulets");
        MethodInfo spring = rivulets == null ? null : AccessTools.Method(rivulets, "tryGenRivulet");
        MethodInfo stream = rivulets == null ? null : AccessTools.Method(rivulets, "tryGenMountainSideRivers");

        bool springs = false;
        if (spring != null)
        {
            _found = false;
            _harmony.Patch(spring, transpiler: new HarmonyMethod(typeof(HillsideRivuletCompat), nameof(Transpile)));
            springs = _found;
            if (!springs) _harmony.Unpatch(spring, HarmonyPatchType.Transpiler, HarmonyId);
        }
        if (stream != null)
            _harmony.Patch(stream, prefix: new HarmonyMethod(typeof(HillsideRivuletCompat), nameof(SkipStream)));

        if (springs && stream != null)
        {
            api.Logger.Notification("[{0}] Vanilla's rivulets are kept off hillsides; springs in caves stay.",
                DiffusionPaths.ModId);
        }
        else
        {
            api.Logger.Warning("[{0}] Could not find vanilla's {1}; they are made as vanilla makes them.",
                DiffusionPaths.ModId,
                springs ? "mountainside streams" : stream != null ? "hillside springs" : "hillside springs and streams");
        }
    }

    /// <summary>Removes the patches.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _blocks = null;
    }

    /// <summary>
    /// Whether the spring vanilla chose at <paramref name="position"/> would open outside: one of its six neighbours is
    /// air (vanilla's open side) and lies above the terrain surface of its column (<c>WorldGenTerrainHeightMap</c>).
    /// </summary>
    /// <param name="chunks">The chunk column, bottom first.</param>
    /// <param name="position">The chosen block, in world coordinates, inside the column.</param>
    public static bool OpensOutside(IServerChunk[] chunks, BlockPos position)
    {
        ushort[] surface = chunks[0].MapChunk.WorldGenTerrainHeightMap;
        int x = position.X & (ChunkSize - 1), z = position.Z & (ChunkSize - 1);
        int height = chunks.Length * ChunkSize;

        foreach (BlockFacing face in BlockFacing.ALLFACES)
        {
            int nx = x + face.Normali.X, ny = position.Y + face.Normali.Y, nz = z + face.Normali.Z;
            if ((uint)nx >= ChunkSize || (uint)nz >= ChunkSize || (uint)ny >= (uint)height) continue;

            int id = chunks[ny / ChunkSize].Data.GetBlockIdUnsafe((ChunkSize * (ny % ChunkSize) + nz) * ChunkSize + nx);
            if (_blocks[id].BlockMaterial == EnumBlockMaterial.Air && ny > surface[nz * ChunkSize + nx]) return true;
        }
        return false;
    }

    /// <summary>
    /// Prefix of <c>tryGenMountainSideRivers</c>: the stream is not dug. Vanilla's two draws for its column
    /// (<c>4 + rnd.NextInt(24)</c> each) are made, so the chunk's random sequence, and the lava springs made after the
    /// streams, stay vanilla's.
    /// </summary>
    /// <param name="___rnd">The generator's random numbers (<c>GenRivulets.rnd</c>).</param>
    private static bool SkipStream(LCGRandom ___rnd)
    {
        ___rnd.NextInt(24);
        ___rnd.NextInt(24);
        return false;
    }

    /// <summary>
    /// In <c>tryGenRivulet</c>, after the spring's block is stored (<c>new BlockPos(x, y, z)</c>, which follows the
    /// neighbour check and comes only once), returns when <see cref="OpensOutside"/>. With no such construction, or more
    /// than one, the method is left exactly as it was.
    /// </summary>
    private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        int stored = -1;
        for (int i = 0; i + 1 < code.Count; i++)
        {
            if (code[i].opcode != OpCodes.Newobj || code[i].operand is not ConstructorInfo constructor) continue;
            if (constructor.DeclaringType != typeof(BlockPos) || constructor.GetParameters().Length != 3) continue;
            if (!code[i + 1].IsStloc() || stored >= 0) return code;
            stored = i + 1;
        }
        if (stored < 0 || stored + 1 >= code.Count) return code;

        Label place = generator.DefineLabel();
        code[stored + 1].labels.Add(place);
        code.InsertRange(stored + 1, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_1),
            CodeInstruction.LoadLocal(code[stored].LocalIndex()),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(HillsideRivuletCompat), nameof(OpensOutside))),
            new CodeInstruction(OpCodes.Brfalse, place),
            new CodeInstruction(OpCodes.Ret),
        });
        _found = true;
        return code;
    }
}
