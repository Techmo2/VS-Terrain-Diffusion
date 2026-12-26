using System;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using VSTerrainDiffusion.WorldGen;

namespace VSTDWatershedsCompat.Routing;

/// <summary>
/// The rainfall Algernon's Watersheds (7.0.6) routes its streams by while they are drawn into the model: the
/// model's, from the coarse map alone (<see cref="RoutingClimate"/>).
/// </summary>
/// <remarks>
/// <para><b>Where Watersheds reads rainfall.</b> Once per small chunk, for the flow its slope sends downhill
/// (<c>SmallSlopeSampleStage.CalculateSlopeMagnitude</c>): rainfall, 0 to 1, at the chunk's centre column, times the
/// slope's magnitude clamped to 15. The rainfall came from the game's climate where the chunk's map region was
/// loaded, and otherwise from Watersheds' own climate map (vanilla's climate noise, not the model's) with vanilla's
/// altitude and shore bonus, so a chunk's flow depended on what happened to be loaded when it was routed. The first
/// of the two also reads terrain tiles, which wait for these very streams.</para>
///
/// <para><b>Replacement.</b> The routing rainfall at the same column, times the same clamped magnitude. No altitude
/// bonus: the model's climate has its altitude in it already, and the game's climate map gives none either. It reads
/// only the coarse map, on the calling thread, so it never waits on the terrain or on a lock that a thread waiting
/// for terrain holds. Only routing reads it: everything else in the game keeps the full climate.</para>
/// </remarks>
internal static class WatershedsRoutingRainfall
{
    /// <summary>The Harmony instance id, kept apart from this mod's other patches.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-rainfall";

    /// <summary>Watersheds' small-chunk slope stage, by full name.</summary>
    private const string StageTypeName =
        "Watersheds.WorldGen.WatershedGenerationPipeline.SlopeSampleStages.Small.SmallSlopeSampleStage";

    /// <summary>The method that weighs a chunk's slope by its rainfall.</summary>
    private const string MethodName = "CalculateSlopeMagnitude";

    /// <summary>Blocks along a chunk's side.</summary>
    private const int ChunkBlocks = 32;

    /// <summary>The largest slope magnitude Watersheds lets a chunk send downhill.</summary>
    private const float MaxSlopeMagnitude = 15f;

    /// <summary>The patch, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The rainfall streams are routed by, while installed.</summary>
    private static RoutingClimate _climate;

    /// <summary>Reads a slope stage's current chunk, X and Z.</summary>
    private static Func<object, int> _chunkX, _chunkZ;

    /// <summary>Reads a <c>Slope</c>'s magnitude.</summary>
    private static Func<object, double> _magnitude;

    /// <summary>
    /// Routes Watersheds' streams by <paramref name="climate"/>. Must run before Watersheds routes any chunk, whose
    /// flows it keeps; safe to call again, for the next world.
    /// </summary>
    /// <param name="climate">The world's routing rainfall.</param>
    /// <param name="failure">Why it could not be installed.</param>
    /// <returns>Whether it is installed.</returns>
    public static bool TryInstall(RoutingClimate climate, out string failure)
    {
        Uninstall();

        Type stage = AccessTools.TypeByName(StageTypeName);
        MethodInfo method = stage == null ? null : AccessTools.DeclaredMethod(stage, MethodName);
        FieldInfo chunk = stage == null ? null : AccessTools.DeclaredField(stage, "chunkCoordinate");
        ParameterInfo[] parameters = method?.GetParameters();
        if (method == null || chunk == null || method.IsStatic || method.ReturnType != typeof(float) || parameters.Length != 1)
        {
            failure = "its slope stage no longer weighs a chunk's slope by rainfall the way this mod replaces";
            return false;
        }

        _chunkX = CompileReader<int>(chunk, "X");
        _chunkZ = CompileReader<int>(chunk, "Z");
        _magnitude = CompileReader<double>(parameters[0].ParameterType, "Magnitude");
        if (_chunkX == null || _chunkZ == null || _magnitude == null)
        {
            failure = "its slope stage no longer carries chunks and slopes the way this mod reads them";
            return false;
        }

        try
        {
            _climate = climate;
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(method, prefix: new HarmonyMethod(typeof(WatershedsRoutingRainfall), nameof(BeforeSlopeMagnitude)));
        }
        catch (Exception e)
        {
            Uninstall();
            failure = "its slope stage could not be patched: " + e.Message;
            return false;
        }

        failure = null;
        return true;
    }

    /// <summary>Removes the patch. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _climate = null;
    }

    /// <summary>Whether the patch is installed, for <c>/tdiff status</c>.</summary>
    public static string Describe() => _harmony == null ? null : "coarse map";

    /// <summary>
    /// Replaces <c>CalculateSlopeMagnitude</c>: the routing rainfall at the chunk's centre column, 0 to 1, times the
    /// slope's magnitude clamped as Watersheds clamps it.
    /// </summary>
    private static bool BeforeSlopeMagnitude(object __instance, object[] __args, ref float __result)
    {
        int blockX = _chunkX(__instance) * ChunkBlocks + ChunkBlocks / 2;
        int blockZ = _chunkZ(__instance) * ChunkBlocks + ChunkBlocks / 2;
        float rainfall = _climate.RainfallAt(blockX, blockZ) / 255f;
        __result = rainfall * Math.Clamp((float)_magnitude(__args[0]), 0f, MaxSlopeMagnitude);
        return false;
    }

    /// <summary>
    /// Compiles a reader of <c>instance.field.member</c> off an instance of the field's declaring type, or null when
    /// the field's type has no readable <paramref name="member"/> of type <typeparamref name="T"/>.
    /// </summary>
    private static Func<object, T> CompileReader<T>(FieldInfo field, string member)
    {
        ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
        Expression value = Expression.Field(Expression.Convert(instance, field.DeclaringType!), field);
        return CompileMember<T>(instance, value, member);
    }

    /// <summary>
    /// Compiles a reader of <c>instance.member</c> off an instance of <paramref name="type"/>, or null when it has no
    /// readable <paramref name="member"/> of type <typeparamref name="T"/>.
    /// </summary>
    private static Func<object, T> CompileReader<T>(Type type, string member)
    {
        ParameterExpression instance = Expression.Parameter(typeof(object), "instance");
        return CompileMember<T>(instance, Expression.Convert(instance, type), member);
    }

    /// <summary>Compiles <c>owner.member</c> as a reader taking <paramref name="instance"/>, or null.</summary>
    private static Func<object, T> CompileMember<T>(ParameterExpression instance, Expression owner, string member)
    {
        MemberInfo found = (MemberInfo)owner.Type.GetProperty(member, BindingFlags.Instance | BindingFlags.Public)
                           ?? owner.Type.GetField(member, BindingFlags.Instance | BindingFlags.Public);
        Type memberType = found switch
        {
            PropertyInfo { CanRead: true } property => property.PropertyType,
            FieldInfo field => field.FieldType,
            _ => null
        };
        if (memberType != typeof(T)) return null;
        return Expression.Lambda<Func<object, T>>(Expression.PropertyOrField(owner, member), instance).Compile();
    }
}
