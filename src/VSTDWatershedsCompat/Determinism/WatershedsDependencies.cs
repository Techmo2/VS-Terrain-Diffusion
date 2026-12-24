using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// What the patches that add to Algernon's Watersheds' work-unit dependencies share: its dependency type, a compiled
/// constructor for it, readers for its layout and settings, and the transpiler step that hands each executor's
/// dependencies to a patch.
/// </summary>
/// <remarks>
/// <para>Watersheds' scheduler runs a chunk's work unit once the chunk's four neighbours have finished the unit before
/// it and every <c>ExtendedDependency</c> its executor declares (chunk X, chunk Z, required work unit) has finished
/// too; it generates whatever is missing first. Each executor declares them in an iterator method,
/// <c>GetExtendedDependencies(chunkX, chunkZ, targetWorkUnit)</c>, which the scheduler enumerates in full each time
/// it checks a waiting chunk, checking each dependency as it is yielded. A patch can therefore add dependencies that
/// depend on what earlier ones guarantee: by the time it reads the data a dependency covers, the scheduler has
/// already checked that dependency, and a chunk only runs once a whole enumeration found nothing missing.</para>
///
/// <para>The work unit numbers run across scales (massive, then large, then small), so a dependency's scale follows
/// from its unit.</para>
/// </remarks>
internal static class WatershedsDependencies
{
    /// <summary>Watersheds' dependency type, a struct of chunk X, chunk Z and required work unit.</summary>
    public const string DependencyTypeName = "Watersheds.WorldGen.WatershedGenerationPipeline.WorkQueue.ExtendedDependency";

    /// <summary>Watersheds' work unit layout, whose static properties name each stage's first unit.</summary>
    public const string WorkUnitsTypeName = "Watersheds.WorldGen.WatershedGenerationPipeline.WorkQueue.WorkUnitDefinitions";

    /// <summary>Watersheds' config, whose static properties read the world's settings.</summary>
    public const string ConfigTypeName = "Watersheds.Config.WatershedsConfigAccess";

    /// <summary>Watersheds' cross-scale stream drains, which say whether massive streams branch.</summary>
    public const string CrossScaleTypeName = "Watersheds.WorldGen.WatershedGenerationPipeline.CrossScaleStreamDrains";

    /// <summary>
    /// Finds Watersheds' dependency type and compiles its constructor into <see cref="Factory{TDependency}"/>.
    /// </summary>
    /// <returns>The type, or null when Watersheds no longer has it in the expected shape.</returns>
    public static Type PrepareDependencyType()
    {
        Type type = AccessTools.TypeByName(DependencyTypeName);
        ConstructorInfo constructor = type?.GetConstructor([typeof(int), typeof(int), typeof(int)]);
        if (constructor == null) return null;
        AccessTools.Method(typeof(WatershedsDependencies), nameof(PrepareFactory))
                   .MakeGenericMethod(type).Invoke(null, [constructor]);
        return type;
    }

    /// <summary>Makes Watersheds' dependency structs from chunk X, chunk Z and work unit.</summary>
    /// <typeparam name="TDependency">Watersheds' dependency struct.</typeparam>
    public static class Factory<TDependency>
    {
        /// <summary>The constructor, compiled; set by <see cref="PrepareDependencyType"/>.</summary>
        public static System.Func<int, int, int, TDependency> Create;
    }

    /// <summary>Compiles <paramref name="constructor"/> into <see cref="Factory{TDependency}.Create"/>.</summary>
    /// <typeparam name="TDependency">Watersheds' dependency struct.</typeparam>
    /// <param name="constructor">Its (chunk X, chunk Z, required work unit) constructor.</param>
    private static void PrepareFactory<TDependency>(ConstructorInfo constructor)
    {
        ParameterExpression x = Expression.Parameter(typeof(int)), z = Expression.Parameter(typeof(int)),
                            unit = Expression.Parameter(typeof(int));
        Factory<TDependency>.Create = Expression
            .Lambda<System.Func<int, int, int, TDependency>>(Expression.New(constructor, x, z, unit), x, z, unit)
            .Compile();
    }

    /// <summary>A delegate reading a static property of a Watersheds type; null if either is missing.</summary>
    /// <typeparam name="T">The property's type.</typeparam>
    /// <param name="typeName">The type's full name.</param>
    /// <param name="property">The property's name.</param>
    public static System.Func<T> Getter<T>(string typeName, string property)
    {
        MethodInfo getter = AccessTools.DeclaredProperty(AccessTools.TypeByName(typeName), property)?.GetMethod;
        return getter is { IsStatic: true } && getter.ReturnType == typeof(T)
            ? (System.Func<T>)getter.CreateDelegate(typeof(System.Func<T>))
            : null;
    }

    /// <summary>
    /// Transpiler step for an executor's <c>GetExtendedDependencies(chunkX, chunkZ, targetWorkUnit)</c>: before every
    /// return, passes the dependencies and the three arguments to <paramref name="wrapper"/>, a static
    /// <c>IEnumerable&lt;TDependency&gt; (IEnumerable&lt;TDependency&gt;, int, int, int)</c>, whose result is returned
    /// instead.
    /// </summary>
    /// <param name="instructions">The method's body.</param>
    /// <param name="wrapper">The method to pass the dependencies through, closed over the dependency type.</param>
    /// <param name="wrapped">Counts the returns rewritten.</param>
    public static IEnumerable<CodeInstruction> PassReturnsThrough(IEnumerable<CodeInstruction> instructions,
        MethodInfo wrapper, Action wrapped)
    {
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Ret)
            {
                // The return's labels move to the first inserted instruction, so branches to it still return here.
                yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(instruction);
                yield return new CodeInstruction(OpCodes.Ldarg_2);
                yield return new CodeInstruction(OpCodes.Ldarg_3);
                yield return new CodeInstruction(OpCodes.Call, wrapper);
                wrapped();
            }
            yield return instruction;
        }
    }
}
