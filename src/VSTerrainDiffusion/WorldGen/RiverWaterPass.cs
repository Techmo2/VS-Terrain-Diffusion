using System;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Gives river water its current and stands boulders in it, from water version 5, once vanilla's block
/// layers are down: the terrain pass places plain water and records what each column needs
/// (<see cref="RiverWaterRecord"/>).
/// </summary>
/// <remarks>
/// Vanilla's block layers walk down from the rain height and take any block but vanilla's own water,
/// salt water and lake ice for ground. River water or a boulder placed with the terrain would get soil
/// laid over it, and the water under that soil would be cleared. Placed afterwards, both stand as
/// planned, and a boulder takes the rock the layers found under the river.
/// </remarks>
public sealed class RiverWaterPass
{
    /// <summary>River water blocks by current.</summary>
    private readonly RiverCurrentPalette _palette;

    /// <summary>Vanilla's fresh water, which moving water replaces.</summary>
    private readonly int _waterId;

    /// <summary>The terrain pass's rock, for a boulder in a column whose rock is unknown.</summary>
    private readonly int _defaultRockId;

    /// <summary>The world height, blocks.</summary>
    private readonly int _mapSizeY;

    /// <summary>Creates the pass for one world.</summary>
    /// <param name="api">The server, after block types have loaded.</param>
    public RiverWaterPass(ICoreServerAPI api)
    {
        GlobalConfig config = GlobalConfig.GetInstance(api);
        _palette = new RiverCurrentPalette(api.World);
        _waterId = config.waterBlockId;
        _defaultRockId = config.defaultRockId;
        _mapSizeY = api.WorldManager.MapSizeY;
    }

    /// <summary>Places a chunk column's currents and boulders, then drops their record.</summary>
    /// <param name="request">The chunk column.</param>
    public void OnSurfacePass(IChunkColumnGenerateRequest request)
    {
        IServerChunk[] chunks = request.Chunks;
        IMapChunk mapChunk = chunks[0].MapChunk;
        if (mapChunk?.GetModdata(RiverWaterRecord.Key) is not { } records) return;

        ushort[] rain = mapChunk.RainHeightMap, ground = mapChunk.WorldGenTerrainHeightMap;
        for (int index = 0; index < 32 * 32; index++)
        {
            int lx = index % 32, lz = index / 32;
            int boulderTop = Math.Min(RiverWaterRecord.BoulderTop(records, index), _mapSizeY - 2);
            if (boulderTop > ground[index])
            {
                int rock = mapChunk.TopRockIdMap?[index] is > 0 and var top ? top : _defaultRockId;
                for (int y = boulderTop; y > ground[index]; y--) Set(chunks, lx, y, lz, rock, 0);
                if (boulderTop > rain[index]) rain[index] = (ushort)boulderTop;
            }

            int current = _palette.BlockFor(RiverWaterRecord.Current(records, index));
            if (current == 0) continue;
            for (int y = rain[index]; y > ground[index]; y--)
            {
                IChunkBlocks data = chunks[y / 32].Data;
                int flat = Flat(lx, y, lz);
                if (data.GetFluid(flat) == _waterId) data.SetFluid(flat, current);
            }
        }
        mapChunk.RemoveModdata(RiverWaterRecord.Key);
    }

    /// <summary>Sets a block and the fluid in it.</summary>
    private static void Set(IServerChunk[] chunks, int lx, int y, int lz, int blockId, int fluidId)
    {
        IChunkBlocks data = chunks[y / 32].Data;
        int flat = Flat(lx, y, lz);
        data.SetBlockUnsafe(flat, blockId);
        data.SetFluid(flat, fluidId);
    }

    /// <summary>A block's index within its chunk's data.</summary>
    private static int Flat(int lx, int y, int lz) => (32 * (y % 32) + lz) * 32 + lx;
}
