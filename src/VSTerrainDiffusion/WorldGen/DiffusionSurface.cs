using System;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Corrects the places where Vintage Story's surface layers disagree with the landscape the model
/// produced, after <c>GenBlockLayers</c> has had its say.
///
/// Vanilla decides the top block from temperature, rainfall and altitude, and has no notion of how
/// steep the ground is: a vertical cliff face gets the same eight blocks of soil as the meadow
/// above it, which is why mountains in an unmodified world look upholstered. It also has no notion
/// of permanent ice, only of snow that falls and melts. Both are things the model can answer -
/// slope from its heightmap, and whether the warmest month ever climbs above freezing from its
/// temperature seasonality - so those two cases are fixed up here and everything else is left to
/// vanilla. Where bare rock faces stand, the debris they shed is laid at their feet too: gravel,
/// loose stones and boulders on the talus below (<see cref="TalusMap"/>, <see cref="TalusDressing"/>).
/// </summary>
public sealed class DiffusionSurface
{
    /// <summary>The server.</summary>
    private readonly ICoreServerAPI _api;

    /// <summary>The world's terrain tiles: slope, climate and the model's height.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>The config's world generation section.</summary>
    private readonly WorldGenConfig _config;

    /// <summary>The glacier ice block, or 0 when the game has none.</summary>
    private readonly int _glacierIceId;

    /// <summary>Lays the gravel, stones and boulders on talus.</summary>
    private readonly TalusDressing _talus;

    /// <summary>Blocks of glacier ice capping ground that never thaws.</summary>
    private const int GlacierDepth = 3;

    /// <summary>Deepest a soil layer can be, so scouring a cliff never walks the whole column.</summary>
    private const int MaxSurfaceDepth = 12;

    /// <summary>
    /// Blocks below the model's surface the ground has to have been carved before its built slope
    /// counts. Only Rivers cuts the ground away from the model's, and a block or two is rounding.
    /// </summary>
    private const int CarvedBlocks = 2;

    /// <summary>A surface pass for one world.</summary>
    /// <param name="api">The server.</param>
    /// <param name="provider">The world's terrain tiles.</param>
    public DiffusionSurface(ICoreServerAPI api, TerrainDiffusionProvider provider)
    {
        _api = api;
        _provider = provider;
        _config = DiffusionConfig.Instance.WorldGen;
        _glacierIceId = api.World.GetBlock(new AssetLocation("glacierice"))?.BlockId ?? 0;
        _talus = new TalusDressing(api);
    }

    /// <summary>Whether any fix is on, and so whether the pass is worth running (talus needs bare rock).</summary>
    public bool Enabled => _config.BareSlopeRock || (_config.GlacierIce && _glacierIceId != 0);

    /// <summary>
    /// Caps permanently frozen ground with glacier ice, strips soil off ground too steep to hold it and
    /// lays talus below it, column by column. Runs after vanilla's block layers.
    /// </summary>
    /// <param name="request">The chunk column.</param>
    public void OnChunkColumnGeneration(IChunkColumnGenerateRequest request)
    {
        IServerChunk[] chunks = request.Chunks;
        IMapChunk mapChunk = chunks[0].MapChunk;
        if (mapChunk == null) return;

        int baseX = request.ChunkX * 32;
        int baseZ = request.ChunkZ * 32;
        TerrainTile tile = null;

        // The model's slope knows nothing of the valleys Rivers carves out of it, so a canyon wall
        // hundreds of blocks deep reads as whatever hillside the model drew there. Inside a cut the
        // ground as built is measured too, from this chunk's heightmap and its four neighbours',
        // which the terrain pass has always finished before this one runs.
        Heights built = RiversCompat.Installed ? new Heights(_api, request.ChunkX, request.ChunkZ, mapChunk) : null;
        DiffusionWorldSettings settings = _provider.Settings;
        float blockSlopeToReal = settings.MetersPerBlockVertical / settings.MetersPerBlock;

        // Read once, so the whole column of chunks follows one rule even if the settings change mid-way.
        bool bareSlopeRock = _config.BareSlopeRock;
        BareSlopeRule bareSlope = _config.BareSlopeRule;
        TalusRule talusRule = _config.TalusRule;

        // Talus is mapped from the model's terrain around the chunk, wide enough to see every face that
        // can shed onto it; null when none can, which is most chunks.
        TalusMap talus = bareSlopeRock && _config.TalusGravel
            ? TalusMap.Build(_provider, request.ChunkX, request.ChunkZ, talusRule, bareSlope)
            : null;

        for (int lz = 0; lz < 32; lz++)
        {
            for (int lx = 0; lx < 32; lx++)
            {
                int flat = lz * 32 + lx;
                int surfaceY = mapChunk.RainHeightMap[flat];
                if (surfaceY <= 0 || surfaceY >= _api.WorldManager.MapSizeY - 1) continue;

                int blockX = baseX + lx, blockZ = baseZ + lz;
                _provider.GetTileAt(blockX, blockZ, ref tile);
                int index = tile.Index(
                    FloorMod(blockX - tile.BlockX, tile.Size),
                    FloorMod(blockZ - tile.BlockZ, tile.Size));

                if (tile.ElevationMeters[index] <= 0f) continue;

                Bioclim climate = tile.ClimateAt(index);

                if (_config.GlacierIce && _glacierIceId != 0 && climate.IsPermanentIce)
                {
                    Fill(chunks, lx, lz, surfaceY, GlacierDepth, _glacierIceId);
                    ClearPlantAbove(chunks, lx, lz, surfaceY);
                    continue;
                }

                float slope = tile.Slope[index];
                if (built != null && tile.SurfaceY[index] - built.At(lx, lz) >= CarvedBlocks)
                    slope = Math.Max(slope, built.SlopeAt(lx, lz) * blockSlopeToReal);

                int rockId = mapChunk.TopRockIdMap?[flat] ?? 0;
                if (rockId == 0) continue;

                if (bareSlopeRock && slope >= bareSlope.ThresholdFor(climate))
                {
                    if (ScourToRock(chunks, lx, lz, surfaceY, rockId)) ClearPlantAbove(chunks, lx, lz, surfaceY);
                }
                else if (talus != null)
                {
                    _talus.Dress(chunks, mapChunk, talus, talusRule.StoneDensity,
                        request.ChunkX, request.ChunkZ, lx, lz, surfaceY, rockId);
                }
            }
        }
    }

    /// <summary>
    /// Strips the loose surface layers off a column and leaves the bedrock showing. Only soil,
    /// gravel and sand are removed - anything else there is something a later pass placed
    /// deliberately, or the rock itself. True if the top block was stripped.
    /// </summary>
    private bool ScourToRock(IServerChunk[] chunks, int lx, int lz, int topY, int rockId)
    {
        for (int depth = 0; depth < MaxSurfaceDepth; depth++)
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
                    data.SetBlockUnsafe(flat, rockId);
                    continue;
                default:
                    return depth > 0;
            }
        }
        return true;
    }

    /// <summary>
    /// Removes the tall grass vanilla's block layers planted on the soil just replaced. It goes one
    /// block above the rain heightmap, which is left at the soil, so stripping from the heightmap
    /// down leaves it standing on bare rock or ice. Plants are all that pass places up there.
    /// </summary>
    private void ClearPlantAbove(IServerChunk[] chunks, int lx, int lz, int topY)
    {
        int y = topY + 1;
        if (y >= _api.WorldManager.MapSizeY) return;

        int flat = (32 * (y % 32) + lz) * 32 + lx;
        IChunkBlocks data = chunks[y / 32].Data;
        if (_api.World.Blocks[data.GetBlockIdUnsafe(flat)]?.BlockMaterial == EnumBlockMaterial.Plant)
            data.SetBlockUnsafe(flat, 0);
    }

    /// <summary>
    /// Replaces every block that is not air in the top <paramref name="depth"/> of a column with
    /// <paramref name="blockId"/>, clearing any fluid there.
    /// </summary>
    /// <param name="chunks">The chunk column.</param>
    /// <param name="lx">Column X within the chunk.</param>
    /// <param name="lz">Column Z within the chunk.</param>
    /// <param name="topY">The column's surface.</param>
    /// <param name="depth">Blocks to replace.</param>
    /// <param name="blockId">The block to place.</param>
    private static void Fill(IServerChunk[] chunks, int lx, int lz, int topY, int depth, int blockId)
    {
        for (int i = 0; i < depth; i++)
        {
            int y = topY - i;
            if (y < 1) return;

            int flat = (32 * (y % 32) + lz) * 32 + lx;
            IChunkBlocks data = chunks[y / 32].Data;
            if (data.GetBlockIdUnsafe(flat) == 0) continue;

            data.SetBlockUnsafe(flat, blockId);
            data.SetFluid(flat, 0);
        }
    }

    /// <summary>
    /// Ground heights as built around one chunk: its own heightmap and, across each edge, the
    /// neighbour's. A neighbour that is missing or has no terrain yet leaves that side to a one-sided
    /// difference.
    /// </summary>
    private sealed class Heights
    {
        /// <summary>This chunk's terrain height map.</summary>
        private readonly ushort[] _self;

        /// <summary>The west neighbour's, or null when unknown.</summary>
        private readonly ushort[] _west;

        /// <summary>The east neighbour's, or null when unknown.</summary>
        private readonly ushort[] _east;

        /// <summary>The north neighbour's, or null when unknown.</summary>
        private readonly ushort[] _north;

        /// <summary>The south neighbour's, or null when unknown.</summary>
        private readonly ushort[] _south;

        /// <summary>Reads the height maps around a chunk.</summary>
        /// <param name="api">The server.</param>
        /// <param name="chunkX">The chunk's X.</param>
        /// <param name="chunkZ">The chunk's Z.</param>
        /// <param name="self">The chunk's own map chunk.</param>
        public Heights(ICoreServerAPI api, int chunkX, int chunkZ, IMapChunk self)
        {
            _self = self.WorldGenTerrainHeightMap;
            _west = Map(api, chunkX - 1, chunkZ);
            _east = Map(api, chunkX + 1, chunkZ);
            _north = Map(api, chunkX, chunkZ - 1);
            _south = Map(api, chunkX, chunkZ + 1);
        }

        /// <summary>A chunk's terrain height map, or null when it is not loaded.</summary>
        private static ushort[] Map(ICoreServerAPI api, int chunkX, int chunkZ) =>
            api.WorldManager.GetMapChunk(chunkX, chunkZ)?.WorldGenTerrainHeightMap;

        /// <summary>The ground height of a column of this chunk.</summary>
        public int At(int lx, int lz) => _self[lz * 32 + lx];

        /// <summary>Height at a column up to a chunk outside this one along one axis, or -1 where unknown.</summary>
        private int Around(int lx, int lz)
        {
            ushort[] map = lx < 0 ? _west : lx > 31 ? _east : lz < 0 ? _north : lz > 31 ? _south : _self;
            if (map == null) return -1;
            int h = map[((lz + 32) % 32) * 32 + (lx + 32) % 32];
            return h > 0 ? h : -1;
        }

        /// <summary>
        /// Blocks either side the built slope is measured across. Ground is whole blocks, so gentle
        /// ground is flat runs joined by one-block steps, and measured from its next-door columns a
        /// step reads 0.5, or 0.71 where it runs diagonally - steeper than an arid threshold - which
        /// laid a line of bare stone along every step of a shallow desert river bank. Across three a
        /// lone step reads 0.17, or 0.24 diagonally, while a wall of many blocks still reads as steep
        /// as it is.
        /// </summary>
        private const int Baseline = 3;

        /// <summary>Rise over run, in blocks, across <see cref="Baseline"/> either side where both are known.</summary>
        public float SlopeAt(int lx, int lz)
        {
            float centre = At(lx, lz);
            return MathF.Sqrt(Square(Gradient(Around(lx - Baseline, lz), centre, Around(lx + Baseline, lz))) +
                              Square(Gradient(Around(lx, lz - Baseline), centre, Around(lx, lz + Baseline))));
        }

        /// <summary>
        /// Rise over run between the two sides, or one side and the centre when the other is unknown, or 0.
        /// </summary>
        private static float Gradient(int before, float centre, int after) =>
            before >= 0 && after >= 0 ? (after - before) / (2f * Baseline)
            : after >= 0 ? (after - centre) / Baseline
            : before >= 0 ? (centre - before) / Baseline
            : 0f;

        /// <summary>v².</summary>
        private static float Square(float v) => v * v;
    }
}
