using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// One of Algernon's Watersheds' three stream scales (massive, large or small chunks), read and changed through
/// delegates compiled once, since this mod does not reference Watersheds when it is built.
/// </summary>
/// <remarks>
/// <para>Every scale keeps the same records, typed by its coordinate struct: each chunk's
/// <c>MainStreamPathingData</c> holds the stream that drains there (<c>DrainChunkStream</c>, cleared once the stream
/// is overridden) and the drains of every stream whose path pathing ran through the chunk
/// (<c>PotentialFinalMainStreamPath</c>; pathing only ever adds to it). A <c>StreamSystem</c> holds its path, its
/// total flow and its validation outcome; validation truncates the path in place. The delegates here hide the types:
/// chunks, streams and Watersheds' stage and resolver objects pass as <see cref="object"/>, coordinates as
/// <c>(X, Z)</c>.</para>
///
/// <para>Chunk lookups go through Watersheds' chunk storage, which reads a chunk back from its database when it is
/// no longer in memory.</para>
/// </remarks>
internal sealed class WatershedsStreamScale
{
    /// <summary>The scale as Watersheds' <c>ChunkScale</c> numbers it.</summary>
    public const int Massive = 0, Large = 1, Small = 2;

    /// <summary>The scale, as Watersheds' <c>ChunkScale</c> numbers it.</summary>
    public int Index { get; }

    /// <summary>The scale's name, for the log.</summary>
    public string Name { get; }

    /// <summary>How a stream's drain section takes its flow, which pathing decides differently per scale.</summary>
    private readonly DrainFlowRule _drainFlowRule;

    // Chunks.
    private readonly System.Func<object, int, int, object> _chunk;
    private readonly System.Func<object, object> _pathingData;
    private readonly System.Func<object, object> _waterFlow;
    private readonly System.Func<object, object> _lastFlowStage;
    private readonly System.Func<object, double> _flowMagnitude;
    private readonly System.Func<object, int, int, object, bool> _isStreamDrain;

    // Pathing records.
    private readonly System.Func<object, object> _drainStream;
    private readonly System.Func<object, int, int, bool> _onPathOf;
    private readonly System.Func<object, (int X, int Z)[]> _pathsThrough;

    // Streams.
    private readonly System.Func<object, (int X, int Z)> _drain;
    private readonly System.Func<object, (int X, int Z)[]> _path;
    private readonly System.Func<object, int> _status;
    private readonly System.Func<object, double> _totalFlow;
    private readonly Action<object, int> _setStatus;
    private readonly Action<object, int, int> _setFirstOverriddenAt;
    private readonly Action<object, int, int, double> _setOverridingStream;
    private readonly Action<object> _markComplete;

    // The validation stage and its conflict resolver.
    private readonly System.Func<object, object> _resolverOf;
    private readonly System.Func<object, object, int> _markValid;
    private readonly System.Func<object, object, bool> _validate;
    private readonly System.Func<object, object, object, int, int, int> _truncateOrOverride;
    private readonly Action<object, object> _removeFromChunks;
    private readonly Action<object, object> _clearDrainReference;
    private readonly System.Func<object, int, bool> _isInvalidStatus;

    // Coordinates.
    private readonly System.Func<int, int, object> _boxCoordinate;
    private readonly System.Func<object, (int X, int Z)> _unboxCoordinate;

    /// <summary>The validation stage type whose methods the validation patches replace.</summary>
    public Type StageType { get; }

    /// <summary>The coordinate struct, for patches that read coordinates Watersheds passes.</summary>
    public Type CoordinateType { get; }

    /// <summary>How a stream's drain section takes its flow at a scale.</summary>
    private enum DrainFlowRule
    {
        /// <summary>Always 0: small drains (pathing gives them flow only on land, which is never a drain) and
        /// massive ones (no flow stage).</summary>
        Zero,

        /// <summary>The chunk's last flow stage, except at a branch point of a coarser stream, where it is 0
        /// (large drains).</summary>
        ChunkFlowUnlessStreamDrain,
    }

    /// <summary>The names that differ between scales.</summary>
    private readonly record struct Names(string Scale, string ChunkPathing, string StorageGetter, DrainFlowRule Rule);

    /// <summary>Builds a scale's delegates; throws when Watersheds no longer has what they need.</summary>
    private WatershedsStreamScale(int index, Names names)
    {
        Index = index;
        Name = names.Scale.ToLowerInvariant();
        _drainFlowRule = names.Rule;

        const string Root = "Watersheds.WorldGen.";
        Type coordinate = Required(Root + "Coordinates." + names.Scale + "ChunkMapCoordinate");
        Type chunk = Required(Root + "WatershedChunks." + names.Scale + "WatershedChunk");
        Type storage = Required(Root + "Storage.WatershedChunkStorage");
        Type stream = Required(Root + "StreamSystems.StreamSystem`1").MakeGenericType(coordinate);
        Type pathing = Required(Root + "WatershedGenerationPipeline.MainStreamPathingData`1").MakeGenericType(coordinate);
        string validation = Root + "WatershedGenerationPipeline.MainStreamValidationStages." + names.Scale + "." + names.Scale;
        Type stage = Required(validation + "MainStreamValidationStage");
        Type resolver = Required(validation + "MainStreamConflictResolver");
        Type validToGenerate = Property(stream, "Validation").PropertyType;
        Type status = Property(validToGenerate, "Status").PropertyType;
        Type chunkType = Required(Root + "WatershedChunks.ChunkType");
        Type chunkScale = Required(Root + "ChunkScale");
        StageType = stage;
        CoordinateType = coordinate;

        // Coordinates in and out.
        ConstructorInfo newCoordinate = coordinate.GetConstructor([typeof(int), typeof(int)])
                                        ?? throw new MissingMemberException(coordinate.Name, ".ctor(int, int)");
        _boxCoordinate = Compile<System.Func<int, int, object>>((x, z) => Box(Expression.New(newCoordinate, x, z)),
            typeof(int), typeof(int));
        LambdaExpression readCoordinate = CoordinateReader(coordinate);
        _unboxCoordinate = Compile<System.Func<object, (int, int)>>(
            o => Expression.Invoke(readCoordinate, Expression.Unbox(o, coordinate)), typeof(object));
        MethodInfo snapshot = AccessTools.Method(typeof(WatershedsStreamScale), nameof(Snapshot)).MakeGenericMethod(coordinate);
        Delegate reader = readCoordinate.Compile();
        Expression SnapshotOf(Expression coordinates) => Expression.Call(snapshot, coordinates, Expression.Constant(reader));

        // Chunks.
        MethodInfo getChunk = AccessTools.Method(storage, names.StorageGetter, [typeof(ValueTuple<int, int>)])
                              ?? throw new MissingMethodException(storage.Name, names.StorageGetter);
        ConstructorInfo pair = typeof(ValueTuple<int, int>).GetConstructor([typeof(int), typeof(int)]);
        _chunk = Compile<System.Func<object, int, int, object>>((s, x, z) =>
            Expression.Call(Expression.Convert(s, storage), getChunk, Expression.New(pair, x, z)),
            typeof(object), typeof(int), typeof(int));
        _pathingData = Member<object>(chunk, names.ChunkPathing);
        _waterFlow = Member<object>(chunk, "WaterFlowData");
        Type waterFlowData = Property(chunk, "WaterFlowData").PropertyType;
        _lastFlowStage = Member<object>(waterFlowData, "CurrentLastFlowStage");
        _flowMagnitude = Member<double>(Property(waterFlowData, "CurrentLastFlowStage").PropertyType, "Magnitude");
        if (names.Rule == DrainFlowRule.ChunkFlowUnlessStreamDrain)
        {
            MethodInfo effectiveType = AccessTools.Method(Required(WatershedsDependencies.CrossScaleTypeName), "GetEffectiveType")
                                       ?? throw new MissingMethodException("CrossScaleStreamDrains", "GetEffectiveType");
            int streamDrain = (int)Enum.Parse(chunkType, "STREAM_DRAIN");
            _isStreamDrain = Compile<System.Func<object, int, int, object, bool>>((c, x, z, s) =>
                Expression.Equal(
                    Expression.Convert(Expression.Call(effectiveType, Expression.Property(Expression.Convert(c, chunk), "Type"),
                        x, z, Expression.Constant(Enum.ToObject(chunkScale, index)), Expression.Convert(s, storage)), typeof(int)),
                    Expression.Constant(streamDrain)),
                typeof(object), typeof(int), typeof(int), typeof(object));
        }

        // Pathing records.
        _drainStream = Member<object>(pathing, "DrainChunkStream");
        PropertyInfo throughContainer = Property(pathing, "PotentialFinalMainStreamPath");
        PropertyInfo throughSet = Property(throughContainer.PropertyType, "Value");
        MethodInfo contains = AccessTools.Method(throughSet.PropertyType, "Contains", [coordinate])
                              ?? throw new MissingMethodException(throughSet.PropertyType.Name, "Contains");
        _onPathOf = Compile<System.Func<object, int, int, bool>>((p, x, z) =>
        {
            Expression set = Expression.Property(Expression.Property(Expression.Convert(p, pathing), throughContainer), throughSet);
            return Expression.AndAlso(Expression.NotEqual(set, Expression.Constant(null, set.Type)),
                Expression.Call(set, contains, Expression.New(newCoordinate, x, z)));
        }, typeof(object), typeof(int), typeof(int));
        _pathsThrough = Compile<System.Func<object, (int, int)[]>>(p =>
            SnapshotOf(Expression.Property(Expression.Property(Expression.Convert(p, pathing), throughContainer), throughSet)),
            typeof(object));

        // Streams.
        PropertyInfo container = Property(stream, "MainStreamChunkCoordinatesContainer");
        MethodInfo orderedCoordinates = AccessTools.Method(container.PropertyType, "GetOrderedCoordinates")
                                        ?? throw new MissingMethodException(container.PropertyType.Name, "GetOrderedCoordinates");
        _drain = Compile<System.Func<object, (int, int)>>(s =>
            Expression.Invoke(readCoordinate, Expression.Property(Expression.Convert(s, stream), "DrainCoordinate")), typeof(object));
        _path = Compile<System.Func<object, (int, int)[]>>(s =>
            SnapshotOf(Expression.Call(Expression.Property(Expression.Convert(s, stream), container), orderedCoordinates)),
            typeof(object));
        _totalFlow = Member<double>(stream, "TotalFlow");
        _status = Compile<System.Func<object, int>>(s => Expression.Convert(
            Expression.Property(Expression.Property(Expression.Convert(s, stream), "Validation"), "Status"), typeof(int)),
            typeof(object));
        _setStatus = Compile<Action<object, int>>((s, value) => Expression.Assign(
            Expression.Property(Expression.Property(Expression.Convert(s, stream), "Validation"), "Status"),
            Expression.Convert(value, status)), typeof(object), typeof(int));
        _setFirstOverriddenAt = Compile<Action<object, int, int>>((s, x, z) => Expression.Assign(
            Expression.Property(Expression.Property(Expression.Convert(s, stream), "Validation"), "FirstOverriddenAt"),
            Expression.New(newCoordinate, x, z)), typeof(object), typeof(int), typeof(int));
        _setOverridingStream = Compile<Action<object, int, int, double>>((s, x, z, flow) =>
        {
            ParameterExpression held = Expression.Variable(validToGenerate);
            return Expression.Block([held],
                Expression.Assign(held, Expression.Property(Expression.Convert(s, stream), "Validation")),
                Expression.Assign(Expression.Property(held, "DrainCoordinateOfOverridingChunk"), Expression.New(newCoordinate, x, z)),
                Expression.Assign(Expression.Property(held, "TotalFlowOfOverridingChunk"), flow));
        }, typeof(object), typeof(int), typeof(int), typeof(double));
        _markComplete = Compile<Action<object>>(s => Expression.Assign(
            Expression.Field(Expression.Convert(s, stream), "validationComplete"), Expression.Constant(true)), typeof(object));

        // The stage and its resolver.
        _resolverOf = Member<object>(stage, "conflictHandler");
        _markValid = StageCall<int>(stage, stream, "MarkValidAndApplyInfluence");
        _validate = StageCall<bool>(stage, stream, "ValidateMainStream");
        MethodInfo truncateOrOverride = AccessTools.Method(resolver, "TruncateOrOverrideStream", [stream, stream, coordinate])
                                        ?? throw new MissingMethodException(resolver.Name, "TruncateOrOverrideStream");
        _truncateOrOverride = Compile<System.Func<object, object, object, int, int, int>>((r, stronger, weaker, x, z) =>
            Expression.Convert(Expression.Call(Expression.Convert(r, resolver), truncateOrOverride,
                Expression.Convert(stronger, stream), Expression.Convert(weaker, stream), Expression.New(newCoordinate, x, z)),
                typeof(int)),
            typeof(object), typeof(object), typeof(object), typeof(int), typeof(int));
        _removeFromChunks = ResolverAction(resolver, stream, "RemoveStreamFromChunks");
        _clearDrainReference = ResolverAction(resolver, stream, "ClearDrainChunkStreamReference");
        MethodInfo isInvalid = AccessTools.Method(resolver, "IsStatusInvalid", [typeof(object)])
                               ?? throw new MissingMethodException(resolver.Name, "IsStatusInvalid");
        _isInvalidStatus = Compile<System.Func<object, int, bool>>((r, value) =>
            Expression.Call(Expression.Convert(r, resolver), isInvalid, Box(Expression.Convert(value, status))),
            typeof(object), typeof(int));

        StatusValid = (int)Enum.Parse(status, "Valid");
        StatusByLargerStream = (int)Enum.Parse(status, "ByLargerStream");
    }

    /// <summary>Builds all three scales; throws when Watersheds no longer has what they need.</summary>
    public static WatershedsStreamScale[] BuildAll() =>
    [
        new(Massive, new Names("Massive", "MassiveMainStreamPathingData", "GetMassive", DrainFlowRule.Zero)),
        new(Large, new Names("Large", "LargeMainStreamPathingData", "GetLarge", DrainFlowRule.ChunkFlowUnlessStreamDrain)),
        new(Small, new Names("Small", "MainStreamPathingData", "GetSmall", DrainFlowRule.Zero)),
    ];

    // ---------------------------------------------------------------- validation statuses

    /// <summary>Watersheds' <c>OverrideType</c> values this mod sets or tests.</summary>
    public int StatusValid { get; }

    /// <inheritdoc cref="StatusValid"/>
    public int StatusByLargerStream { get; }

    // ---------------------------------------------------------------- chunks and pathing records

    /// <summary>The chunk at (<paramref name="x"/>, <paramref name="z"/>), or null if Watersheds has none.</summary>
    public object Chunk(object storage, int x, int z) => _chunk(storage, x, z);

    /// <summary>The stream draining at the chunk, or null: none, or overridden and cleared.</summary>
    public object DrainStream(object chunk) => _pathingData(chunk) is { } data ? _drainStream(data) : null;

    /// <summary>Whether pathing ran the path of the stream draining at (<paramref name="drainX"/>,
    /// <paramref name="drainZ"/>) through the chunk.</summary>
    public bool IsOnPathOf(object chunk, int drainX, int drainZ) =>
        _pathingData(chunk) is { } data && _onPathOf(data, drainX, drainZ);

    /// <summary>The drains of every stream pathing ran through the chunk, in no particular order.</summary>
    public (int X, int Z)[] PathsThrough(object chunk) =>
        _pathingData(chunk) is { } data ? _pathsThrough(data) ?? [] : [];

    /// <summary>
    /// The flow pathing gives a section of a stream at the chunk: the chunk's last flow stage for any section but
    /// the drain (none at the massive scale, which has no flow stage).
    /// </summary>
    public double SectionFlow(object chunk)
    {
        if (Index == Massive) return 0;
        object stage = _waterFlow(chunk) is { } flow ? _lastFlowStage(flow) : null;
        return stage == null ? 0 : _flowMagnitude(stage);
    }

    /// <summary>The flow pathing gives the drain section of a stream draining at the chunk.</summary>
    public double DrainFlow(object storage, object chunk, int x, int z) => _drainFlowRule switch
    {
        DrainFlowRule.ChunkFlowUnlessStreamDrain => _isStreamDrain(chunk, x, z, storage) ? 0 : SectionFlow(chunk),
        _ => 0,
    };

    // ---------------------------------------------------------------- streams

    /// <summary>The stream's drain.</summary>
    public (int X, int Z) Drain(object stream) => _drain(stream);

    /// <summary>The stream's path as it stands, drain first.</summary>
    public (int X, int Z)[] Path(object stream) => _path(stream);

    /// <summary>The stream's validation status, as an <c>OverrideType</c> number.</summary>
    public int Status(object stream) => _status(stream);

    /// <summary>The stream's total flow as it stands.</summary>
    public double TotalFlow(object stream) => _totalFlow(stream);

    /// <summary>
    /// Overrides <paramref name="stream"/> for a stronger one, as Watersheds' resolver does when a chain of stronger
    /// streams is too deep to follow, recording the stronger stream by its drain and flow rather than by its object
    /// (which Watersheds clears once that stream is overridden itself).
    /// </summary>
    /// <param name="stage">The scale's validation stage.</param>
    /// <param name="stream">The stream to override.</param>
    /// <param name="conflict">Where the stream first meets the stronger one.</param>
    /// <param name="strongerDrain">The stronger stream's drain.</param>
    /// <param name="strongerFlow">The stronger stream's flow.</param>
    public void OverrideByStronger(object stage, object stream, (int X, int Z) conflict, (int X, int Z) strongerDrain,
        double strongerFlow)
    {
        object resolver = _resolverOf(stage);
        _setFirstOverriddenAt(stream, conflict.X, conflict.Z);
        _setStatus(stream, StatusByLargerStream);
        _setOverridingStream(stream, strongerDrain.X, strongerDrain.Z, strongerFlow);
        _markComplete(stream);
        _removeFromChunks(resolver, stream);
        _clearDrainReference(resolver, stream);
    }

    /// <summary>
    /// Truncates <paramref name="weaker"/> before it reaches <paramref name="stronger"/>'s buffer, or overrides it
    /// when too little would be left, as Watersheds' resolver does.
    /// </summary>
    /// <returns>True when truncated (Watersheds then validates the stream again), false when overridden.</returns>
    public bool TruncateOrOverride(object stage, object stronger, object weaker, (int X, int Z) conflict) =>
        _truncateOrOverride(_resolverOf(stage), stronger, weaker, conflict.X, conflict.Z) != 0;

    /// <summary>Whether Watersheds counts a stream with <paramref name="status"/> as gone when it decides whether a
    /// stronger stream still matters.</summary>
    public bool IsInvalidStatus(object stage, int status) => _isInvalidStatus(_resolverOf(stage), status);

    /// <summary>Marks the stream valid and adds its influence to the chunks around it, as the stage does.</summary>
    /// <returns>Watersheds' <c>ValidationResult</c>, as a number.</returns>
    public int MarkValid(object stage, object stream) => _markValid(stage, stream);

    /// <summary>Validates the stream through the stage's <c>ValidateMainStream</c>, patches included.</summary>
    public void Validate(object stage, object stream) => _validate(stage, stream);

    // ---------------------------------------------------------------- coordinates

    /// <summary>A boxed coordinate struct of the scale.</summary>
    public object BoxCoordinate(int x, int z) => _boxCoordinate(x, z);

    /// <summary>A boxed coordinate struct of the scale, or a boxed nullable one, as (X, Z); null for null.</summary>
    public (int X, int Z)? UnboxCoordinate(object boxed) => boxed == null ? null : _unboxCoordinate(boxed);

    // ---------------------------------------------------------------- building

    /// <summary>Copies coordinates out as (X, Z) pairs.</summary>
    private static (int X, int Z)[] Snapshot<TCoordinate>(IEnumerable<TCoordinate> coordinates,
        System.Func<TCoordinate, (int, int)> read)
    {
        if (coordinates == null) return null;
        var pairs = new List<(int, int)>();
        foreach (TCoordinate coordinate in coordinates) pairs.Add(read(coordinate));
        return pairs.ToArray();
    }

    /// <summary>A lambda reading a coordinate struct as (X, Z).</summary>
    private static LambdaExpression CoordinateReader(Type coordinate)
    {
        ParameterExpression c = Expression.Parameter(coordinate, "coordinate");
        ConstructorInfo pair = typeof(ValueTuple<int, int>).GetConstructor([typeof(int), typeof(int)]);
        return Expression.Lambda(Expression.New(pair, Expression.Property(c, "X"), Expression.Property(c, "Z")), c);
    }

    /// <summary>A delegate reading a field or property of <paramref name="type"/>, of any visibility, off an object.</summary>
    private static System.Func<object, T> Member<T>(Type type, string name)
    {
        MemberInfo member = (MemberInfo)AccessTools.Property(type, name) ?? AccessTools.Field(type, name)
                            ?? throw new MissingMemberException(type.Name, name);
        return Compile<System.Func<object, T>>(o => Expression.Convert(
            Expression.MakeMemberAccess(Expression.Convert(o, type), member), typeof(T)), typeof(object));
    }

    /// <summary>A delegate calling an instance method of the stage that takes a stream.</summary>
    private static System.Func<object, object, T> StageCall<T>(Type stage, Type stream, string name)
    {
        MethodInfo method = AccessTools.Method(stage, name, [stream]) ?? throw new MissingMethodException(stage.Name, name);
        return Compile<System.Func<object, object, T>>((s, value) => Expression.Convert(
            Expression.Call(Expression.Convert(s, stage), method, Expression.Convert(value, stream)), typeof(T)),
            typeof(object), typeof(object));
    }

    /// <summary>A delegate calling an instance method of the resolver that takes a stream and returns nothing.</summary>
    private static Action<object, object> ResolverAction(Type resolver, Type stream, string name)
    {
        MethodInfo method = AccessTools.Method(resolver, name, [stream]) ?? throw new MissingMethodException(resolver.Name, name);
        return Compile<Action<object, object>>((r, value) =>
            Expression.Call(Expression.Convert(r, resolver), method, Expression.Convert(value, stream)),
            typeof(object), typeof(object));
    }

    /// <summary>Compiles a lambda of <typeparamref name="TDelegate"/> over parameters of the given types.</summary>
    private static TDelegate Compile<TDelegate>(System.Func<ParameterExpression, Expression> body, Type p0) where TDelegate : Delegate
    {
        ParameterExpression a = Expression.Parameter(p0);
        return Expression.Lambda<TDelegate>(body(a), a).Compile();
    }

    /// <inheritdoc cref="Compile{TDelegate}(System.Func{ParameterExpression, Expression}, Type)"/>
    private static TDelegate Compile<TDelegate>(System.Func<ParameterExpression, ParameterExpression, Expression> body,
        Type p0, Type p1) where TDelegate : Delegate
    {
        ParameterExpression a = Expression.Parameter(p0), b = Expression.Parameter(p1);
        return Expression.Lambda<TDelegate>(body(a, b), a, b).Compile();
    }

    /// <inheritdoc cref="Compile{TDelegate}(System.Func{ParameterExpression, Expression}, Type)"/>
    private static TDelegate Compile<TDelegate>(
        System.Func<ParameterExpression, ParameterExpression, ParameterExpression, Expression> body,
        Type p0, Type p1, Type p2) where TDelegate : Delegate
    {
        ParameterExpression a = Expression.Parameter(p0), b = Expression.Parameter(p1), c = Expression.Parameter(p2);
        return Expression.Lambda<TDelegate>(body(a, b, c), a, b, c).Compile();
    }

    /// <inheritdoc cref="Compile{TDelegate}(System.Func{ParameterExpression, Expression}, Type)"/>
    private static TDelegate Compile<TDelegate>(
        System.Func<ParameterExpression, ParameterExpression, ParameterExpression, ParameterExpression, Expression> body,
        Type p0, Type p1, Type p2, Type p3) where TDelegate : Delegate
    {
        ParameterExpression a = Expression.Parameter(p0), b = Expression.Parameter(p1), c = Expression.Parameter(p2),
                            d = Expression.Parameter(p3);
        return Expression.Lambda<TDelegate>(body(a, b, c, d), a, b, c, d).Compile();
    }

    /// <inheritdoc cref="Compile{TDelegate}(System.Func{ParameterExpression, Expression}, Type)"/>
    private static TDelegate Compile<TDelegate>(
        System.Func<ParameterExpression, ParameterExpression, ParameterExpression, ParameterExpression,
            ParameterExpression, Expression> body,
        Type p0, Type p1, Type p2, Type p3, Type p4) where TDelegate : Delegate
    {
        ParameterExpression a = Expression.Parameter(p0), b = Expression.Parameter(p1), c = Expression.Parameter(p2),
                            d = Expression.Parameter(p3), e = Expression.Parameter(p4);
        return Expression.Lambda<TDelegate>(body(a, b, c, d, e), a, b, c, d, e).Compile();
    }

    /// <summary>An expression boxed to <see cref="object"/>.</summary>
    private static Expression Box(Expression value) => Expression.Convert(value, typeof(object));

    /// <summary>A Watersheds type by full name; throws when it is gone.</summary>
    private static Type Required(string fullName) =>
        AccessTools.TypeByName(fullName) ?? throw new TypeLoadException(fullName);

    /// <summary>A property; throws when it is gone.</summary>
    private static PropertyInfo Property(Type type, string name) =>
        AccessTools.Property(type, name) ?? throw new MissingMemberException(type.Name, name);
}
