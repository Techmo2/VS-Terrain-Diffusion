using System;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Dresses talus columns (see <see cref="TalusMap"/>) the way rockfall debris lies in the field: a
/// continuous sheet of gravel near the face that breaks up towards the toe, with loose stones scattered on
/// it and boulders gathering where the apron gives out, a few rolling on beyond it.
/// </summary>
/// <remarks>
/// <para><b>Sorting.</b> Falling fragments sort themselves by size: a big block carries more momentum and
/// is slowed less by the roughness of the slope, so it rolls further. Talus is therefore finest near the
/// apex and coarsest at the toe, where a fringe of large blocks marks its edge, and the furthest few
/// boulders lie out beyond it (Statham 1976; Kirkby and Statham 1975). Here a column's position on the
/// apron - 0 at the foot of the face, 1 at the furthest reach - sets both: gravel covers the inner half
/// and thins out over the outer, and boulders are commonest at <see cref="BoulderPeak"/>, falling off to
/// a quarter as often at the foot and to none at the reach.</para>
/// <para><b>Determinism.</b> Every choice is a <see cref="PositionHash"/> roll on world coordinates, so a
/// boulder that straddles a chunk edge is built half by each chunk and still lines up.</para>
/// </remarks>
internal sealed class TalusDressing
{
    /// <summary>Position on the apron up to which gravel is unbroken.</summary>
    private const float SheetEnd = 0.45f;

    /// <summary>Position on the apron where boulders are commonest: the toe.</summary>
    private const float BoulderPeak = 0.7f;

    /// <summary>Boulders at the foot of the face, as a share of their number at the toe.</summary>
    private const float BouldersAtFoot = 0.25f;

    /// <summary>Share of columns with a loose boulder at the toe, at the default density.</summary>
    private const float LooseBoulderRate = 0.10f;

    /// <summary>Share of gravel columns with loose stones, at the default density.</summary>
    private const float LooseStoneRate = 0.06f;

    /// <summary>Share of columns a big boulder is centred on at the toe, at the default density.</summary>
    private const float BigBoulderRate = 0.015f;

    /// <summary>Chance a column of a big boulder, other than its centre, stands a block lower than its shape says.</summary>
    private const float BoulderRoughness = 0.35f;

    /// <summary>Deepest the gravel replaces loose ground, so a column never walks far.</summary>
    private const int MaxGravelDepth = 12;

    /// <summary>Salts naming each roll, so the decisions at one column do not correlate.</summary>
    private const uint GravelSalt = 0x7A1u, LooseSalt = 0x7A2u, CentreSalt = 0x7A3u, SizeSalt = 0x7A4u, RoughSalt = 0x7A5u;

    private readonly ICoreServerAPI _api;
    private readonly ScreeBlocks _scree;
    private readonly int _seed;
    private readonly int _mapHeight;

    /// <summary>A dresser for one world.</summary>
    /// <param name="api">The server, with its blocks loaded.</param>
    public TalusDressing(ICoreServerAPI api)
    {
        _api = api;
        _scree = new ScreeBlocks(api);
        _seed = api.WorldManager.Seed;
        _mapHeight = api.WorldManager.MapSizeY;
    }

    /// <summary>
    /// Dresses one column: gravel if it is on the sheet, then a big boulder if one covers it, otherwise
    /// perhaps a loose boulder or loose stones. Columns the map has no talus at may still carry part of
    /// a boulder centred next door.
    /// </summary>
    /// <param name="chunks">The chunk column.</param>
    /// <param name="mapChunk">Its map chunk, whose rain height map follows any boulder.</param>
    /// <param name="map">The talus around the chunk.</param>
    /// <param name="density">Stones and boulders, as a multiple of the default.</param>
    /// <param name="chunkX">The chunk's X.</param>
    /// <param name="chunkZ">The chunk's Z.</param>
    /// <param name="lx">Column X within the chunk.</param>
    /// <param name="lz">Column Z within the chunk.</param>
    /// <param name="surfaceY">The column's top block.</param>
    /// <param name="rockId">The column's bedrock, whose debris this is.</param>
    public void Dress(IServerChunk[] chunks, IMapChunk mapChunk, TalusMap map, float density,
        int chunkX, int chunkZ, int lx, int lz, int surfaceY, int rockId)
    {
        int x = chunkX * 32 + lx, z = chunkZ * 32 + lz;
        float position = map.PositionAt(lx, lz);
        bool onTalus = !float.IsNaN(position);

        if (onTalus && PositionHash.Unit(x, z, _seed, GravelSalt) < GravelCover(position))
        {
            int gravelId = _scree.GravelOf(rockId);
            if (gravelId != 0 && CoverWithGravel(chunks, lx, lz, surfaceY, gravelId)) ClearPlantAbove(chunks, lx, lz, surfaceY);
        }

        if (density <= 0f || !IsSolidTop(chunks, lx, lz, surfaceY)) return;

        int boulder = BoulderHeightAt(map, density, x, z, lx, lz);
        if (boulder > 0)
        {
            int top = Stack(chunks, lx, lz, surfaceY, boulder, rockId);
            if (top > surfaceY) mapChunk.RainHeightMap[lz * 32 + lx] = (ushort)top;
            return;
        }

        if (!onTalus) return;

        // One roll for both, so a column carries a loose boulder or loose stones, never both.
        float roll = PositionHash.Unit(x, z, _seed, LooseSalt);
        float boulderChance = LooseBoulderRate * density * Sorting(position);
        float stoneChance = boulderChance + LooseStoneRate * density;
        int decoration = roll < boulderChance ? _scree.BouldersOf(rockId)
            : roll < stoneChance ? _scree.StonesOf(rockId)
            : 0;
        if (decoration != 0) Stack(chunks, lx, lz, surfaceY, 1, decoration);
    }

    /// <summary>Share of columns gravel covers at a position on the apron: all of the inner part, thinning to none at the reach.</summary>
    private static float GravelCover(float position)
    {
        float t = Math.Clamp((position - SheetEnd) / (1f - SheetEnd), 0f, 1f);
        return 1f - t * t * (3f - 2f * t);
    }

    /// <summary>
    /// How common boulders are at a position on the apron, relative to the toe: rising from
    /// <see cref="BouldersAtFoot"/> at the face to 1 at <see cref="BoulderPeak"/>, then falling to none at
    /// the reach.
    /// </summary>
    private static float Sorting(float position) =>
        position < BoulderPeak
            ? BouldersAtFoot + (1f - BouldersAtFoot) * Math.Max(0f, position) / BoulderPeak
            : Math.Max(0f, (1f - position) / (1f - BoulderPeak));

    /// <summary>
    /// The height of big boulder standing on a column: the tallest of any centred within
    /// <see cref="TalusBoulders.MaxRadius"/> that reaches it, or 0. A centre is any talus column whose roll
    /// comes up, more often near the toe.
    /// </summary>
    private int BoulderHeightAt(TalusMap map, float density, int x, int z, int lx, int lz)
    {
        int height = 0;
        for (int dz = -TalusBoulders.MaxRadius; dz <= TalusBoulders.MaxRadius; dz++)
        {
            for (int dx = -TalusBoulders.MaxRadius; dx <= TalusBoulders.MaxRadius; dx++)
            {
                float position = map.PositionAt(lx + dx, lz + dz);
                if (float.IsNaN(position)) continue;

                int centreX = x + dx, centreZ = z + dz;
                float sorting = Sorting(position);
                if (PositionHash.Unit(centreX, centreZ, _seed, CentreSalt) >= BigBoulderRate * density * sorting * sorting) continue;

                int size = TalusBoulders.SizeFor(PositionHash.Unit(centreX, centreZ, _seed, SizeSalt));
                int here = TalusBoulders.HeightAt(size, -dx, -dz);
                if (here == 0) continue;

                // Roughen every column but the centre, keyed on the boulder too so overlapping ones differ.
                if ((dx | dz) != 0 && here > 1 &&
                    PositionHash.Unit(x, z, _seed, RoughSalt ^ PositionHash.Hash(centreX, centreZ, _seed, RoughSalt)) < BoulderRoughness)
                {
                    here--;
                }

                height = Math.Max(height, here);
            }
        }
        return height;
    }

    /// <summary>
    /// Turns a column's loose ground into gravel, top down, until something that is not soil, sand or
    /// gravel: the talus deposit is as deep as the weathered layer it buries. Bare rock at the very top is
    /// covered by turning its top block. True if anything changed.
    /// </summary>
    private bool CoverWithGravel(IServerChunk[] chunks, int lx, int lz, int topY, int gravelId)
    {
        for (int depth = 0; depth < MaxGravelDepth; depth++)
        {
            int y = topY - depth;
            if (y < 1) return depth > 0;

            int flat = (32 * (y % 32) + lz) * 32 + lx;
            IChunkBlocks data = chunks[y / 32].Data;
            Block block = _api.World.Blocks[data.GetBlockIdUnsafe(flat)];

            switch (block?.BlockMaterial)
            {
                case EnumBlockMaterial.Soil:
                case EnumBlockMaterial.Gravel:
                case EnumBlockMaterial.Sand:
                    data.SetBlockUnsafe(flat, gravelId);
                    continue;
                case EnumBlockMaterial.Stone when depth == 0:
                    data.SetBlockUnsafe(flat, gravelId);
                    return true;
                default:
                    return depth > 0;
            }
        }
        return true;
    }

    /// <summary>Whether a column's top block has a solid top face for something to rest on.</summary>
    private bool IsSolidTop(IServerChunk[] chunks, int lx, int lz, int topY)
    {
        if (topY < 1 || topY >= _mapHeight) return false;
        int flat = (32 * (topY % 32) + lz) * 32 + lx;
        Block block = _api.World.Blocks[chunks[topY / 32].Data.GetBlockIdUnsafe(flat)];
        return block != null && block.SideSolid[BlockFacing.indexUP];
    }

    /// <summary>
    /// Stacks <paramref name="height"/> blocks on a column, from the block above its top, stopping at the
    /// first place that is not open air (a plant there is cleared, water or anything solid stops it).
    /// Returns the new top, or <paramref name="topY"/> if nothing went down.
    /// </summary>
    private int Stack(IServerChunk[] chunks, int lx, int lz, int topY, int height, int blockId)
    {
        int placed = topY;
        for (int i = 1; i <= height; i++)
        {
            int y = topY + i;
            if (y >= _mapHeight - 1) break;

            int flat = (32 * (y % 32) + lz) * 32 + lx;
            IChunkBlocks data = chunks[y / 32].Data;
            if (data.GetFluid(flat) != 0) break;

            int existing = data.GetBlockIdUnsafe(flat);
            if (existing != 0 && _api.World.Blocks[existing]?.BlockMaterial != EnumBlockMaterial.Plant) break;

            data.SetBlockUnsafe(flat, blockId);
            placed = y;
        }
        return placed;
    }

    /// <summary>Removes the plant vanilla's block layers left standing on a column turned to gravel.</summary>
    private void ClearPlantAbove(IServerChunk[] chunks, int lx, int lz, int topY)
    {
        int y = topY + 1;
        if (y >= _mapHeight) return;

        int flat = (32 * (y % 32) + lz) * 32 + lx;
        IChunkBlocks data = chunks[y / 32].Data;
        if (_api.World.Blocks[data.GetBlockIdUnsafe(flat)]?.BlockMaterial == EnumBlockMaterial.Plant)
            data.SetBlockUnsafe(flat, 0);
    }
}
