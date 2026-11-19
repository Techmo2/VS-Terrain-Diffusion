using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// River beds, point bars and bank plants, from water version 5, laid from what the terrain pass
/// recorded per column (<see cref="GenDiffusionTerra.RiverBankKey"/>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Beds.</b> Under a channel's water the top <see cref="BedDepth"/> blocks become gravel where
/// the current is at least <see cref="GravelTier"/> (0.5 m/s), sand where slower: fast water carries
/// the sand away and leaves the gravel.</item>
/// <item><b>Point bars.</b> On the inside of a bend, where the current slackens, the low bank becomes
/// sand, wider on sharper bends. The outside, the cut bank, keeps its soil.</item>
/// <item><b>Bank plants.</b> Along slow water, vanilla's own <c>NearWater</c> patches (reeds, papyrus,
/// tule, sedge) are grown at extra spots, each only in the climates vanilla gives it, thinning out as the
/// current picks up (<see cref="WaterPlantEdge"/>).</item>
/// </list>
/// Sand and gravel are of the column's own rock (<c>sand-{rock}</c>, <c>gravel-{rock}</c>).
/// </remarks>
public sealed class RiverBanks
{
    /// <summary>Blocks of sand or gravel laid on a river bed.</summary>
    private const int BedDepth = 2;

    /// <summary>Lowest current tier that leaves a gravel bed rather than sand: 0.5 m/s and faster.</summary>
    private const int GravelTier = 2;

    /// <summary>Highest a bank may stand above the river's water and still take a point bar, in blocks.</summary>
    private const int BarHeight = 2;

    /// <summary>Least bend sharpness (share of a half turn) that builds a point bar.</summary>
    private const double BarMinBend = 0.05;

    /// <summary>One slow-water column in this many starts a patch of bank plants.</summary>
    private const int BankPlantOdds = 12;

    /// <summary>The server.</summary>
    private readonly ICoreServerAPI _api;

    /// <summary>The world generation block accessor, for the bank plants; null until the generator threads start.</summary>
    private readonly Func<IBlockAccessor> _worldgenBlocks;

    /// <summary>Sand and gravel block ids by rock block id; 0 where the rock has none.</summary>
    private readonly Dictionary<int, (int Gravel, int Sand)> _sediment = new();

    /// <summary>Vanilla's <c>NearWater</c> patches, once vanilla's patch config has loaded.</summary>
    private BlockPatch[] _bankPatches;

    /// <summary>Creates the pass for one world.</summary>
    /// <param name="api">The server.</param>
    /// <param name="worldgenBlocks">The world generation block accessor, or null before it exists.</param>
    public RiverBanks(ICoreServerAPI api, Func<IBlockAccessor> worldgenBlocks)
    {
        _api = api;
        _worldgenBlocks = worldgenBlocks;
    }

    /// <summary>Lays the beds and point bars of a chunk column. Runs after vanilla's block layers.</summary>
    /// <param name="request">The chunk column.</param>
    public void OnSurfacePass(IChunkColumnGenerateRequest request)
    {
        IServerChunk[] chunks = request.Chunks;
        IMapChunk mapChunk = chunks[0].MapChunk;
        if (mapChunk?.GetModdata(GenDiffusionTerra.RiverBankKey) is not { } records) return;

        for (int index = 0; index < 32 * 32; index++)
        {
            if (RiverBankRecord.Read(records, index) is not { } record) continue;
            (int gravel, int sand) = Sediment(mapChunk.TopRockIdMap?[index] ?? 0);
            int lx = index % 32, lz = index / 32;

            if (record.Place == 0)
            {
                int bed = mapChunk.WorldGenTerrainHeightMap[index];
                Lay(chunks, lx, lz, bed, BedDepth, record.Tier >= GravelTier ? gravel : sand, anyMaterial: true);
                continue;
            }

            // A point bar: inside the bend, low enough to be flooded, and nearer the water the gentler the bend.
            int surface = mapChunk.RainHeightMap[index];
            int barWidth = Math.Min(GenDiffusionTerra.BankBlocks, 1 + (int)Math.Round(record.Bend * 4.0));
            if (!record.Inner || record.Bend < BarMinBend || record.Place > barWidth) continue;
            if (surface > record.RiverTop + BarHeight || surface < record.RiverTop) continue;
            if (Lay(chunks, lx, lz, surface, BedDepth, sand, anyMaterial: false))
                ClearPlantAbove(chunks, lx, lz, surface);
        }
    }

    /// <summary>Grows vanilla's bank plants along a chunk column's slow river water. Runs in the vegetation pass.</summary>
    /// <param name="request">The chunk column.</param>
    public void OnVegetationPass(IChunkColumnGenerateRequest request)
    {
        IMapChunk mapChunk = request.Chunks[0].MapChunk;
        IBlockAccessor blocks = _worldgenBlocks();
        if (blocks == null || mapChunk?.GetModdata(GenDiffusionTerra.RiverBankKey) is not { } records) return;
        BlockPatch[] patches = BankPatches();
        if (patches.Length == 0) return;

        var random = new LCGRandom(_api.WorldManager.Seed ^ 0x52B4A7);
        var pos = new BlockPos(0, 0, 0, 0);
        int x0 = request.ChunkX * 32, z0 = request.ChunkZ * 32;
        for (int index = 0; index < 32 * 32; index++)
        {
            if (RiverBankRecord.Read(records, index) is not { Place: 0 } record) continue;
            int x = x0 + index % 32, z = z0 + index / 32;
            // Fewer the faster the water, with a ragged edge rather than a line at one current
            if (WaterPlantEdge.TooFast(record.Tier, x, z, _api.WorldManager.Seed)) continue;
            random.InitPositionSeed(x, z);
            if (random.NextInt(BankPlantOdds) != 0) continue;

            int y = mapChunk.RainHeightMap[index];
            pos.Set(x, y, z);
            ClimateCondition climate = blocks.GetClimateAt(pos, EnumGetClimateMode.WorldGenValues);
            if (climate == null) continue;

            BlockPatch patch = patches[random.NextInt(patches.Length)];
            if (climate.Temperature < patch.MinTemp || climate.Temperature > patch.MaxTemp) continue;
            if (climate.WorldgenRainfall < patch.MinRain || climate.WorldgenRainfall > patch.MaxRain) continue;
            patch.Generate(blocks, random, x, y, z, 0, null);
        }
    }

    /// <summary>Vanilla's loaded <c>NearWater</c> patches; empty until vanilla's patch config is read.</summary>
    private BlockPatch[] BankPatches()
    {
        if (_bankPatches != null) return _bankPatches;
        BlockPatch[] all = _api.ModLoader.GetModSystem<GenVegetationAndPatches>()?.bpc?.Patches;
        if (all == null) return Array.Empty<BlockPatch>();
        _bankPatches = all.Where(p => p.Placement == EnumBlockPatchPlacement.NearWater && p.Blocks is { Length: > 0 }).ToArray();
        return _bankPatches;
    }

    /// <summary>The gravel and sand of a rock, 0 where it has none.</summary>
    private (int Gravel, int Sand) Sediment(int rockId)
    {
        if (_sediment.TryGetValue(rockId, out (int, int) known)) return known;
        (int, int) found = (0, 0);
        Block rock = rockId > 0 ? _api.World.Blocks[rockId] : null;
        if (rock?.Code != null)
        {
            string name = rock.LastCodePart();
            found = (_api.World.GetBlock(new AssetLocation("game", "gravel-" + name))?.BlockId ?? 0,
                     _api.World.GetBlock(new AssetLocation("game", "sand-" + name))?.BlockId ?? 0);
        }
        _sediment[rockId] = found;
        return found;
    }

    /// <summary>
    /// Replaces the top <paramref name="depth"/> solid blocks of a column from <paramref name="topY"/>
    /// down with <paramref name="blockId"/>: any solid block on a bed, only soil, sand and gravel on a
    /// bank. True if the top block was replaced.
    /// </summary>
    private bool Lay(IServerChunk[] chunks, int lx, int lz, int topY, int depth, int blockId, bool anyMaterial)
    {
        if (blockId == 0) return false;
        bool laid = false;
        for (int d = 0; d < depth; d++)
        {
            int y = topY - d;
            if (y < 1) break;
            IChunkBlocks data = chunks[y / 32].Data;
            int flat = (32 * (y % 32) + lz) * 32 + lx;
            Block block = _api.World.Blocks[data.GetBlockIdUnsafe(flat)];
            if (block == null || block.BlockId == 0) break;
            bool loose = block.BlockMaterial is EnumBlockMaterial.Soil or EnumBlockMaterial.Sand or EnumBlockMaterial.Gravel;
            if (!loose && !(anyMaterial && block.BlockMaterial == EnumBlockMaterial.Stone)) break;
            data.SetBlockUnsafe(flat, blockId);
            laid |= d == 0;
        }
        return laid;
    }

    /// <summary>Removes a plant standing on a column's top block.</summary>
    private void ClearPlantAbove(IServerChunk[] chunks, int lx, int lz, int topY)
    {
        int y = topY + 1;
        if (y >= _api.WorldManager.MapSizeY) return;
        int flat = (32 * (y % 32) + lz) * 32 + lx;
        IChunkBlocks data = chunks[y / 32].Data;
        if (_api.World.Blocks[data.GetBlockIdUnsafe(flat)]?.BlockMaterial == EnumBlockMaterial.Plant)
            data.SetBlockUnsafe(flat, 0);
    }
}
