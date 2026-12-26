using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Answers Algernon's Terrain Sampler from the model.
///
/// The sampler predicts a column's height for other mods without generating it, by running its own
/// copy of vanilla's terrain noise - so in a world this mod generates, every height it gave was
/// vanilla's landscape, not the one being built. The only generator it knows to defer to is
/// Watersheds. Its own climate, rainfall and vegetation already come out right, because it reads them
/// from the world's map layers, which this mod replaces; Watersheds' come from its own climate reads,
/// which the Watersheds companion mod hands the world's climate map.
///
/// So only the height is taken over, wherever the sampler can get one:
/// <list type="bullet">
/// <item><b>Its public entry points</b>, <c>TerrainSamplerMod.GetBlockColumnHeight</c> and
/// <c>SampleColumn</c>, which other mods call (Fast Map's Pregen layer draws undiscovered terrain from
/// <c>SampleColumn</c>). With Watersheds installed the sampler hands both to Watersheds rather than its
/// own generator, and Watersheds answers them from its own landform noise - the terrain it would have
/// made, not the model's - so the height is answered here before either generator is reached:
/// <c>GetBlockColumnHeight</c> outright, <c>SampleColumn</c> by replacing the height in whatever sample
/// the sampler made, whose climate and vegetation come from the world's climate (the map layers, or
/// with Watersheds the companion's climate reads).</item>
/// <item><b>Its own generator</b>, <c>TerrainSamplerGenTerra.GetBlockColumnHeight</c>, and its
/// <c>SampleColumn</c> when it has not been handed a height already, for anything that calls the
/// generator directly; and so that a sample made without Watersheds reads its climate at the model's
/// height.</item>
/// </list>
/// 1.2.0 - the version ChunkLOD requires, and draws its placeholder LODs from - has only the generator's
/// <c>GetBlockColumnHeight</c> and the mod's, and keeps <c>WorldMapCoordinate</c> in another namespace,
/// so the coordinate type is taken from the method rather than named, and everything else is optional.
/// The answer is <see cref="TerrainDiffusionProvider.SampleSurfaceY"/> in the mode
/// <c>terrainSamplerHeight</c> sets: the terrain tile from memory, else the tile database, else the
/// model ("full"); the coarse model alone ("coarse"); or the tile only where it is already in memory or
/// the tile database ("stored").
///
/// A full answer builds the model's terrain tile around the position, which is a model run for any
/// ground not generated yet, and the caller waits for it.
/// </summary>
public static class TerrainSamplerCompat
{
    /// <summary>The sampler's mod ID.</summary>
    private const string SamplerModId = "algernonsterrainsampler";

    /// <summary>Owns the patches, so <see cref="Uninstall"/> removes only these.</summary>
    private const string HarmonyId = "vsterraindiffusion.terrainsampler";

    /// <summary>The patcher, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>The world's terrain, which answers the heights.</summary>
    private static TerrainDiffusionProvider _provider;

    /// <summary>The coordinate type's X property.</summary>
    private static PropertyInfo _x;

    /// <summary>The coordinate type's Z property.</summary>
    private static PropertyInfo _z;

    /// <summary>The <c>Height</c> of the sampler's column sample, which <see cref="AfterSampleColumn"/> replaces.</summary>
    private static PropertyInfo _sampleHeight;

    /// <summary>Whether the sampler's heights are coming from the model.</summary>
    public static bool Installed => _harmony != null && _provider != null;

    /// <summary>
    /// Patches the sampler's height methods, if the sampler is installed. Failing to is logged, not fatal.
    /// </summary>
    /// <param name="api">The server.</param>
    /// <param name="provider">The world's terrain.</param>
    public static void Install(ICoreServerAPI api, TerrainDiffusionProvider provider)
    {
        if (!api.ModLoader.IsModEnabled(SamplerModId)) return;

        // The provider is per world; the patches are per process.
        _provider = provider;
        if (_harmony != null) return;

        try
        {
            Type genTerra = AccessTools.TypeByName("AlgernonsTerrainSampler.TerrainSamplerGenTerra");
            Type samplerMod = AccessTools.TypeByName("AlgernonsTerrainSampler.TerrainSamplerMod");
            MethodInfo height = CoordinateMethod(genTerra, "GetBlockColumnHeight");
            Type coordinate = height?.GetParameters()[0].ParameterType;
            MethodInfo sample = coordinate == null
                ? null
                : AccessTools.Method(genTerra, "SampleColumn", new[] { coordinate, typeof(int?) });
            MethodInfo modHeight = CoordinateMethod(samplerMod, "GetBlockColumnHeight");
            MethodInfo modSample = CoordinateMethod(samplerMod, "SampleColumn");
            _x = coordinate == null ? null : AccessTools.Property(coordinate, "X");
            _z = coordinate == null ? null : AccessTools.Property(coordinate, "Z");
            _sampleHeight = modSample == null ? null : AccessTools.Property(modSample.ReturnType, "Height");
            if (height == null || _x == null || _z == null)
                throw new MissingMethodException("TerrainSamplerGenTerra.GetBlockColumnHeight(WorldMapCoordinate)");

            _harmony = new Harmony(HarmonyId);
            var answerHeight = new HarmonyMethod(typeof(TerrainSamplerCompat), nameof(BeforeGetBlockColumnHeight));
            _harmony.Patch(height, prefix: answerHeight);
            if (sample != null)
                _harmony.Patch(sample, prefix: new HarmonyMethod(typeof(TerrainSamplerCompat), nameof(BeforeSampleColumn)));
            if (modHeight != null) _harmony.Patch(modHeight, prefix: answerHeight);
            if (modSample != null && _sampleHeight is { CanWrite: true } && _sampleHeight.PropertyType == typeof(int))
                _harmony.Patch(modSample, postfix: new HarmonyMethod(typeof(TerrainSamplerCompat), nameof(AfterSampleColumn)));
            if (modSample != null)
            {
                _harmony.Patch(modSample,
                    prefix: new HarmonyMethod(typeof(TerrainSamplerCompat), nameof(EnterSampler)),
                    finalizer: new HarmonyMethod(typeof(TerrainSamplerCompat), nameof(LeaveSampler)));
            }

            api.Logger.Notification(
                "[{0}] Algernon's Terrain Sampler {1} is installed; its heights now come from the model ({2}).",
                DiffusionPaths.ModId, api.ModLoader.GetMod(SamplerModId)?.Info.Version ?? "?",
                DiffusionConfig.Instance.TerrainSamplerHeight);
        }
        catch (Exception e)
        {
            _harmony?.UnpatchAll(HarmonyId);
            _harmony = null;
            api.Logger.Warning(
                "[{0}] Algernon's Terrain Sampler could not be patched, so it will keep reporting vanilla terrain " +
                "heights rather than this world's: {1}", DiffusionPaths.ModId, e.Message);
        }
    }

    /// <summary>Removes the patches.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _provider = null;
    }

    /// <summary>
    /// A public instance method of <paramref name="type"/> taking a single <c>WorldMapCoordinate</c>, whichever
    /// namespace that type is in, or null.
    /// </summary>
    /// <param name="type">The sampler's type, or null when it was not found.</param>
    /// <param name="name">The method's name.</param>
    private static MethodInfo CoordinateMethod(Type type, string name) => type == null ? null : Array.Find(
        type.GetMethods(BindingFlags.Instance | BindingFlags.Public),
        m => m.Name == name && m.GetParameters() is { Length: 1 } p && p[0].ParameterType.Name == "WorldMapCoordinate");

    /// <summary>
    /// The surface Y the model gives a <c>WorldMapCoordinate</c>, in the configured sampler mode. Tiles it makes are
    /// the sampler's (<see cref="TerrainCallerKind.TerrainSampler"/>): its own share of the device, behind none of
    /// world generation's and never holding it up.
    /// </summary>
    private static int Height(object coordinate)
    {
        using (TerrainCaller.ActingFor(TerrainCallerKind.TerrainSampler))
        {
            return _provider.SampleSurfaceY((int)_x.GetValue(coordinate), (int)_z.GetValue(coordinate),
                DiffusionConfig.Instance.TerrainSamplerHeight switch
                {
                    "coarse" => SurfaceSampleMode.Coarse,
                    "stored" => SurfaceSampleMode.Stored,
                    _ => SurfaceSampleMode.Full
                });
        }
    }

    /// <summary>
    /// Harmony prefix of the sampler's public <c>SampleColumn</c>: everything the sample reads from this mod -
    /// through Watersheds' answers too, when the sampler hands it the column - is the sampler's, until
    /// <see cref="LeaveSampler"/>.
    /// </summary>
    private static void EnterSampler(out TerrainCallerKind __state) =>
        __state = TerrainCaller.Enter(TerrainCallerKind.TerrainSampler);

    /// <summary>Harmony finalizer pairing <see cref="EnterSampler"/>, run whether the sample returned or threw.</summary>
    private static void LeaveSampler(TerrainCallerKind __state) => TerrainCaller.Leave(__state);

    /// <summary>
    /// Harmony prefix of both <c>GetBlockColumnHeight</c>s: the whole answer, so neither the sampler's vanilla
    /// noise nor Watersheds' is ever asked.
    /// </summary>
    private static bool BeforeGetBlockColumnHeight(object[] __args, ref int __result)
    {
        if (_provider == null) return true;
        __result = Height(__args[0]);
        return false;
    }

    /// <summary>
    /// Harmony prefix: hands <c>SampleColumn</c> the height as if the caller had overridden it,
    /// which is the sampler's own path for another mod's terrain. It then reads climate and
    /// vegetation at that height as usual, and skips its vanilla sea-level adjustment.
    /// </summary>
    private static void BeforeSampleColumn(object[] __args)
    {
        if (_provider == null || __args[1] != null) return;
        __args[1] = (int?)Height(__args[0]);
    }

    /// <summary>
    /// Harmony postfix of the sampler's public <c>SampleColumn</c>: puts the model's height in the sample,
    /// whichever generator made the rest of it. The sample is a readonly struct; Harmony hands it over
    /// boxed, so its init-only <c>Height</c> is set on the box, which Harmony unboxes into the result.
    /// </summary>
    private static void AfterSampleColumn(object[] __args, ref object __result)
    {
        if (_provider == null || __result == null) return;
        _sampleHeight.SetValue(__result, Height(__args[0]));
    }
}
