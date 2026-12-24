using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// Algernon's Watersheds' stream validation settings and work-unit layout as they stand, and its cross-scale buffer
/// rule in a fixed order, for <see cref="WatershedsValidation"/> and <see cref="WatershedsValidationReach"/>.
/// </summary>
/// <remarks>
/// <para><b>Cross-scale buffer.</b> Before checking a stream against its own scale, Watersheds walks its path from the
/// drain to the first chunk whose coarser chunk lies within the buffer of a valid coarser stream (massive first, when
/// on; then large, for small streams). The stream is truncated before that chunk, or overridden if fewer than the
/// minimum length would remain. The coarser stream found goes only into the overridden stream's record, but
/// Watersheds finds it by walking hash sets, so the record varied between runs. <see cref="BufferingStream"/> walks
/// the same chunks in the same order, each chunk's streams sorted by drain.</para>
///
/// <para>Watersheds rebuilds its layout and settings on world load, so values are read on each call. Nothing is read
/// at install, which could run Watersheds' static initialisers before its config loads.</para>
/// </remarks>
internal sealed class WatershedsValidationRules
{
    private readonly WatershedsStreamScale[] _scales;
    private readonly System.Func<object> _storage;
    private readonly System.Func<(sbyte Dx, sbyte Dz)[]> _influenceDiamond;
    private readonly System.Func<int> _buffer, _chainDepth, _maxLength, _pathingIterations;
    private readonly System.Func<int> _smallMinLength, _largeMinLength, _massiveMinLength;
    private readonly System.Func<bool> _massiveStreams;
    private readonly System.Func<int> _smallPathBase, _largePathBase, _massivePathBase;
    private readonly System.Func<int> _smallValidationBase, _largeValidationBase, _massiveValidationBase;
    private readonly System.Func<int> _validationRestarts, _massiveValidationRestarts;

    /// <summary>Reads everything it needs; throws when Watersheds no longer has it.</summary>
    /// <param name="scales">The scales, indexed as Watersheds numbers them.</param>
    public WatershedsValidationRules(WatershedsStreamScale[] scales)
    {
        _scales = scales;
        const string Config = WatershedsDependencies.ConfigTypeName, Units = WatershedsDependencies.WorkUnitsTypeName;
        _buffer = Required<int>(Config, "STREAM_GENERATION_BUFFER_BETWEEN_STREAMS");
        _chainDepth = Required<int>(Config, "STREAM_CONFLICT_CHAIN_DEPTH");
        _maxLength = Required<int>(Config, "MAX_STREAM_LENGTH");
        _smallMinLength = Required<int>(Config, "SMALL_SCALE_MIN_STREAM_LENGTH");
        _largeMinLength = Required<int>(Config, "LARGE_SCALE_MIN_STREAM_LENGTH");
        _massiveMinLength = Required<int>(Config, "MASSIVE_SCALE_MIN_STREAM_LENGTH");
        _massiveStreams = Required<bool>(Config, "MASSIVE_STREAMS_ENABLED");
        _pathingIterations = Required<int>(Units, "PathingIterations");
        _smallPathBase = Required<int>(Units, "SMALL_MAIN_STREAM_PATH_BASE");
        _largePathBase = Required<int>(Units, "LARGE_MAIN_STREAM_PATH_BASE");
        _massivePathBase = Required<int>(Units, "MASSIVE_MAIN_STREAM_PATH_BASE");
        _smallValidationBase = Required<int>(Units, "SMALL_MAIN_STREAM_VALIDATION_BASE");
        _largeValidationBase = Required<int>(Units, "LARGE_MAIN_STREAM_VALIDATION_BASE");
        _massiveValidationBase = Required<int>(Units, "MASSIVE_MAIN_STREAM_VALIDATION_BASE");
        _validationRestarts = Required<int>(Units, "ValidationRestarts");
        _massiveValidationRestarts = Required<int>(Units, "MassiveValidationRestarts");

        // WatershedsMod.Instance.watershedGeneration.chunkStorage, null-safe.
        PropertyInfo instance = AccessTools.Property(AccessTools.TypeByName("Watersheds.WatershedsMod"), "Instance")
                                ?? throw new MissingMemberException("WatershedsMod", "Instance");
        FieldInfo generation = AccessTools.Field(instance.PropertyType, "watershedGeneration")
                               ?? throw new MissingMemberException("WatershedsMod", "watershedGeneration");
        FieldInfo storage = AccessTools.Field(generation.FieldType, "chunkStorage")
                            ?? throw new MissingMemberException("WatershedGeneration", "chunkStorage");
        System.Func<object> mod = Expression.Lambda<System.Func<object>>(Expression.Property(null, instance)).Compile();
        System.Func<object, object> generationOf = Read(instance.PropertyType, generation);
        System.Func<object, object> storageOf = Read(generation.FieldType, storage);
        _storage = () => mod() is { } m && generationOf(m) is { } g ? storageOf(g) : null;

        FieldInfo diamond = AccessTools.Field(
                                AccessTools.TypeByName("Watersheds.WorldGen.WatershedGenerationPipeline.WorkQueue.InfluenceGeometry"),
                                "DiamondOffsets")
                            ?? throw new MissingMemberException("InfluenceGeometry", "DiamondOffsets");
        if (diamond.FieldType != typeof((sbyte, sbyte)[])) throw new MissingMemberException("InfluenceGeometry", "DiamondOffsets");
        _influenceDiamond = Expression.Lambda<System.Func<(sbyte, sbyte)[]>>(Expression.Field(null, diamond)).Compile();
    }

    // ---------------------------------------------------------------- settings and layout

    /// <summary>Watersheds' chunk storage, or null before a world has loaded.</summary>
    public object Storage() => _storage();

    /// <summary>The buffer between streams, in chunks (Manhattan distance).</summary>
    public int Buffer => _buffer();

    /// <summary>The conflict chain depth at which a stream is overridden without resolving its conflict.</summary>
    public int ChainDepth => _chainDepth();

    /// <summary>The longest a stream may grow, in chunks.</summary>
    public int MaxLength => _maxLength();

    /// <summary>Whether massive streams are on.</summary>
    public bool MassiveStreams => _massiveStreams();

    /// <summary>The shortest stream kept at a scale.</summary>
    public int MinLength(int scale) => scale switch
    {
        WatershedsStreamScale.Small => _smallMinLength(),
        WatershedsStreamScale.Large => _largeMinLength(),
        _ => _massiveMinLength(),
    };

    /// <summary>The offsets of the stream influence diamond around a chunk, its centre excluded.</summary>
    public (sbyte Dx, sbyte Dz)[] InfluenceDiamond => _influenceDiamond();

    /// <summary>The work unit after which a chunk of a scale has finished pathing every stream draining there; -1 when
    /// the scale is off.</summary>
    public int LastPathingUnit(int scale)
    {
        int first = PathBase(scale);
        return first < 0 ? -1 : first + _pathingIterations() - 1;
    }

    /// <summary>The work unit after which a chunk of a scale has validated every stream through it; -1 when the scale
    /// is off.</summary>
    public int LastValidationUnit(int scale)
    {
        int first = ValidationBase(scale);
        if (first < 0) return -1;
        return first + (scale == WatershedsStreamScale.Massive ? _massiveValidationRestarts() : _validationRestarts()) - 1;
    }

    /// <summary>The scale whose first validation unit <paramref name="workUnit"/> is, or -1.</summary>
    public int ScaleValidatedAt(int workUnit)
    {
        if (workUnit == _smallValidationBase()) return WatershedsStreamScale.Small;
        if (workUnit == _largeValidationBase()) return WatershedsStreamScale.Large;
        int massive = _massiveValidationBase();
        return massive >= 0 && workUnit == massive ? WatershedsStreamScale.Massive : -1;
    }

    private int PathBase(int scale) => scale switch
    {
        WatershedsStreamScale.Small => _smallPathBase(),
        WatershedsStreamScale.Large => _largePathBase(),
        _ => _massivePathBase(),
    };

    private int ValidationBase(int scale) => scale switch
    {
        WatershedsStreamScale.Small => _smallValidationBase(),
        WatershedsStreamScale.Large => _largeValidationBase(),
        _ => _massiveValidationBase(),
    };

    // ---------------------------------------------------------------- the cross-scale buffer

    /// <summary>
    /// The drain of the first valid stream of <paramref name="coarseScale"/> within the buffer of the coarse chunk
    /// <paramref name="parent"/>, looking at the streams through that chunk and then through each chunk of the
    /// influence diamond around it, in Watersheds' order, and at each chunk's streams by drain (see the class
    /// remarks); null when there is none.
    /// </summary>
    /// <param name="coarseScale">The coarser scale, as Watersheds numbers scales.</param>
    /// <param name="storage">Watersheds' chunk storage.</param>
    /// <param name="parent">The coarse chunk.</param>
    /// <param name="excluded">The drain of a stream not to count (the finer stream's own ancestor), or null.</param>
    public (int X, int Z)? BufferingStream(int coarseScale, object storage, (int X, int Z) parent, (int X, int Z)? excluded)
    {
        WatershedsStreamScale scale = _scales[coarseScale];
        (sbyte Dx, sbyte Dz)[] diamond = _influenceDiamond();
        int buffer = _buffer();
        var seen = new HashSet<(int X, int Z)>();
        for (int i = -1; i < diamond.Length; i++)
        {
            (int X, int Z) at = i < 0 ? parent : (parent.X + diamond[i].Dx, parent.Z + diamond[i].Dz);
            if (scale.Chunk(storage, at.X, at.Z) is not { } chunk) continue;

            (int X, int Z)[] drains = scale.PathsThrough(chunk);
            Array.Sort(drains);
            foreach ((int X, int Z) drain in drains)
            {
                if (!seen.Add(drain) || drain == excluded) continue;
                if (scale.Chunk(storage, drain.X, drain.Z) is not { } drainChunk
                    || scale.DrainStream(drainChunk) is not { } stream || scale.Status(stream) != scale.StatusValid)
                    continue;
                foreach ((int x, int z) in scale.Path(stream))
                    if (Math.Abs(x - parent.X) + Math.Abs(z - parent.Z) <= buffer)
                        return drain;
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- building

    private static System.Func<T> Required<T>(string typeName, string property) =>
        WatershedsDependencies.Getter<T>(typeName, property) ?? throw new MissingMemberException(typeName, property);

    private static System.Func<object, object> Read(Type type, FieldInfo field)
    {
        ParameterExpression o = Expression.Parameter(typeof(object));
        return Expression.Lambda<System.Func<object, object>>(
            Expression.Convert(Expression.Field(Expression.Convert(o, type), field), typeof(object)), o).Compile();
    }
}
