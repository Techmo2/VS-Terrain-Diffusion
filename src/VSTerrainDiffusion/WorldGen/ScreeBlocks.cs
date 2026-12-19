using System;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The debris each rock type weathers into, by the rock block's id: its gravel, its loose stones and its
/// loose boulders (the last two the free-standing, pick-up-able kind vanilla scatters on the surface).
/// Built once from the loaded blocks, so other mods' rock types are covered as long as they follow the
/// game's naming (<c>rock-X</c>, <c>gravel-X</c>, <c>loosestones-X-free</c>, <c>looseboulders-X-free</c>).
/// </summary>
internal sealed class ScreeBlocks
{
    /// <summary>Gravel by rock block id; 0 where the rock has none.</summary>
    private readonly int[] _gravel;

    /// <summary>Loose stones by rock block id; 0 where the rock has none.</summary>
    private readonly int[] _stones;

    /// <summary>Loose boulders by rock block id; 0 where the rock has none.</summary>
    private readonly int[] _boulders;

    /// <summary>Looks up every rock's debris.</summary>
    /// <param name="api">The server, with its blocks loaded.</param>
    public ScreeBlocks(ICoreServerAPI api)
    {
        int count = api.World.Blocks.Count;
        _gravel = new int[count];
        _stones = new int[count];
        _boulders = new int[count];

        foreach (Block rock in api.World.Blocks)
        {
            if (rock?.Code == null || rock.FirstCodePart() != "rock") continue;
            string type = rock.Variant["rock"];
            if (string.IsNullOrEmpty(type)) continue;

            string domain = rock.Code.Domain;
            _gravel[rock.BlockId] = IdOf(api, domain, $"gravel-{type}");
            _stones[rock.BlockId] = IdOf(api, domain, $"loosestones-{type}-free");
            _boulders[rock.BlockId] = IdOf(api, domain, $"looseboulders-{type}-free");
        }
    }

    /// <summary>The gravel a rock weathers to, or 0.</summary>
    public int GravelOf(int rockId) => Lookup(_gravel, rockId);

    /// <summary>The loose stones of a rock, or 0.</summary>
    public int StonesOf(int rockId) => Lookup(_stones, rockId);

    /// <summary>The loose boulders of a rock, or 0.</summary>
    public int BouldersOf(int rockId) => Lookup(_boulders, rockId);

    /// <summary>A table entry, or 0 for an id outside it.</summary>
    private static int Lookup(int[] table, int rockId) => (uint)rockId < (uint)table.Length ? table[rockId] : 0;

    /// <summary>A block's id, or 0 when no block has that code.</summary>
    private static int IdOf(ICoreServerAPI api, string domain, string path) =>
        api.World.GetBlock(new AssetLocation(domain, path))?.BlockId ?? 0;
}
