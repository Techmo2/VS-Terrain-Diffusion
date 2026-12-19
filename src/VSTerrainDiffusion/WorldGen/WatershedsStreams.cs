using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using ICoreAPI = Vintagestory.API.Common.ICoreAPI;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Reads Algernon's Watersheds' streams at a block column: the same question its own terrain pass asks
/// of every column it builds (<c>TerrainGenerationLib.CalculateStreamInfluenceForCoordinate</c>), over the
/// same three scales of stream (small, large and, when enabled, massive chunks), so what is drawn for the
/// model is what Watersheds later carves.
///
/// <para>Watersheds is a closed mod and not a build dependency, so everything here is resolved by name
/// against 7.x (built against 7.0.6, the mod DB's latest on 2026-12-16) and compiled into direct calls
/// once: a world's drawing asks hundreds of thousands of columns. <see cref="TryBind"/> says what is
/// missing when Watersheds changes shape, and the caller then leaves its streams out of the model. The
/// calls read Watersheds' generator and its stream noise afresh each time, so they follow Watersheds
/// when it rebuilds them (<c>/wgen regen</c>).</para>
///
/// <para><b>The game's pauses.</b> While the game pauses world generation (the pause menu, an autosave
/// waiting for the chunk thread, a chunk peek, <c>/wgen regen</c>), Watersheds stops advancing its chunks
/// for every thread that is not building a chunk column: it hands back a chunk not yet routed, or throws
/// (<c>WorldgenPauseCoordination.ShouldBailForPause</c>). A drawing is chunk generation's work - the
/// chunks are built from what it draws - so its threads say so with Watersheds' own mark
/// (<see cref="AsColumnWork"/>), and Watersheds advances their chunks through a pause as it does for its
/// own terrain pass.</para>
///
/// <para>Watersheds' chunk coordinates: a large chunk is 2 x 2 small ones (32 blocks each) and a massive
/// one 2 x 2 large ones, by truncating division (<c>SmallChunkMapCoordinate.ToLargeChunkCoordinate</c>);
/// world coordinates are never negative, so that is plain halving.</para>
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

    /// <summary>The installed Watersheds' version.</summary>
    public readonly string Version;

    /// <summary>Holds the compiled calls.</summary>
    private WatershedsStreams(Func<int, int, object> smallChunk, Func<int, int, object> largeChunk,
                              Func<int, int, object> massiveChunk, Func<object, bool> smallInfluenced,
                              Func<object, bool> largeInfluenced, Func<object, bool> massiveInfluenced,
                              Func<int, int, object, object, object, Sample> sample,
                              (Action Begin, Action End)? columnWork, string version)
    {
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
    /// <returns>The three chunks (any may be null) and whether streams reach the small one.</returns>
    public (object Small, object Large, object Massive, bool Influenced) Chunks(int chunkX, int chunkZ)
    {
        // In the order Watersheds' own terrain pass advances them (SetupStreamInfluence).
        object massive = _massiveChunk?.Invoke(chunkX / 4, chunkZ / 4);
        object small = _smallChunk(chunkX, chunkZ);
        object large = _largeChunk(chunkX / 2, chunkZ / 2);
        bool influenced = (small != null && _smallInfluenced(small))
                          || (large != null && _largeInfluenced(large))
                          || (massive != null && _massiveInfluenced(massive));
        return (small, large, massive, influenced);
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
        return new WatershedsStreams(
            ChunkGetter(generation, ensureSmall), ChunkGetter(generation, ensureLarge),
            massiveOn ? ChunkGetter(generation, ensureMassive) : null,
            smallInfluenced, largeInfluenced, massiveInfluenced, sample, ColumnWorkMark(),
            api.ModLoader.GetMod(WatershedsCompat.WatershedsModId)?.Info?.Version ?? "unknown");
    }

    /// <summary>
    /// Watersheds' mark for a thread building a chunk column: the prefix and finaliser it puts on the game's
    /// <c>runGenerators</c>, which raise and lower a per-thread depth that its pause checks read
    /// (<c>WorldgenPauseCoordination.CurrentThreadIsGeneratingColumn</c>). Checked once here, by setting it
    /// and reading that back, so a Watersheds whose mark works differently is found now rather than in a
    /// world whose streams quietly go missing.
    /// </summary>
    /// <returns>Set and clear, or null when they are missing or do not do that.</returns>
    private static (Action Begin, Action End)? ColumnWorkMark()
    {
        Type pause = AccessTools.TypeByName("Watersheds.Patches.WorldgenPauseCoordination");
        MethodInfo begin = pause == null ? null : AccessTools.Method(pause, "RunGeneratorsPrefix", Type.EmptyTypes);
        MethodInfo end = pause == null ? null : AccessTools.Method(pause, "RunGeneratorsFinalizer", Type.EmptyTypes);
        PropertyInfo marked = pause == null ? null : AccessTools.Property(pause, "CurrentThreadIsGeneratingColumn");
        if (begin is not { IsStatic: true } || end is not { IsStatic: true } || marked?.PropertyType != typeof(bool)
            || begin.ReturnType != typeof(void) || end.ReturnType != typeof(void))
            return null;

        var beginMark = (Action)Delegate.CreateDelegate(typeof(Action), begin);
        var endMark = (Action)Delegate.CreateDelegate(typeof(Action), end);
        bool before = (bool)marked.GetValue(null);
        beginMark();
        bool during;
        try
        {
            during = (bool)marked.GetValue(null);
        }
        finally
        {
            endMark();
        }
        bool after = (bool)marked.GetValue(null);
        return during && after == before ? (beginMark, endMark) : null;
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
