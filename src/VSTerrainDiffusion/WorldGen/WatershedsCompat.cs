using System;
using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods.NoObf;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Makes Algernon's Watersheds generate its rivers on the diffusion model's landscape instead of
/// its own.
///
/// Watersheds is a second terrain generator: it disables vanilla <c>GenTerra</c> outright and fills
/// every chunk column itself, so the two mods cannot simply be layered. Left alone they produce a
/// world that is the union of both terrains with only Watersheds' heightmaps recorded, which buries
/// the surface block layers under whatever diffusion rock stands above them.
///
/// Rather than evict it, this hands it our heights. The rule is that Watersheds must never learn
/// the height of its own terrain, because a single answer coming from the wrong landscape is enough
/// to put a stream's water somewhere its bed is not. It asks in five places, and all five are
/// answered from the model:
///
/// <list type="bullet">
/// <item><c>GenTerraSampler.SampleHeightWithContextCore</c> - the sole height source for the
/// watershed analysis: flow accumulation, drainage basins, stream routing and erosion. Answering it
/// from the model is what puts rivers in the valleys that are really there.</item>
/// <item><c>GetPreWatershedsBlockColumnHeight</c> and <c>GetPostErosionBlockColumnHeight</c> - the
/// ground height a stream's own longitudinal profile is laid out against, so its bed follows the
/// modelled valley floor downhill instead of some other terrain's.</item>
/// <item><c>CalculateColumnHeightWithStreamEffects</c> - the ground height *after* the stream has
/// cut into it, which is what decides where the water surface and the banks go. This one keeps the
/// carve depth Watersheds computed for the column.</item>
/// <item><c>GenerateWorldGenTerrainForColumn</c> - which blocks of one column are solid, i.e. the
/// terrain that actually gets built, with the same carve depth applied the same way.</item>
/// </list>
///
/// The last two use one expression between them, and that is the whole point: the bed the water sits
/// in and the bed the ground is built to are the same number. Getting that wrong is not subtle -
/// water strands itself in the air at a stream's head where the other terrain stood higher, and the
/// channel below runs dry with pools where the two happened to cross.
///
/// One thing is deliberately dropped: Watersheds' ridge and gully erosion filter. It exists to cut
/// valley detail into fractal noise, the model's landscape already has erosion in it, and it is
/// computed privately inside two of the five answers above - so keeping it would reintroduce
/// exactly the disagreement this is here to remove.
///
/// Everything else in Watersheds - stream water, banks, rapids, groundwater, its block layer pass -
/// then runs unchanged on terrain it believes it made, and this mod's own terrain handler stays out
/// of the world entirely.
///
/// <para><b>When Watersheds' streams are drawn into the model</b> (the world's base model reads rivers,
/// and <see cref="WatershedsRiverSource"/> is one of its river input sources), the model's terrain waits
/// on Watersheds' streams, so Watersheds can no longer route over that terrain. The answers then split by
/// what is asking:</para>
/// <list type="bullet">
/// <item><b>Building the stream network</b> - the sampler, and the pre-Watersheds and post-erosion heights,
/// which Watersheds asks only while routing and laying out streams - is answered from the
/// <see cref="RoutingSurface"/>, the roughened coarse map that exists before any terrain does.</item>
/// <item><b>Building a chunk</b> - the carved height and the column's solidity - is answered from the
/// model, with the stream's carve cut into it, and brought down further to the stream's beds where the
/// model stands above them, in walls of bounded slope (<see cref="WatershedsBedValleys"/>); never raised.
/// The model was told the bed's level, but a bed is narrower than its pixels, so its valley floor has no bed
/// in it: the cut puts one there, its own depth below its banks, and the valley walls keep it on the profile
/// Watersheds laid out where the model did not get down to it (see <see cref="CarvedSurfaceAt"/>).</item>
/// </list>
///
/// <para><b>Rivers' valleys.</b> With Rivers installed, Watersheds takes it in. It cuts Rivers' channels
/// itself, between fixed heights around sea level, where Rivers keeps its water, and it brings its own
/// terrain down into Rivers' valleys in all five of the answers above, by blending each column's landforms
/// towards Rivers' sea-level river landform the nearer the river is. This mod gives those answers instead,
/// so it brings the ground down itself, with Rivers' own valley curve (<see cref="RiversCompat.ValleyHeightAt"/>,
/// the same one this mod uses without Watersheds): the model's ground for building a chunk, and the routing
/// surface (or the model's ground) for building the network, so Watersheds' tributaries come down into the
/// valley too. Without it, a channel through high ground is a sheer trench down to sea level.</para>
///
/// This reaches into a closed mod's private methods, so it is written to fail loudly and safely: if
/// any of them cannot be found the caller is told, and the sane thing to do then is to leave the
/// world to Watersheds rather than generate a broken one.
/// </summary>
public static class WatershedsCompat
{
    /// <summary>Watersheds' mod ID.</summary>
    public const string WatershedsModId = "watersheds";

    /// <summary>Watersheds' terrain generator, by full name.</summary>
    private const string GenTerraTypeName = "Watersheds.WorldGen.Terrain.WatershedsGenTerra";

    /// <summary>Watersheds' height sampler, by full name.</summary>
    private const string SamplerTypeName = "Watersheds.WorldGen.Terrain.GenTerraSampler";

    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = DiffusionPaths.ModId + ".watersheds";

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The server, while installed.</summary>
    private static ICoreServerAPI _api;

    /// <summary>The world's terrain, which answers every height query.</summary>
    private static TerrainDiffusionProvider _provider;

    /// <summary>
    /// The surface Watersheds' network is routed over while its streams are drawn into the model, or null
    /// when it routes over the model's terrain itself (see the class remarks).
    /// </summary>
    private static RoutingSurface _routing;

    /// <summary>
    /// How high the ground may stand around the streams' beds while they are drawn into the model, or null
    /// while Watersheds routes over the model's terrain itself.
    /// </summary>
    private static WatershedsBedValleys _valleys;

    /// <summary>Highest Y a column's ground may reach: two below the world ceiling.</summary>
    private static int _maxTerrainY;

    /// <summary>The fresh water block, which a column above sea level is told to hold.</summary>
    private static int _freshWaterId;

    /// <summary>The salt water block, which a column the model put below sea level is told to hold.</summary>
    private static int _saltWaterId;

    /// <summary>
    /// Sets one column's water block in Watersheds' <c>columnResults</c> scratch array, in place, and returns
    /// the column's solidity bits for the caller to fill.
    /// </summary>
    /// <param name="genTerra">Watersheds' terrain generator, which owns the array.</param>
    /// <param name="columnIndex">The column's index within its chunk, <c>z * 32 + x</c>.</param>
    /// <param name="waterBlockId">The water block the column holds.</param>
    private delegate BitArray ColumnWriter(object genTerra, int columnIndex, int waterBlockId);

    /// <summary>
    /// Writes a column result (<see cref="CompileColumnWriter"/>). Compiled rather than reflected: it runs
    /// for every column of every chunk on the chunk thread, and reflection boxed the result struct out of
    /// the array and copied it back each time (profile 2026-12-19).
    /// </summary>
    private static ColumnWriter _writeColumn;

    /// <summary>Reads X and Z off a boxed <c>WorldMapCoordinate</c>, whose type we cannot name.</summary>
    private static Func<object, int> _coordinateX;

    /// <summary>See <see cref="_coordinateX"/>.</summary>
    private static Func<object, int> _coordinateZ;

    /// <summary>
    /// Position of <c>heightDisplacementFromStream</c> in the argument list of
    /// <c>CalculateColumnHeightWithStreamEffects</c>, resolved by name rather than assumed.
    /// </summary>
    private static int _streamDisplacementArgIndex;


    /// <summary>
    /// Which chunk column Watersheds is generating. Its per-column work runs on
    /// <see cref="System.Threading.Tasks.Parallel"/> workers that know only their index within the
    /// chunk, so the coordinates have to come from the call that started them. An
    /// <see cref="AsyncLocal{T}"/> rather than a static because the execution context flows into
    /// those workers, which keeps this correct even if the game ever generates two columns at once.
    /// </summary>
    private static readonly AsyncLocal<ChunkRef> CurrentChunk = new();

    /// <summary>Reused per worker thread, so a chunk's 1024 columns share one tile lookup.</summary>
    [ThreadStatic]
    private static TerrainTile _tile;

    /// <summary>A chunk column's coordinates, boxed so <see cref="CurrentChunk"/> can carry them.</summary>
    private sealed class ChunkRef
    {
        /// <summary>Chunk X.</summary>
        public int X;

        /// <summary>Chunk Z.</summary>
        public int Z;
    }

    /// <summary>True when Watersheds is present and this world therefore needs the handover.</summary>
    public static bool IsPresent(ICoreServerAPI api) => api.ModLoader.IsModEnabled(WatershedsModId);

    /// <summary>Whether the patches are currently in place.</summary>
    public static bool Installed { get; private set; }

    /// <summary>Whether Watersheds' network is routed over the <see cref="RoutingSurface"/> rather than the model's terrain.</summary>
    public static bool RoutesOnCoarseMap => _routing != null;

    /// <summary>The installed Watersheds' config as it is running, as JSON, or null when it cannot be read.</summary>
    public static string ConfigJson()
    {
        try
        {
            Type access = AccessTools.TypeByName("Watersheds.Config.WatershedsConfigAccess");
            object config = access == null ? null : AccessTools.Property(access, "InstanceOrNull")?.GetValue(null);
            return config == null ? null : Newtonsoft.Json.JsonConvert.SerializeObject(config);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Points Watersheds at the diffusion heightmap. Returns false with a reason when its terrain
    /// generator is not shaped the way this expects, which happens when it updates; nothing is
    /// patched in that case.
    /// </summary>
    /// <param name="api">The server.</param>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="routing">
    /// The surface to route Watersheds' network over while its streams are drawn into the model, or null to
    /// route it over the model's terrain (see the class remarks).
    /// </param>
    /// <param name="valleys">
    /// How high the ground may stand around the streams' beds, with <paramref name="routing"/>; null with it.
    /// </param>
    /// <param name="failure">Why it could not be installed.</param>
    internal static bool TryInstall(ICoreServerAPI api, TerrainDiffusionProvider provider, RoutingSurface routing,
                                  WatershedsBedValleys valleys, out string failure)
    {
        Uninstall();

        _api = api;
        _provider = provider;
        _routing = routing;
        _valleys = routing == null ? null : valleys;
        _maxTerrainY = api.WorldManager.MapSizeY - 2;

        GlobalConfig globalConfig = GlobalConfig.GetInstance(api);
        _freshWaterId = globalConfig.waterBlockId;
        _saltWaterId = globalConfig.saltWaterBlockId;

        Type genTerra = FindType(GenTerraTypeName, "WatershedsGenTerra");
        Type sampler = FindType(SamplerTypeName, "GenTerraSampler");
        if (genTerra == null || sampler == null)
        {
            failure = "its terrain generator classes could not be found";
            return false;
        }

        MethodInfo chunk = AccessTools.Method(genTerra, "Generate");
        MethodInfo column = AccessTools.Method(genTerra, "GenerateWorldGenTerrainForColumn");
        MethodInfo sample = AccessTools.Method(sampler, "SampleHeightWithContextCore");
        MethodInfo preWatersheds = AccessTools.Method(genTerra, "GetPreWatershedsBlockColumnHeight");
        MethodInfo postErosion = AccessTools.Method(genTerra, "GetPostErosionBlockColumnHeight");
        MethodInfo postStream = AccessTools.Method(genTerra, "CalculateColumnHeightWithStreamEffects");

        if (chunk == null || column == null || sample == null
            || preWatersheds == null || postErosion == null || postStream == null)
        {
            failure = "its terrain generator no longer has the methods this mod answers heights through";
            return false;
        }

        if (!ResolveColumnBuffer(genTerra) || !ResolveCoordinateAccessors(postStream)
            || !TryFindArgument(postStream, "heightDisplacementFromStream", typeof(float), out _streamDisplacementArgIndex)
            // Bound by name in BeforeSample, so it has to be there to be bound.
            || !TryFindArgument(sample, "ignoreRivers", typeof(bool), out _)
            || !TakesSameCoordinate(postStream, preWatersheds, postErosion))
        {
            failure = "its terrain generator does not carry heights and columns the way this mod writes them";
            return false;
        }

        try
        {
            _harmony = new Harmony(HarmonyId);
            Patch(chunk, nameof(BeforeChunk));
            Patch(column, nameof(BeforeColumn));
            Patch(sample, nameof(BeforeSample));
            Patch(preWatersheds, nameof(BeforeGroundHeight));
            Patch(postErosion, nameof(BeforeGroundHeight));
            Patch(postStream, nameof(BeforeCarvedGroundHeight));
        }
        catch (Exception e)
        {
            Uninstall();
            failure = "its terrain generator could not be patched: " + e.Message;
            return false;
        }

        Installed = true;
        failure = null;
        return true;
    }

    /// <summary>
    /// Prefixes <paramref name="target"/> with this class's method <paramref name="prefixName"/>.
    /// </summary>
    private static void Patch(MethodInfo target, string prefixName)
    {
        _harmony.Patch(target, prefix: new HarmonyMethod(
            AccessTools.Method(typeof(WatershedsCompat), prefixName)));
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        try
        {
            _harmony?.UnpatchAll(HarmonyId);
        }
        catch (Exception e)
        {
            _api?.Logger.Warning("[{0}] Could not remove the Watersheds patches: {1}",
                DiffusionPaths.ModId, e.Message);
        }

        _harmony = null;
        _routing = null;
        _valleys = null;
        Installed = false;
    }

    // ---------------------------------------------------------------- the answers

    /// <summary>The model's ground height at a column, before anything is cut into it.</summary>
    private static int SurfaceAt(int worldX, int worldZ)
    {
        TerrainTile tile = _provider.GetTileAt(worldX, worldZ, ref _tile);
        int index = tile.Index(worldX - tile.BlockX, worldZ - tile.BlockZ);
        return GameMath.Clamp(tile.SurfaceY[index], 1, _maxTerrainY);
    }

    /// <summary>
    /// The model's ground at a column brought down into Rivers' valley, where one runs: the ground Watersheds'
    /// own terrain would have had before any stream cut it, since Watersheds shapes Rivers' valleys into all
    /// its terrain (see the class remarks).
    /// </summary>
    private static int GroundAt(int worldX, int worldZ)
    {
        TerrainTile tile = _provider.GetTileAt(worldX, worldZ, ref _tile);
        double ground = _provider.ModelSurfaceY(tile, tile.Index(worldX - tile.BlockX, worldZ - tile.BlockZ));
        return GameMath.Clamp(IntoRiversValley(Math.Min(ground, _maxTerrainY), worldX, worldZ), 1, _maxTerrainY);
    }

    /// <summary>
    /// The height Watersheds' stream network is built against: the routing surface while its streams are
    /// drawn into the model, else the model's own ground (see the class remarks); either brought down into
    /// Rivers' valleys unless Watersheds asks without them.
    /// </summary>
    /// <param name="worldX">Column X.</param>
    /// <param name="worldZ">Column Z.</param>
    /// <param name="riverValleys">
    /// False when Watersheds asks for the ground without Rivers' valleys, as its erosion slopes do.
    /// </param>
    private static int NetworkHeightAt(int worldX, int worldZ, bool riverValleys = true)
    {
        if (_routing == null) return riverValleys ? GroundAt(worldX, worldZ) : SurfaceAt(worldX, worldZ);

        int ground = riverValleys ? NetworkGroundY(_routing, worldX, worldZ) : _routing.BlockYAt(worldX, worldZ);
        return GameMath.Clamp(ground, 1, _maxTerrainY);
    }

    /// <summary>
    /// The routing surface at a column, brought down into Rivers' valley where one runs: the ground Watersheds'
    /// network is laid out against while its streams are drawn into the model. Shared with
    /// <see cref="WatershedsRiverSource"/>, which draws a stream's bed at this less its carve, so the level the
    /// model is told and the bed Watersheds lays are the same number.
    /// </summary>
    /// <param name="routing">The routing surface.</param>
    /// <param name="worldX">Column X.</param>
    /// <param name="worldZ">Column Z.</param>
    internal static int NetworkGroundY(RoutingSurface routing, int worldX, int worldZ) =>
        IntoRiversValley(routing.ExactBlockYAt(worldX, worldZ), worldX, worldZ);

    /// <summary>
    /// A ground height brought down into Rivers' valley at a column, as Watersheds' column builder and height
    /// sampler bring their own terrain down (<see cref="RiversCompat.ValleyHeightAt"/>), and cut to a whole
    /// block once that is done. Only cut without Rivers, outside its valleys, and at or below sea level.
    /// </summary>
    /// <param name="groundY">
    /// The ground, blocks, before it is cut to a whole block: lowering whole blocks and rounding again lays a
    /// lattice of one-block zigzags over gentle valley sides (see <see cref="RiversCompat.ValleyHeight"/>).
    /// </param>
    /// <param name="worldX">Column X.</param>
    /// <param name="worldZ">Column Z.</param>
    private static int IntoRiversValley(double groundY, int worldX, int worldZ) =>
        RiversCompat.CanShapeValleys
            ? RiversCompat.ValleyHeightAt(groundY, worldX, worldZ, _provider.Settings.SeaLevel)
            : (int)Math.Floor(groundY);

    /// <summary>
    /// The model's ground height with a stream cut into it.
    ///
    /// The displacement is in blocks and is subtracted: Watersheds adds it to the height distortion
    /// its landform threshold curve is sampled at, and that curve is sampled at
    /// <c>y + distortion</c>, so a positive distortion is ground pushed <em>down</em>. Vanilla uses
    /// the same convention - its geological upheaval term is never positive, because upheaval
    /// raises mountains.
    ///
    /// While the network is routed over the routing surface, the carve was worked out against that
    /// surface, not the model's ground, and the model has made a valley down to the bed's level it was told
    /// (<see cref="WatershedsRiverSource"/>), or near it. The column is the lower of two grounds:
    /// <list type="bullet">
    /// <item><b>The channel</b>: the carve cut into the model's own ground, as Watersheds cuts it into its own
    /// terrain. A bed a few blocks wide is far narrower than a model pixel (30 m, three blocks at the
    /// default scale), so the model's valley has a flat floor at about the bed's level, banks and all; only
    /// this puts the bed below its banks. Without it a stream whose floor the model laid at or under the told
    /// level had no bed at all, and Watersheds, finding its water level no higher than the ground, laid a
    /// sheet of water one block deep over the floor; a floor laid a little higher got a shallow bed. Never a
    /// lift: Watersheds' negative carve, which raises a valley's edges, is left out. Two parts of the carve
    /// are along the stream rather than across it - its deepening where the bed is steep and its envelope
    /// cut through rises (at most 3 blocks in Watersheds 7) - and the model's floor already followed them,
    /// so here they deepen the bed a second time, by a few blocks at most, which Watersheds' water fills
    /// as a pool.</item>
    /// <item><b>The valley ceiling</b> (<see cref="WatershedsBedValleys.CeilingAt"/>): the beds' own level
    /// on the beds, rising from them at a bounded slope. This is for where the model did not bring its valley
    /// down to the told level, or put it beside the bed: it keeps the bed on the profile Watersheds laid out,
    /// and brings the ground down to it in valley walls. It replaced a lowering to the stream's carved surface
    /// across Watersheds' whole stream zone, whose influence ends in a single block, so the lowering ended
    /// in a sheer wall as high as the model stood above the stream.</item>
    /// </list>
    /// Either way the bed sits its own depth below its banks wherever the model's floor fell.
    ///
    /// Both the ground and the routing surface are first brought down into Rivers' valleys, where Watersheds'
    /// own terrain would have had them (<see cref="GroundAt"/>, <see cref="NetworkGroundY"/>).
    /// </summary>
    /// <param name="worldX">Column X.</param>
    /// <param name="worldZ">Column Z.</param>
    /// <param name="streamDisplacement">Watersheds' carve here, blocks.</param>
    private static int CarvedSurfaceAt(int worldX, int worldZ, float streamDisplacement)
    {
        int ground = GroundAt(worldX, worldZ);
        if (_routing == null)
            return GameMath.Clamp(ground - (int)MathF.Round(streamDisplacement), 1, _maxTerrainY);

        float channel = ground - Math.Max(0f, streamDisplacement);
        float ceiling = _valleys?.CeilingAt(worldX, worldZ) ?? float.PositiveInfinity;
        return GameMath.Clamp((int)MathF.Round(Math.Min(channel, ceiling)), 1, _maxTerrainY);
    }

    /// <summary>Records which chunk column the per-column work below belongs to.</summary>
    private static void BeforeChunk(int chunkX, int chunkZ)
    {
        CurrentChunk.Value = new ChunkRef { X = chunkX, Z = chunkZ };

        // Which of the chunk's columns are the open sea's, worked out here once rather than by every one of
        // Watersheds' column workers racing to be first (BeforeColumn).
        _provider.OpenSea.For(_provider.GetTileAt(chunkX * 32, chunkZ * 32));
    }

    /// <summary>
    /// Fills one column's solidity from the model, keeping the stream carve Watersheds computed
    /// for it. This is the terrain that actually gets built, and it has to be the same expression
    /// <see cref="BeforeCarvedGroundHeight"/> answers with, or the water and its bed part company.
    /// </summary>
    private static bool BeforeColumn(
        object __instance,
        int chunkIndex2d,
        float heightDisplacementFromStream)
    {
        ChunkRef chunk = CurrentChunk.Value
            // Should not happen: Watersheds only reaches here from the call that sets it. Letting
            // its own terrain generate this column would put a column of its landscape in the
            // middle of ours, saved and indistinguishable from the rest.
            ?? throw DiffusionFailure.Fatal(
                "Algernon's Watersheds generated a terrain column with no chunk position, so the " +
                "model cannot say what belongs there. Update Watersheds, or this mod.");

        int worldX = chunk.X * 32 + chunkIndex2d % 32;
        int worldZ = chunk.Z * 32 + chunkIndex2d / 32;

        TerrainTile tile = _provider.GetTileAt(worldX, worldZ, ref _tile);
        int index = tile.Index(worldX - tile.BlockX, worldZ - tile.BlockZ);
        int surface = CarvedSurfaceAt(worldX, worldZ, heightDisplacementFromStream);

        // Salt where the water is the open sea's, fresh everywhere else (hollows below 0 m included),
        // which is the rule this mod's terrain generator uses too (OpenSea). Watersheds turns the
        // topmost block of a cold fresh column into lake ice on its way in, so that still happens.
        int waterBlockId = _provider.OpenSea.IsOpen(tile, index) ? _saltWaterId : _freshWaterId;

        BitArray solid = _writeColumn(__instance, chunkIndex2d, waterBlockId);
        solid.SetAll(false);
        for (int y = 1; y <= surface; y++) solid[y] = true;

        return false;
    }

    /// <summary>
    /// Answers the height question the whole watershed analysis is built on. Every slope, flow
    /// direction, drainage basin and erosion estimate in Watersheds comes through here, so this is
    /// what puts its rivers in the model's valleys rather than in its own noise's - or, while its
    /// streams are drawn into the model, on the routing surface the model then follows. Rivers' valleys are
    /// in it unless Watersheds asks without them (<paramref name="ignoreRivers"/>), as its own sampler does.
    /// </summary>
    private static bool BeforeSample(int worldX, int worldZ, bool ignoreRivers, ref int __result)
    {
        __result = NetworkHeightAt(worldX, worldZ, riverValleys: !ignoreRivers);
        return false;
    }

    /// <summary>
    /// Answers the uncut ground height at a column. Watersheds lays a stream's longitudinal profile
    /// out against this, so if it came from another landscape the bed would be cut to follow that
    /// one's gradient down a hillside shaped by ours. Watersheds asks it only while building its
    /// network, so while its streams are drawn into the model it is the routing surface's, like the
    /// sampler's.
    /// </summary>
    private static bool BeforeGroundHeight(object[] __args, ref int __result)
    {
        (int worldX, int worldZ) = Coordinate(__args);
        __result = NetworkHeightAt(worldX, worldZ);
        return false;
    }

    /// <summary>
    /// Answers the ground height once the stream has cut into it. This is where the water surface
    /// and the bank tops come from, and it deliberately returns exactly what
    /// <see cref="BeforeColumn"/> builds.
    /// </summary>
    private static bool BeforeCarvedGroundHeight(object[] __args, ref int __result)
    {
        (int worldX, int worldZ) = Coordinate(__args);
        var displacement = (float)__args[_streamDisplacementArgIndex];
        __result = CarvedSurfaceAt(worldX, worldZ, displacement);
        return false;
    }

    /// <summary>
    /// Reads the world coordinate out of a boxed height query argument. Letting the original method
    /// run instead would answer the query from Watersheds' own landscape, so there is no soft
    /// outcome here.
    /// </summary>
    private static (int X, int Z) Coordinate(object[] args)
    {
        object coordinate = args.Length > 0 ? args[0] : null;
        if (coordinate == null)
        {
            throw DiffusionFailure.Fatal(
                "Algernon's Watersheds asked for a ground height with no world coordinate. " +
                "Update Watersheds, or this mod.");
        }

        return (_coordinateX(coordinate), _coordinateZ(coordinate));
    }

    // ---------------------------------------------------------------- reflection

    /// <summary>Locates the per-column solidity buffer the terrain pass writes into.</summary>
    private static bool ResolveColumnBuffer(Type genTerra)
    {
        FieldInfo results = AccessTools.Field(genTerra, "columnResults");
        Type columnResult = results?.FieldType.GetElementType();
        FieldInfo solidities = columnResult == null ? null : AccessTools.Field(columnResult, "ColumnBlockSolidities");
        FieldInfo waterBlockId = columnResult == null ? null : AccessTools.Field(columnResult, "WaterBlockID");
        if (solidities?.FieldType != typeof(BitArray) || waterBlockId?.FieldType != typeof(int)) return false;

        _writeColumn = CompileColumnWriter(results, solidities, waterBlockId);
        return true;
    }

    /// <summary>
    /// Compiles <see cref="ColumnWriter"/>: <c>ref var result = ref genTerra.columnResults[index];
    /// result.WaterBlockID = waterBlockId; return result.ColumnBlockSolidities;</c>, on the array element
    /// itself (its address, for the struct Watersheds 7 uses; the reference, were it ever a class).
    /// </summary>
    private static ColumnWriter CompileColumnWriter(FieldInfo results, FieldInfo solidities, FieldInfo waterBlockId)
    {
        Type element = results.FieldType.GetElementType()!;
        var method = new DynamicMethod("WriteWatershedsColumn", typeof(BitArray),
            new[] { typeof(object), typeof(int), typeof(int) }, typeof(WatershedsCompat).Module, skipVisibility: true);
        ILGenerator il = method.GetILGenerator();
        if (results.IsStatic)
        {
            il.Emit(OpCodes.Ldsfld, results);
        }
        else
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, results.DeclaringType!);
            il.Emit(OpCodes.Ldfld, results);
        }
        il.Emit(OpCodes.Ldarg_1);
        if (element.IsValueType) il.Emit(OpCodes.Ldelema, element);
        else il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, waterBlockId);
        il.Emit(OpCodes.Ldfld, solidities);
        il.Emit(OpCodes.Ret);
        return (ColumnWriter)method.CreateDelegate(typeof(ColumnWriter));
    }

    /// <summary>
    /// Builds readers for the world coordinate struct Watersheds passes its height queries. Its
    /// type lives in that assembly, so a patch method cannot name it and the argument arrives
    /// boxed; X and Z come off it by reflection instead.
    /// </summary>
    private static bool ResolveCoordinateAccessors(MethodInfo heightQuery)
    {
        ParameterInfo[] parameters = heightQuery.GetParameters();
        if (parameters.Length == 0) return false;

        Type coordinate = parameters[0].ParameterType;
        _coordinateX = MemberReader(coordinate, "X");
        _coordinateZ = MemberReader(coordinate, "Z");
        return _coordinateX != null && _coordinateZ != null;
    }

    /// <summary>
    /// Reads an int property or field by name off an instance of <paramref name="type"/>, or null when it has
    /// neither.
    /// </summary>
    private static Func<object, int> MemberReader(Type type, string name)
    {
        PropertyInfo property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        if (property?.PropertyType == typeof(int) && property.CanRead)
        {
            return instance => (int)property.GetValue(instance);
        }

        FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public);
        if (field?.FieldType == typeof(int))
        {
            return instance => (int)field.GetValue(instance);
        }

        return null;
    }

    /// <summary>
    /// Every height query has to take the same world coordinate type in the same position, because
    /// one pair of readers is used for all of them.
    /// </summary>
    private static bool TakesSameCoordinate(MethodInfo reference, params MethodInfo[] others)
    {
        Type coordinate = reference.GetParameters()[0].ParameterType;
        foreach (MethodInfo other in others)
        {
            ParameterInfo[] parameters = other.GetParameters();
            if (parameters.Length == 0 || parameters[0].ParameterType != coordinate) return false;
        }

        return true;
    }

    /// <summary>Finds an argument of a Watersheds method by name and type; false when it is gone.</summary>
    /// <param name="method">The method, e.g. <c>CalculateColumnHeightWithStreamEffects</c>.</param>
    /// <param name="name">The argument's name.</param>
    /// <param name="type">The argument's type.</param>
    /// <param name="index">Its position.</param>
    private static bool TryFindArgument(MethodInfo method, string name, Type type, out int index)
    {
        ParameterInfo[] parameters = method.GetParameters();
        for (index = 0; index < parameters.Length; index++)
        {
            if (parameters[index].Name == name && parameters[index].ParameterType == type) return true;
        }

        index = -1;
        return false;
    }

    /// <summary>
    /// Resolves a type by full name, falling back to a scan by simple name so that a namespace
    /// rename in Watersheds is survivable.
    /// </summary>
    private static Type FindType(string fullName, string simpleName)
    {
        Type type = AccessTools.TypeByName(fullName);
        if (type != null) return type;

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != "Watersheds") continue;

            foreach (Type candidate in assembly.GetTypes())
            {
                if (candidate.Name == simpleName) return candidate;
            }
        }

        return null;
    }
}
