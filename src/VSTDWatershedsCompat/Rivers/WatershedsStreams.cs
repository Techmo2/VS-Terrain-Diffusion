using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Server;
using ICoreAPI = Vintagestory.API.Common.ICoreAPI;
using VSTDWatershedsCompat.Terrain;
using VSTDWatershedsCompat.Scheduling;

namespace VSTDWatershedsCompat.Rivers;

/// <summary>
/// Reads Algernon's Watersheds' streams at a block column, asking what its own terrain pass asks of each column
/// (<c>TerrainGenerationLib.CalculateStreamInfluenceForCoordinate</c>) over the same scales (small, large and, when
/// enabled, massive), so what is drawn for the model is what Watersheds later carves.
///
/// <para>Watersheds is not a build dependency: everything is resolved by name against 7.x (built against 7.0.6) and
/// compiled into direct calls once. <see cref="TryBind"/> reports what is missing when Watersheds changes shape; the
/// caller then leaves its streams out of the model. Calls read Watersheds' generator and stream noise afresh each
/// time, following rebuilds (<c>/wgen regen</c>).</para>
///
/// <para><b>Pauses.</b> While world generation is paused (pause menu, autosave waiting for the chunk thread, chunk
/// peek, <c>/wgen regen</c>), Watersheds stops advancing chunks for threads not building a chunk column, returning an
/// unrouted chunk or throwing (<c>WorldgenPauseCoordination.ShouldBailForPause</c>). Drawing is chunk generation's
/// work, since chunks are built from it, so its threads carry Watersheds' mark (<see cref="AsColumnWork"/>) and their
/// chunks advance through pauses.</para>
///
/// <para><b>Given-up chunks</b> (a work unit failing three times) come back null, like chunks outside the world. Read
/// as "no streams", the tile would be stored without them for good, while a later run might draw them. A null chunk
/// inside the world therefore throws (<see cref="Chunks"/>); during server shutdown it is a cancellation.</para>
///
/// <para>Coordinates: a large chunk is 2 x 2 small ones (32 blocks each), a massive one 2 x 2 large ones, by
/// truncating division (<c>SmallChunkMapCoordinate.ToLargeChunkCoordinate</c>); world coordinates are never
/// negative, so that is plain halving.</para>
/// </summary>
internal sealed class WatershedsStreams
{
    /// <summary>What a column's streams do there, as far as drawing them goes.</summary>
    /// <param name="Influence">How strongly the strongest stream shapes the column, 0 to 1.</param>
    /// <param name="Displacement">How far its carve lowers the ground there, blocks.</param>
    /// <param name="BedAlpha">How much the column is the stream's bed (where its water runs), 0 to 1.</param>
    internal readonly record struct Sample(float Influence, float Displacement, float BedAlpha);

    /// <summary>Advances a small chunk as far as its streams need and returns it (null outside the world).</summary>
    private readonly Func<int, int, object> _smallChunk;

    /// <summary>The same for a large chunk.</summary>
    private readonly Func<int, int, object> _largeChunk;

    /// <summary>The same for a massive chunk; null when massive streams are off.</summary>
    private readonly Func<int, int, object> _massiveChunk;

    /// <summary>Whether a small chunk has streams influencing it.</summary>
    private readonly Func<object, bool> _smallInfluenced;

    /// <summary>Whether a large chunk has streams influencing it.</summary>
    private readonly Func<object, bool> _largeInfluenced;

    /// <summary>Whether a massive chunk has streams influencing it; null when massive streams are off.</summary>
    private readonly Func<object, bool> _massiveInfluenced;

    /// <summary>A column's streams, given its three chunks.</summary>
    private readonly Func<int, int, object, object, object, Sample> _sample;

    /// <summary>
    /// Watersheds' mark for "this thread is building a chunk column", set and cleared (the prefix and
    /// finaliser it puts on the game's <c>runGenerators</c>); null when it cannot be found.
    /// </summary>
    private readonly Action _beginColumnWork, _endColumnWork;

    /// <summary>Small chunks (32 blocks) across the world on X and Z: Watersheds' chunks inside it.</summary>
    private readonly int _smallChunksX, _smallChunksZ;

    /// <summary>Whether the server is stopping, when Watersheds hands back null for every chunk.</summary>
    private readonly Func<bool> _stopping;

    /// <summary>The installed Watersheds' version.</summary>
    public readonly string Version;

    /// <summary>Holds the compiled calls.</summary>
    private WatershedsStreams(Func<int, int, object> smallChunk, Func<int, int, object> largeChunk,
                              Func<int, int, object> massiveChunk, Func<object, bool> smallInfluenced,
                              Func<object, bool> largeInfluenced, Func<object, bool> massiveInfluenced,
                              Func<int, int, object, object, object, Sample> sample,
                              (Action Begin, Action End)? columnWork, (int X, int Z) smallChunks,
                              Func<bool> stopping, string version)
    {
        (_smallChunksX, _smallChunksZ) = smallChunks;
        _stopping = stopping;
        _beginColumnWork = columnWork?.Begin;
        _endColumnWork = columnWork?.End;
        _smallChunk = smallChunk;
        _largeChunk = largeChunk;
        _massiveChunk = massiveChunk;
        _smallInfluenced = smallInfluenced;
        _largeInfluenced = largeInfluenced;
        _massiveInfluenced = massiveInfluenced;
        _sample = sample;
        Version = version;
    }

    /// <summary>
    /// A small chunk's three chunks, advanced as far as Watersheds goes for the chunks it builds
    /// (<c>Ensure*ChunkToCeiling</c>), and whether any stream influences it. This is where Watersheds does
    /// its routing work, on its own threads, asking the ground's heights through
    /// <see cref="WatershedsCompat"/>.
    /// </summary>
    /// <param name="chunkX">Small chunk X (32 blocks).</param>
    /// <param name="chunkZ">Small chunk Z.</param>
    /// <returns>The three chunks (null outside the world, or massive streams off) and whether streams reach the small one.</returns>
    /// <exception cref="InvalidOperationException">Watersheds gave up on one of the chunks.</exception>
    /// <exception cref="OperationCanceledException">The server is stopping.</exception>
    public (object Small, object Large, object Massive, bool Influenced) Chunks(int chunkX, int chunkZ)
    {
        // In the order Watersheds' own terrain pass advances them (SetupStreamInfluence).
        object massive = _massiveChunk == null ? null : Required(_massiveChunk(chunkX / 4, chunkZ / 4), "massive", chunkX / 4, chunkZ / 4, 4);
        object small = Required(_smallChunk(chunkX, chunkZ), "small", chunkX, chunkZ, 1);
        object large = Required(_largeChunk(chunkX / 2, chunkZ / 2), "large", chunkX / 2, chunkZ / 2, 2);
        bool influenced = (small != null && _smallInfluenced(small))
                          || (large != null && _largeInfluenced(large))
                          || (massive != null && _massiveInfluenced(massive));
        return (small, large, massive, influenced);
    }

    /// <summary>
    /// <paramref name="chunk"/>, which Watersheds returned for the chunk at (<paramref name="x"/>,
    /// <paramref name="z"/>) of a scale <paramref name="smallPerAxis"/> small chunks across: null only when that
    /// chunk is outside the world.
    /// </summary>
    /// <exception cref="InvalidOperationException">Null inside the world: Watersheds gave the chunk up.</exception>
    /// <exception cref="OperationCanceledException">Null because the server is stopping.</exception>
    private object Required(object chunk, string scale, int x, int z, int smallPerAxis)
    {
        if (chunk != null) return chunk;
        if (x < 0 || z < 0 || x >= _smallChunksX / smallPerAxis || z >= _smallChunksZ / smallPerAxis) return null;
        if (_stopping()) throw new OperationCanceledException("The server is stopping");
        throw new InvalidOperationException(
            $"Algernon's Watersheds gave up on its {scale} chunk ({x}, {z}), so its streams there are unknown");
    }

    /// <summary>A column's streams, given the chunks <see cref="Chunks"/> returned for its small chunk.</summary>
    /// <param name="blockX">World block X.</param>
    /// <param name="blockZ">World block Z.</param>
    /// <param name="chunks">The column's chunks, which streams influence.</param>
    public Sample At(int blockX, int blockZ, (object Small, object Large, object Massive, bool Influenced) chunks) =>
        _sample(blockX, blockZ, chunks.Small, chunks.Large, chunks.Massive);

    /// <summary>
    /// Whether this thread's reads go on through the game's pauses (<see cref="AsColumnWork"/>): false when
    /// Watersheds' mark could not be found, and a stream read during a pause may then come back empty.
    /// </summary>
    public bool ReadsThroughPauses => _beginColumnWork != null;

    /// <summary>
    /// Marks the calling thread, until the scope is disposed, as building a chunk column for Watersheds, so
    /// it advances the chunks this thread reads during the game's pauses instead of refusing them (see the
    /// class remarks). Nests, as Watersheds' own mark does. Does nothing when the mark was not found.
    /// </summary>
    /// <returns>The scope; dispose it on the same thread.</returns>
    public ColumnWork AsColumnWork()
    {
        _beginColumnWork?.Invoke();
        return new ColumnWork(_endColumnWork);
    }

    /// <summary>A thread's time as a chunk column's builder for Watersheds (<see cref="AsColumnWork"/>).</summary>
    internal readonly struct ColumnWork : IDisposable
    {
        /// <summary>Clears the mark; null when nothing was marked.</summary>
        private readonly Action _end;

        /// <summary>A scope that clears the mark with <paramref name="end"/>.</summary>
        public ColumnWork(Action end) => _end = end;

        /// <summary>Clears the mark this scope set.</summary>
        public void Dispose() => _end?.Invoke();
    }

    /// <summary>
    /// Resolves and compiles everything against the running Watersheds. Needs its world generation set up,
    /// which it does in its own <c>StartServerSide</c> and <c>InitWorldGenerator</c>, both before this mod's.
    /// </summary>
    /// <param name="api">The server.</param>
    /// <param name="failure">What could not be found, when binding fails.</param>
    /// <returns>The reader, or null.</returns>
    public static WatershedsStreams TryBind(ICoreAPI api, out string failure)
    {
        try
        {
            return Bind(api, out failure);
        }
        catch (Exception e)
        {
            failure = "binding to it threw: " + e.Message;
            return null;
        }
    }

    /// <summary>The work of <see cref="TryBind"/>.</summary>
    private static WatershedsStreams Bind(ICoreAPI api, out string failure)
    {
        Type modType = AccessTools.TypeByName("Watersheds.WatershedsMod");
        Type libType = AccessTools.TypeByName("Watersheds.WorldGen.Terrain.TerrainGenerationLib");
        Type configType = AccessTools.TypeByName("Watersheds.Config.WatershedsConfigAccess");
        object mod = modType == null ? null : AccessTools.Property(modType, "Instance")?.GetValue(null);
        FieldInfo generationField = modType == null ? null : AccessTools.Field(modType, "watershedGeneration");
        FieldInfo genTerraField = modType == null ? null : AccessTools.Field(modType, "watershedsGenTerra");
        if (libType == null || configType == null || mod == null || generationField?.GetValue(mod) == null
            || genTerraField?.GetValue(mod) == null)
        {
            failure = "its world generation could not be found";
            return null;
        }

        // Watersheds' generator and terrain pass, read from the mod each call.
        Expression generation = Expression.Field(Expression.Constant(mod), generationField);
        Expression genTerra = Expression.Field(Expression.Constant(mod), genTerraField);

        Type generationType = generationField.FieldType;
        MethodInfo ensureSmall = AccessTools.Method(generationType, "EnsureSmallChunkToCeiling", new[] { typeof(int), typeof(int) });
        MethodInfo ensureLarge = AccessTools.Method(generationType, "EnsureLargeChunkToCeiling", new[] { typeof(int), typeof(int) });
        MethodInfo ensureMassive = AccessTools.Method(generationType, "EnsureMassiveChunkToCeiling", new[] { typeof(int), typeof(int) });
        MethodInfo influence = AccessTools.Method(libType, "CalculateStreamInfluenceForCoordinate");
        if (ensureSmall == null || ensureLarge == null || ensureMassive == null || influence == null)
        {
            failure = "it no longer has the methods its streams are read through";
            return null;
        }

        bool massiveOn = AccessTools.Property(configType, "MASSIVE_STREAMS_ENABLED")?.GetValue(null) is true;
        Func<object, bool> smallInfluenced = InfluencedReader(ensureSmall.ReturnType, "StreamsInfluencingThisChunk");
        Func<object, bool> largeInfluenced = InfluencedReader(ensureLarge.ReturnType, "LargeStreamsInfluencingThisChunk");
        Func<object, bool> massiveInfluenced = massiveOn ? InfluencedReader(ensureMassive.ReturnType, "MassiveStreamsInfluencingThisChunk") : null;
        Func<int, int, object, object, object, Sample> sample = SampleReader(influence, generation, genTerra);
        if (smallInfluenced == null || largeInfluenced == null || (massiveOn && massiveInfluenced == null) || sample == null)
        {
            failure = "its chunks and streams are not shaped the way this mod reads them";
            return null;
        }

        failure = null;
        var server = api as ICoreServerAPI;
        return new WatershedsStreams(
            ChunkGetter(generation, ensureSmall), ChunkGetter(generation, ensureLarge),
            massiveOn ? ChunkGetter(generation, ensureMassive) : null,
            smallInfluenced, largeInfluenced, massiveInfluenced, sample, WatershedsColumnMark.Find(),
            (api.World.BlockAccessor.MapSizeX / 32, api.World.BlockAccessor.MapSizeZ / 32),
            () => server?.Server.IsShuttingDown == true,
            api.ModLoader.GetMod(WatershedsCompatModSystem.WatershedsModId)?.Info?.Version ?? "unknown");
    }

    /// <summary>Compiles <c>generation.Ensure*ChunkToCeiling(x, z)</c>, boxed to object.</summary>
    private static Func<int, int, object> ChunkGetter(Expression generation, MethodInfo ensure)
    {
        ParameterExpression x = Expression.Parameter(typeof(int), "chunkX");
        ParameterExpression z = Expression.Parameter(typeof(int), "chunkZ");
        Expression call = Expression.Call(generation, ensure, x, z);
        return Expression.Lambda<Func<int, int, object>>(Expression.Convert(call, typeof(object)), x, z).Compile();
    }

    /// <summary>
    /// Compiles a check of whether streams influence a chunk - whether the <c>Value</c> of its
    /// <paramref name="property"/> property is set - as Watersheds' own terrain pass decides it
    /// (<c>SetupStreamInfluence</c>).
    /// </summary>
    private static Func<object, bool> InfluencedReader(Type chunkType, string property)
    {
        PropertyInfo container = AccessTools.Property(chunkType, property);
        PropertyInfo value = container == null ? null : AccessTools.Property(container.PropertyType, "Value");
        if (value == null || value.PropertyType.IsValueType) return null;

        ParameterExpression chunk = Expression.Parameter(typeof(object), "chunk");
        Expression read = Expression.Property(Expression.Property(Expression.Convert(chunk, chunkType), container), value);
        return Expression.Lambda<Func<object, bool>>(Expression.NotEqual(read, Expression.Constant(null, value.PropertyType)), chunk).Compile();
    }

    /// <summary>
    /// Compiles <c>CalculateStreamInfluenceForCoordinate</c> for one column, its arguments matched by name
    /// so a reordering in Watersheds cannot pass one for another, and the result's influence (Item1), height
    /// displacement (Item2) and bed alpha (Item4) read out. The streams' roughness octaves are Watersheds'
    /// own, as its terrain pass passes them, so the displacement is the one it carves. Optional arguments
    /// this does not know get their defaults.
    /// </summary>
    private static Func<int, int, object, object, object, Sample> SampleReader(MethodInfo method, Expression generation, Expression genTerra)
    {
        ConstructorInfo coordinate = method.GetParameters().FirstOrDefault()?.ParameterType
            .GetConstructor(new[] { typeof(int), typeof(int) });
        PropertyInfo octaves = AccessTools.Property(genTerra.Type, "StreamRoughnessOctaves");
        PropertyInfo octaveCount = AccessTools.Property(genTerra.Type, "NumberOfOctaves");
        Type result = method.ReturnType;
        FieldInfo influence = result.GetField("Item1"), displacement = result.GetField("Item2"), bed = result.GetField("Item4");
        if (coordinate == null || influence == null || displacement == null || bed == null) return null;

        ParameterExpression x = Expression.Parameter(typeof(int), "blockX");
        ParameterExpression z = Expression.Parameter(typeof(int), "blockZ");
        ParameterExpression small = Expression.Parameter(typeof(object), "small");
        ParameterExpression large = Expression.Parameter(typeof(object), "large");
        ParameterExpression massive = Expression.Parameter(typeof(object), "massive");

        ParameterInfo[] parameters = method.GetParameters();
        var arguments = new Expression[parameters.Length];
        for (int k = 0; k < parameters.Length; k++)
        {
            ParameterInfo parameter = parameters[k];
            Type type = parameter.ParameterType;
            arguments[k] = parameter.Name switch
            {
                "worldCoordinate" => Expression.New(coordinate, x, z),
                // Only asked about chunks whose streams influence them (Chunks), so always true.
                "isChunkInfluencedByAStream" => Expression.Constant(true),
                "watershedChunk" => Expression.Convert(small, type),
                "largeWatershedChunk" => Expression.Convert(large, type),
                "massiveWatershedChunk" => Expression.Convert(massive, type),
                "watershedGeneration" => Expression.Convert(generation, type),
                "roughnessOctaves" when octaves != null => Expression.Convert(Expression.Property(genTerra, octaves), type),
                "numberOfOctaves" when octaveCount?.PropertyType == type => Expression.Property(genTerra, octaveCount),
                _ when parameter.HasDefaultValue => Expression.Constant(parameter.DefaultValue, type),
                _ => null
            };
            if (arguments[k] == null) return null;
        }

        ParameterExpression tuple = Expression.Variable(result, "streams");
        ConstructorInfo create = typeof(Sample).GetConstructor(new[] { typeof(float), typeof(float), typeof(float) });
        Expression body = Expression.Block(new[] { tuple },
            Expression.Assign(tuple, Expression.Call(method, arguments)),
            Expression.New(create!,
                Expression.Convert(Expression.Field(tuple, influence), typeof(float)),
                Expression.Convert(Expression.Field(tuple, displacement), typeof(float)),
                Expression.Convert(Expression.Field(tuple, bed), typeof(float))));
        return Expression.Lambda<Func<int, int, object, object, object, Sample>>(body, x, z, small, large, massive).Compile();
    }
}
