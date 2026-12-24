using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Vintagestory.API.Common;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// Makes Algernon's Watersheds combine the streams over a block column the same way whatever order its hash sets
/// hand them out in.
/// </summary>
/// <remarks>
/// <para>A chunk records the streams whose valleys reach it in hash sets (<c>StreamsInfluencingThisChunk</c> and its
/// large and massive counterparts), enumerated in insertion order: the order workers validated them, or for a set
/// read from the database, the order it was saved. The first of equal streams wins in three places:</para>
/// <list type="bullet">
/// <item><b>Terrain.</b> Each column takes the stream lowering it most as dominant; its influence, width and bed, bank
/// and valley weights shape the column (<c>TerrainGenerationLib.DominantStreamSample.Fold</c>). Ties kept the first,
/// so columns where two valleys meet could differ by a block between generations.</item>
/// <item><b>Water.</b> Each column's water surface comes from the stream lowering it most, first of equals
/// (<c>WatershedsGenTerra.BuildDominantWaterSurfaceByColumn</c>); water and bank blocks are then placed in queue
/// order, which follows the sets.</item>
/// <item><b>Block layers.</b> The surface pass and the tree, plant and block placement checks read a chunk's stream
/// maps as lists filled from the sets (<c>StreamInfluenceSampling.CollectStreamMapsInfluencingChunk</c>); the bed
/// weight for bed blocks is again first of equals (<c>StrongestStreamInfluence</c>).</item>
/// </list>
///
/// <para>Fixed orders:</para>
/// <list type="bullet">
/// <item>Terrain: of streams lowering a column equally, the dominant one has the larger influence, then width, then
/// bed, bank and valley weight: everything the dominant stream passes on, so streams equal by that measure shape the
/// column identically. A transpiler adds the comparison where <c>Fold</c> would keep its current stream.</item>
/// <item>Water: the column list is sorted by column, then stream (scale, then drain), before surfaces are chosen and
/// blocks placed.</item>
/// <item>Block layers: the stream map lists are sorted by stream (scale, then drain) once filled.</item>
/// </list>
/// <para>Each fix is order-independent alone; they install together for simplicity. All targets are non-generic
/// (<c>StrongestStreamInfluence.ConsiderStreamMaps</c>, generic, is fixed through its lists).</para>
/// </remarks>
public static class WatershedsStreamOrder
{
    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-stream-order";

    private const string LibTypeName = "Watersheds.WorldGen.Terrain.TerrainGenerationLib";
    private const string GenTerraTypeName = "Watersheds.WorldGen.Terrain.WatershedsGenTerra";
    private const string SamplingTypeName = "Watersheds.Patches.StreamInfluenceSampling";
    private const string SampleTypeName = "Watersheds.WorldGen.StreamSystems.StreamMapping.StreamMapSample";
    private const string StreamSystemMapTypeName = "Watersheds.WorldGen.StreamSystems.StreamMapping.StreamMap`1";
    private const string StreamMapTypeName = "Watersheds.WorldGen.StreamSystems.StreamMapping.StreamMapBase`1";
    private const string SampleWithStreamTypeName = "Watersheds.WorldGen.StreamSystems.StreamMapping.StreamMapSampleWithStream`1";

    /// <summary>The sample fields the dominant stream passes on, in tie-break order, after the lowering itself.</summary>
    private static readonly string[] SampleFields =
        ["totalHeightDisplacement", "streamInfluenceOnTerrain", "WidthFactor", "bedAlpha", "bankAlpha", "valleyAlpha"];

    /// <summary>Where <c>Fold</c> keeps each of <see cref="SampleFields"/> for its dominant stream.</summary>
    private static readonly string[] DominantFields =
        ["dominantHeightDisplacement", "StreamInfluence", "StreamWidthFactor", "BedAlpha", "BankAlpha", "ValleyAlpha"];

    /// <summary>The coordinate type names of Watersheds' scales, by this mod's scale number.</summary>
    private static readonly string[] CoordinateTypeNames =
    [
        "Watersheds.WorldGen.Coordinates.MassiveChunkMapCoordinate",
        "Watersheds.WorldGen.Coordinates.LargeChunkMapCoordinate",
        "Watersheds.WorldGen.Coordinates.SmallChunkMapCoordinate",
    ];

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The fields read by the <c>Fold</c> transpiler, for the sample and the dominant stream.</summary>
    private static FieldInfo[] _sampleFields, _dominantFields;

    /// <summary>Whether the transpiler found the comparison it extends.</summary>
    private static bool _tieBreakAdded;

    /// <summary>Sorts a <c>List&lt;BlockColumnWaterInfo&gt;</c> by column, then stream.</summary>
    private static Action<object> _sortWaterColumns;

    /// <summary>Sort the three stream map lists of <c>CollectStreamMapsInfluencingChunk</c> by drain.</summary>
    private static Action<object>[] _sortStreamMaps;

    /// <summary>Each stream map or sample type's stream, as (scale, drain X, drain Z).</summary>
    private static readonly ConcurrentDictionary<Type, System.Func<object, StreamKey>> KeyReaders = new();

    /// <summary>Patches the three places when Watersheds is installed; all or none.</summary>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

        try
        {
            Type lib = AccessTools.TypeByName(LibTypeName);
            Type dominant = lib == null ? null : AccessTools.Inner(lib, "DominantStreamSample");
            Type sample = AccessTools.TypeByName(SampleTypeName);
            MethodInfo fold = dominant == null ? null : AccessTools.DeclaredMethod(dominant, "Fold", [sample]);
            MethodInfo dominantWater = AccessTools.DeclaredMethod(AccessTools.TypeByName(GenTerraTypeName),
                "BuildDominantWaterSurfaceByColumn");
            MethodInfo collect = AccessTools.DeclaredMethod(AccessTools.TypeByName(SamplingTypeName),
                "CollectStreamMapsInfluencingChunk");
            if (fold == null || dominantWater == null || collect == null || collect.GetParameters().Length != 4)
            {
                Warn(api, "the methods that combine its streams have changed");
                return;
            }

            _sampleFields = Array.ConvertAll(SampleFields, name => AccessTools.DeclaredField(sample, name));
            _dominantFields = Array.ConvertAll(DominantFields, name => AccessTools.DeclaredField(dominant, name));
            if (Array.Exists(_sampleFields, field => field?.FieldType != typeof(float))
                || Array.Exists(_dominantFields, field => field?.FieldType != typeof(float)))
            {
                Warn(api, "its stream samples have changed");
                return;
            }
            _sortWaterColumns = WaterColumnSorter(dominantWater.GetParameters()[0].ParameterType);
            _sortStreamMaps = Array.ConvertAll(collect.GetParameters()[1..], parameter => StreamMapSorter(parameter.ParameterType));

            _harmony = new Harmony(HarmonyId);
            _tieBreakAdded = false;
            _harmony.Patch(fold, transpiler: Method(nameof(AddTieBreak)));
            if (!_tieBreakAdded)
            {
                Uninstall();
                Warn(api, "its dominant stream choice has changed");
                return;
            }
            _harmony.Patch(dominantWater, prefix: Method(nameof(SortWaterColumns)));
            _harmony.Patch(collect, postfix: Method(nameof(SortStreamMaps)));
        }
        catch (Exception e)
        {
            Uninstall();
            Warn(api, "its stream combination could not be patched: " + e.Message);
        }
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    // ---------------------------------------------------------------- terrain: the dominant stream

    /// <summary>
    /// Transpiler on <c>DominantStreamSample.Fold(sample)</c>: where the sample lowers the column no more than the
    /// dominant stream (<c>!(sample.totalHeightDisplacement &gt; dominantHeightDisplacement)</c>, then
    /// <c>return</c>), it still takes over when it lowers it exactly as much and <see cref="WinsTie"/>.
    /// </summary>
    private static IEnumerable<CodeInstruction> AddTieBreak(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        FieldInfo sampleTotal = _sampleFields[0], dominantTotal = _dominantFields[0];
        for (int i = 4; i < code.Count; i++)
        {
            // ldarg.1; ldfld totalHeightDisplacement; ldarg.0; ldfld dominantHeightDisplacement; bgt.un take
            if (!(code[i].opcode == OpCodes.Bgt_Un || code[i].opcode == OpCodes.Bgt_Un_S)
                || !code[i - 1].LoadsField(dominantTotal) || !code[i - 3].LoadsField(sampleTotal))
                continue;

            object take = code[i].operand;
            var tie = new List<CodeInstruction>();
            foreach (FieldInfo field in _sampleFields)
            {
                tie.Add(new CodeInstruction(OpCodes.Ldarg_1));
                tie.Add(new CodeInstruction(OpCodes.Ldfld, field));
            }
            foreach (FieldInfo field in _dominantFields)
            {
                tie.Add(new CodeInstruction(OpCodes.Ldarg_0));
                tie.Add(new CodeInstruction(OpCodes.Ldfld, field));
            }
            tie.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WatershedsStreamOrder), nameof(WinsTie))));
            tie.Add(new CodeInstruction(OpCodes.Brtrue, take));
            code.InsertRange(i + 1, tie);
            _tieBreakAdded = true;
            break;
        }
        return code;
    }

    /// <summary>
    /// Whether a stream lowering the column exactly as much as the dominant one replaces it: the larger influence,
    /// then width, then bed, bank and valley weight. With the original rule (strictly more lowering wins) this
    /// makes the dominant stream the greatest under one total order, whatever order the streams come in.
    /// </summary>
    private static bool WinsTie(float total, float influence, float width, float bed, float bank, float valley,
        float dominantTotal, float dominantInfluence, float dominantWidth, float dominantBed, float dominantBank,
        float dominantValley)
    {
        if (total != dominantTotal) return false;
        if (influence != dominantInfluence) return influence > dominantInfluence;
        if (width != dominantWidth) return width > dominantWidth;
        if (bed != dominantBed) return bed > dominantBed;
        if (bank != dominantBank) return bank > dominantBank;
        return valley > dominantValley;
    }

    // ---------------------------------------------------------------- water and block layers: sorted lists

    /// <summary>Prefix on <c>BuildDominantWaterSurfaceByColumn(waterColumns)</c>: sorts the list it and the
    /// placement after it read, by column, then stream.</summary>
    private static void SortWaterColumns(object __0)
    {
        if (__0 != null) _sortWaterColumns(__0);
    }

    /// <summary>Postfix on <c>CollectStreamMapsInfluencingChunk(chunk, small, large, massive)</c>: sorts each list
    /// of stream maps by drain.</summary>
    private static void SortStreamMaps(object __1, object __2, object __3)
    {
        if (__1 != null) _sortStreamMaps[0](__1);
        if (__2 != null) _sortStreamMaps[1](__2);
        if (__3 != null) _sortStreamMaps[2](__3);
    }

    /// <summary>A stream's identity: scale (this mod's numbering), then drain.</summary>
    private readonly record struct StreamKey(int Scale, int X, int Z) : IComparable<StreamKey>
    {
        public int CompareTo(StreamKey other)
        {
            if (Scale != other.Scale) return Scale.CompareTo(other.Scale);
            return X != other.X ? X.CompareTo(other.X) : Z.CompareTo(other.Z);
        }
    }

    /// <summary>A water column entry's place: the column (in Watersheds' chunk index order), then the stream.</summary>
    private readonly record struct WaterKey(int Column, StreamKey Stream) : IComparable<WaterKey>
    {
        public int CompareTo(WaterKey other) =>
            Column != other.Column ? Column.CompareTo(other.Column) : Stream.CompareTo(other.Stream);
    }

    /// <summary>
    /// Sorts a list by a key, computed once per item. Keys are unique (one entry per stream, or per stream and
    /// column), so the unstable sort's result does not depend on the order it starts in.
    /// </summary>
    private static void SortByKey<T, TKey>(List<T> items, System.Func<T, TKey> keyOf) where TKey : IComparable<TKey>
    {
        if (items.Count < 2) return;
        Span<T> span = CollectionsMarshal.AsSpan(items);
        var keys = new TKey[span.Length];
        for (int i = 0; i < span.Length; i++) keys[i] = keyOf(span[i]);
        keys.AsSpan().Sort(span);
    }

    /// <summary>
    /// Compiles a sorter for Watersheds' <c>List&lt;BlockColumnWaterInfo&gt;</c>: by the column's chunk index
    /// (<c>z * 32 + x</c>), then the stream its sample came from.
    /// </summary>
    private static Action<object> WaterColumnSorter(Type listType)
    {
        Type info = listType.GetGenericArguments()[0];
        ParameterExpression entry = Expression.Parameter(info);
        Expression column = Expression.Property(entry, "BlockColumnInChunkCoordinate");
        Expression index = Expression.Add(Expression.Multiply(Expression.Property(column, "Z"), Expression.Constant(32)),
            Expression.Property(column, "X"));
        Expression stream = Expression.Call(AccessTools.Method(typeof(WatershedsStreamOrder), nameof(SampleStream)),
            Expression.Convert(Expression.Property(entry, "StreamSample"), typeof(object)));
        Delegate keyOf = Expression.Lambda(typeof(System.Func<,>).MakeGenericType(info, typeof(WaterKey)),
            Expression.New(typeof(WaterKey).GetConstructor([typeof(int), typeof(StreamKey)]), index, stream), entry).Compile();
        return Sorter(listType, info, typeof(WaterKey), keyOf);
    }

    /// <summary>Compiles a sorter for a <c>List&lt;SmallStreamMap&gt;</c> (or large, or massive), by drain.</summary>
    private static Action<object> StreamMapSorter(Type listType)
    {
        Type map = listType.GetGenericArguments()[0];
        System.Func<object, StreamKey> read = StreamMapKey(map);
        ParameterExpression entry = Expression.Parameter(map);
        Delegate keyOf = Expression.Lambda(typeof(System.Func<,>).MakeGenericType(map, typeof(StreamKey)),
            Expression.Invoke(Expression.Constant(read), Expression.Convert(entry, typeof(object))), entry).Compile();
        return Sorter(listType, map, typeof(StreamKey), keyOf);
    }

    /// <summary>Binds <see cref="SortByKey{T,TKey}"/> to a list type, behind an untyped call.</summary>
    private static Action<object> Sorter(Type listType, Type item, Type key, Delegate keyOf)
    {
        ParameterExpression list = Expression.Parameter(typeof(object));
        MethodInfo sort = AccessTools.Method(typeof(WatershedsStreamOrder), nameof(SortByKey)).MakeGenericMethod(item, key);
        return Expression.Lambda<Action<object>>(
            Expression.Call(sort, Expression.Convert(list, listType), Expression.Constant(keyOf)), list).Compile();
    }

    /// <summary>The stream a column sample came from (<c>StreamMapSampleWithStream.SampledStream</c>, its stream
    /// system's main stream); a sample without one sorts last.</summary>
    private static StreamKey SampleStream(object sample) =>
        sample == null ? new StreamKey(int.MaxValue, 0, 0) : KeyReaders.GetOrAdd(sample.GetType(), SampleKey)(sample);

    /// <summary>Compiles the stream key read for a sample type.</summary>
    private static System.Func<object, StreamKey> SampleKey(Type sampleType)
    {
        for (Type type = sampleType; type != null; type = type.BaseType)
        {
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != AccessTools.TypeByName(SampleWithStreamTypeName))
                continue;
            FieldInfo stream = AccessTools.DeclaredField(type, "SampledStream");
            System.Func<object, StreamKey> mapKey = StreamMapKey(stream.FieldType);
            System.Func<object, object> read = Expression.Lambda<System.Func<object, object>>(
                Expression.Convert(Expression.Field(Expression.Convert(Parameter, type), stream), typeof(object)),
                Parameter).Compile();
            return sample => read(sample) is { } map ? mapKey(map) : new StreamKey(int.MaxValue, 0, 0);
        }
        return _ => new StreamKey(int.MaxValue, 0, 0);
    }

    /// <summary>
    /// Compiles the stream key read for a stream map type: a stream system's map (<c>StreamMap&lt;TCoordinate&gt;</c>,
    /// what the lists hold), keyed by its main stream, or that main stream's map (<c>StreamMapBase&lt;TCoordinate&gt;</c>,
    /// what a sample names; the only kind there is). The scale comes from the coordinate type, the drain from
    /// <c>DrainX</c> and <c>DrainZ</c>; Watersheds keeps one map per drain and scale, so keys are unique.
    /// </summary>
    private static System.Func<object, StreamKey> StreamMapKey(Type mapType)
    {
        Type system = AccessTools.TypeByName(StreamSystemMapTypeName), single = AccessTools.TypeByName(StreamMapTypeName);
        Type closed = mapType;
        while (closed != null && !(closed.IsGenericType
                                   && (closed.GetGenericTypeDefinition() == system || closed.GetGenericTypeDefinition() == single)))
            closed = closed.BaseType;
        if (closed == null) throw new MissingMemberException(mapType.Name, "StreamMap");
        int scale = Array.IndexOf(CoordinateTypeNames, closed.GetGenericArguments()[0].FullName);
        if (scale < 0) throw new MissingMemberException(closed.GetGenericArguments()[0].Name, "scale");

        // The main stream's map, null-checked: (object o) => ((Map)o).MainStreamOfStreamSystem is { } main ? key : none.
        Expression map = Expression.Convert(Parameter, closed);
        Expression main = closed.GetGenericTypeDefinition() == system ? Expression.Property(map, "MainStreamOfStreamSystem") : map;
        ParameterExpression held = Expression.Variable(main.Type);
        ConstructorInfo key = typeof(StreamKey).GetConstructor([typeof(int), typeof(int), typeof(int)]);
        return Expression.Lambda<System.Func<object, StreamKey>>(
            Expression.Block([held],
                Expression.Assign(held, main),
                Expression.Condition(Expression.Equal(held, Expression.Constant(null, main.Type)),
                    Expression.New(key, Expression.Constant(int.MaxValue), Expression.Constant(0), Expression.Constant(0)),
                    Expression.New(key, Expression.Constant(scale), Expression.Property(held, "DrainX"),
                        Expression.Property(held, "DrainZ")))),
            Parameter).Compile();
    }

    /// <summary>The untyped parameter of the compiled readers.</summary>
    private static readonly ParameterExpression Parameter = Expression.Parameter(typeof(object));

    // ---------------------------------------------------------------- helpers

    /// <summary>One of this class's patch methods.</summary>
    private static HarmonyMethod Method(string name) => new(AccessTools.Method(typeof(WatershedsStreamOrder), name));

    /// <summary>Logs that columns where streams meet may differ between generations, and why.</summary>
    private static void Warn(ICoreAPI api, string reason) =>
        api.Logger.Warning(
            "[{0}] Algernon's Watersheds: {1}, so columns where its streams meet may differ by a block between two " +
            "generations of one world. Update this mod.", WatershedsCompatModSystem.ModId, reason);
}
