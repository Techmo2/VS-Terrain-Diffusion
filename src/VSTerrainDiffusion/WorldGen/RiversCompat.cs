using System;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Lets sneeze's Rivers run on modelled terrain.
///
/// Rivers normally generates the world itself: it prefixes <c>GenTerra.StartServerSide</c> so vanilla
/// never registers a terrain handler, and fills chunks from its own <c>NewGenTerra</c>. This mod
/// installs by finding vanilla's handler and taking its place, so with Rivers alone there is nothing
/// to replace and the game stops. With Watersheds installed the question never arises, because that
/// takes the handover path instead - which is why Rivers appeared to work only alongside it.
///
/// Rivers has a public seam for exactly this. <c>RiversApi.TurnOffGeneration</c> makes it stand
/// aside and leave vanilla's handler in place for someone else to take, and the rest of its API
/// hands out the river network so whoever does the filling can cut the channels. Everything else
/// Rivers does - gravel beaches, boat physics, flow rendering, the map layer - is patched
/// separately and keeps working.
///
/// So the arrangement is the mirror of the Watersheds one: there this mod hands its heights over,
/// here it keeps the filling and asks Rivers where the water goes.
///
/// All of it is by reflection. Rivers is not a build dependency and a world without it must not
/// notice this file exists.
/// </summary>
public static partial class RiversCompat
{
    /// <summary>Whether <see cref="TryInstall"/> has run, successfully or not.</summary>
    private static bool _resolved;

    /// <summary>Whether the per-chunk river samples can be asked for.</summary>
    private static bool _available;

    /// <summary>
    /// Whether the river network can be read (<see cref="ResolveNetwork"/>): its instance, regions,
    /// segments and samples. Needs nothing installed, so it holds alongside Watersheds too.
    /// </summary>
    private static bool _networkResolved;

    /// <summary>
    /// Whether the shape of Rivers' valleys has been read (<see cref="ResolveValleys"/>): their width,
    /// strength and noise. Like the network, needs nothing installed.
    /// </summary>
    private static bool _valleysResolved;

    /// <summary><c>RiversApi.GetRiverSamplesForChunkAndSetChunkRiverData</c>.</summary>
    private static MethodInfo _samplesForChunk;

    /// <summary>Reads a boxed <c>RiverSample.riverDistance</c>.</summary>
    private static System.Func<object, double> _riverDistance;

    /// <summary>Reads a boxed <c>RiverSample.bankFactor</c>.</summary>
    private static System.Func<object, double> _bankFactor;

    /// <summary>Rivers' own valley-width noise, so valleys match the ones it would cut. Bound once, called directly.</summary>
    private static System.Func<double, double, float> _valleyNoise;

    /// <summary>The <c>RiversApi</c> instance, for asking about the network ahead of generation.</summary>
    private static object _instance;

    /// <summary><c>RiversApi.GetRiverRegion</c>.</summary>
    private static MethodInfo _getRiverRegion;

    /// <summary><c>RiversApi.GetSegmentsInRangeOfChunk</c>.</summary>
    private static MethodInfo _getSegments;

    /// <summary>
    /// <c>RiversApi.SampleRiver(x, z, segments, region)</c> compiled once into a direct call that returns
    /// a <see cref="Sample"/>, since it is asked for every column of a chunk.
    /// </summary>
    private static System.Func<int, int, object, object, Sample> _sampleRiver;

    /// <summary>
    /// Rivers' <c>maxValleyWidth</c>: blocks from a river within which the ground is pulled down. Read once
    /// by <see cref="ResolveValleys"/>; Rivers loads its config before any world generates and never reloads it.
    /// </summary>
    private static double _maxValleyWidth;

    /// <summary>Rivers' <c>valleyStrengthMin</c>.</summary>
    private static float _valleyStrengthMin;

    /// <summary>Rivers' <c>valleyStrengthMax</c>.</summary>
    private static float _valleyStrengthMax;

    /// <summary>
    /// Rivers' <c>noiseExpansion</c>: how far the valley noise is stretched before clamping.
    /// </summary>
    private static float _noiseExpansion;

    /// <summary>Rivers' <c>heightBoost</c>: blocks above sea level a channel is centred on.</summary>
    private static int _heightBoost;

    /// <summary>
    /// Rivers' <c>topFactor</c>: how far above its centre a channel is cut, relative to below.
    /// </summary>
    private static float _topFactor;

    /// <summary>
    /// The world-height steps Rivers scales its ocean test by, kept so the threshold can be
    /// reported as the ocean map value a zone actually has to reach.
    /// </summary>
    private static int _oceanThresholdSteps = 1;

    /// <summary>This bridge's Harmony id, so its patches can be removed alone.</summary>
    private const string HarmonyId = "vsterraindiffusion.rivers";

    /// <summary>The patches on Rivers, or null.</summary>
    private static Harmony _harmony;

    /// <summary>True once the bridge is up and river samples can be asked for.</summary>
    public static bool Installed { get; private set; }

    /// <summary>Whether Rivers is loaded in this world at all.</summary>
    public static bool IsPresent(ICoreAPI api) =>
        api?.ModLoader?.IsModEnabled("rivers") == true || ResolveType() != null;

    /// <summary>Rivers' API type, or null without Rivers.</summary>
    /// <returns><c>Rivers.RiversApi</c>.</returns>
    private static Type ResolveType() => AccessTools.TypeByName("Rivers.RiversApi");

    /// <summary>
    /// Tells Rivers to leave terrain generation alone. Must run before any
    /// <c>StartServerSide</c>, because that is where Rivers decides whether vanilla's generator is
    /// allowed to register - so this is called from the mod's own <c>StartPre</c>.
    /// </summary>
    public static bool StandDown(ICoreAPI api)
    {
        Type riversApi = ResolveType();
        if (riversApi == null) return false;

        PropertyInfo flag = AccessTools.Property(riversApi, "TurnOffGeneration");
        if (flag == null)
        {
            api.Logger.Warning(
                "[{0}] Rivers is installed but does not have the switch this mod uses to take over " +
                "terrain generation from it. One of the two will have to be removed.",
                DiffusionPaths.ModId);
            return false;
        }

        flag.SetValue(null, true);
        return true;
    }

    /// <summary>
    /// Resolves the parts of Rivers needed to carve its channels. Failure is not fatal: the world is
    /// still modelled terrain, it just has no rivers in it, and saying so is better than refusing to
    /// start.
    /// </summary>
    public static void TryInstall(ICoreServerAPI api)
    {
        if (_resolved) return;
        _resolved = true;

        Type riversApi = ResolveType();
        Type configType = AccessTools.TypeByName("Rivers.RiverConfig");
        Type sampleType = AccessTools.TypeByName("Rivers.RiverSample");
        if (riversApi == null || configType == null || sampleType == null) return;

        try
        {
            // The network itself, for drawing it for the model and for keeping lakes off its channels.
            // Optional: without it the channels are still cut, just into terrain that did not expect them.
            ResolveNetwork(api);
            _samplesForChunk = AccessTools.Method(riversApi, "GetRiverSamplesForChunkAndSetChunkRiverData");
            _riverDistance ??= FieldReader(sampleType, "riverDistance");
            _bankFactor ??= FieldReader(sampleType, "bankFactor");

            object config = AccessTools.Property(configType, "Loaded")?.GetValue(null);
            if (_samplesForChunk == null || _riverDistance == null || _bankFactor == null || config == null) return;

            ScaleOceanThresholdForWorldHeight(api, configType, config);
            PatchRiverMouths(api, config);
            if (!ResolveValleys(api)) return;

            _available = true;
            Installed = true;
            api.Logger.Notification(
                "[{0}] Rivers is generating this world's rivers; their channels are cut into the model's terrain.",
                DiffusionPaths.ModId);
        }
        catch (Exception e)
        {
            api.Logger.Warning(
                "[{0}] Rivers is installed but could not be read, so this world will have no rivers: {1}",
                DiffusionPaths.ModId, e.Message);
        }
    }

    /// <summary>
    /// Resolves the parts of Rivers that say where its rivers run - its instance, a chunk's region and
    /// segments, and a column's sample - without changing anything Rivers does. Enough to draw the network
    /// for the model (<see cref="RiversRiverSource"/>) and to keep lakes off its channels; nothing is cut.
    /// Called by <see cref="TryInstall"/>, and on its own when Watersheds generates the world, because
    /// Watersheds then arranges the carving with Rivers itself. Safe to call more than once.
    /// </summary>
    /// <param name="api">The server, for the warning when the network cannot be read.</param>
    /// <returns>Whether the network can be read (<see cref="CanSampleNetwork"/>).</returns>
    public static bool ResolveNetwork(ICoreServerAPI api)
    {
        if (_networkResolved) return true;

        Type riversApi = ResolveType();
        Type sampleType = AccessTools.TypeByName("Rivers.RiverSample");
        if (riversApi == null || sampleType == null) return false;

        try
        {
            _riverDistance = FieldReader(sampleType, "riverDistance");
            _bankFactor = FieldReader(sampleType, "bankFactor");
            _instance = AccessTools.Property(riversApi, "Instance")?.GetValue(null);
            _getRiverRegion = AccessTools.Method(riversApi, "GetRiverRegion");
            _getSegments = AccessTools.Method(riversApi, "GetSegmentsInRangeOfChunk");
            _sampleRiver = SampleReader(AccessTools.Method(riversApi, "SampleRiver"), sampleType);
        }
        catch (Exception e)
        {
            api.Logger.Warning("[{0}] Rivers' river network could not be read: {1}", DiffusionPaths.ModId, e.Message);
            return false;
        }

        _networkResolved = _riverDistance != null && _bankFactor != null && _instance != null
                           && _getRiverRegion != null && _getSegments != null && _sampleRiver != null;
        return _networkResolved;
    }

    /// <summary>
    /// Reads how Rivers shapes its valleys - how far they reach, how strongly they pull the ground down,
    /// the noise that varies that - and where it centres its channels, so <see cref="ValleyHeight"/> can
    /// bring the model's ground down into them as Rivers' own terrain generator would. Changes nothing in
    /// Rivers. Called by <see cref="TryInstall"/>, and on its own when Watersheds generates the world:
    /// Watersheds shapes Rivers' valleys in its column builder and height sampler, which this mod answers
    /// in its place (<c>WatershedsCompat</c> in VSTDWatershedsCompat). Safe to call more than once.
    /// </summary>
    /// <param name="api">The server, for the warning when the valleys cannot be read.</param>
    /// <returns>Whether valleys can be shaped (<see cref="CanShapeValleys"/>).</returns>
    public static bool ResolveValleys(ICoreServerAPI api)
    {
        if (_valleysResolved) return true;

        Type riversApi = ResolveType();
        object config = LoadedConfig();
        if (riversApi == null || config == null) return false;

        try
        {
            // Rivers varies its valleys with a noise field of its own. Borrowing the same instance keeps
            // them identical to the ones its own generator, or Watersheds', would have shaped.
            object noise = AccessTools.Field(riversApi, "valleyNoise")?.GetValue(null);
            MethodInfo getNoise = noise == null
                ? null
                : AccessTools.Method(noise.GetType(), "GetNoise", new[] { typeof(double), typeof(double) });
            if (getNoise == null || getNoise.ReturnType != typeof(float))
            {
                api.Logger.Warning("[{0}] Rivers' valley noise could not be found, so its valleys are not shaped.",
                    DiffusionPaths.ModId);
                return false;
            }

            _valleyNoise = (System.Func<double, double, float>)Delegate.CreateDelegate(
                typeof(System.Func<double, double, float>), noise, getNoise);
            _maxValleyWidth = Read<double>(config, "maxValleyWidth");
            _valleyStrengthMin = Read<float>(config, "valleyStrengthMin");
            _valleyStrengthMax = Read<float>(config, "valleyStrengthMax");
            _noiseExpansion = Read<float>(config, "noiseExpansion");
            _heightBoost = Read<int>(config, "heightBoost");
            _topFactor = Read<float>(config, "topFactor");
        }
        catch (Exception e)
        {
            api.Logger.Warning("[{0}] Rivers' valley settings could not be read, so its valleys are not shaped: {1}",
                DiffusionPaths.ModId, e.Message);
            return false;
        }

        _valleysResolved = true;
        return true;
    }

    /// <summary>
    /// The installed Rivers' mod version, for a river input source's identity; "unknown" when it cannot be read.
    /// </summary>
    /// <param name="api">The server.</param>
    public static string ModVersion(ICoreAPI api) =>
        api?.ModLoader?.GetMod("rivers")?.Info?.Version ?? "unknown";

    /// <summary>
    /// Undoes the world-height scaling in Rivers' test for where the sea begins, so rivers reach it.
    ///
    /// <c>RiverRegion.SetZoneOceanicity</c> calls a 256-block zone sea, and stops routing through
    /// it, when the ocean map there passes <c>oceanThreshold</c> (30) after being multiplied by
    /// <c>(MapSizeY / 256) * 0.33333</c> - an integer division that grows with world height. At 256
    /// blocks tall that needs an ocean map value of 90 out of 255; at 1024 it needs 22, so a zone
    /// nine tenths land counts as sea and the river stops a whole zone short of the water. The
    /// threshold is calibrated for a 256-tall world, and this mod encourages much taller ones.
    ///
    /// Scaling the threshold by the same factor puts the test back where it was written, whatever
    /// the world height. A value the player has changed is scaled too, so their intent survives.
    /// </summary>
    private static void ScaleOceanThresholdForWorldHeight(ICoreServerAPI api, Type configType, object config)
    {
        FieldInfo threshold = AccessTools.Field(configType, "oceanThreshold");
        if (threshold == null) return;

        int steps = Math.Max(1, api.WorldManager.MapSizeY / 256);
        _oceanThresholdSteps = steps;
        if (steps == 1) return;

        float shipped = (float)threshold.GetValue(config);
        threshold.SetValue(config, shipped * steps);

        api.Logger.Notification(
            "[{0}] Rivers reaches the sea at an ocean map value of {1:0} however tall the world is; " +
            "at this height its own test would have settled for {2:0} and left rivers ending inland.",
            DiffusionPaths.ModId, shipped * steps / ((float)steps * 0.33333f), shipped / ((float)steps * 0.33333f));
    }

    /// <summary>Compiles a field getter once, so reading a sample is not a reflection call.</summary>
    private static System.Func<object, double> FieldReader(Type owner, string field)
    {
        FieldInfo info = AccessTools.Field(owner, field);
        if (info == null) return null;

        ParameterExpression boxed = Expression.Parameter(typeof(object), "sample");
        Expression read = Expression.Field(Expression.Unbox(boxed, owner), info);
        return Expression.Lambda<System.Func<object, double>>(
            Expression.Convert(read, typeof(double)), boxed).Compile();
    }

    /// <summary>
    /// Compiles <c>RiversApi.SampleRiver</c> into a typed call: the segments and region go in as objects
    /// and the river sample comes out as a <see cref="Sample"/>, with no reflection or boxing per column.
    /// </summary>
    /// <param name="method"><c>RiversApi.SampleRiver</c>, or null.</param>
    /// <param name="sampleType"><c>Rivers.RiverSample</c>.</param>
    /// <returns>The compiled call, or null when the method or a field it needs is missing.</returns>
    private static System.Func<int, int, object, object, Sample> SampleReader(MethodInfo method, Type sampleType)
    {
        FieldInfo distance = AccessTools.Field(sampleType, "riverDistance");
        FieldInfo bank = AccessTools.Field(sampleType, "bankFactor");
        ParameterInfo[] parameters = method?.GetParameters();
        if (parameters is not { Length: 4 } || method.ReturnType != sampleType || distance == null || bank == null)
            return null;

        ParameterExpression x = Expression.Parameter(typeof(int), "worldX");
        ParameterExpression z = Expression.Parameter(typeof(int), "worldZ");
        ParameterExpression segments = Expression.Parameter(typeof(object), "segments");
        ParameterExpression region = Expression.Parameter(typeof(object), "region");
        ParameterExpression sample = Expression.Variable(sampleType, "sample");

        Expression call = Expression.Call(method, x, z,
            Expression.Convert(segments, parameters[2].ParameterType),
            Expression.Convert(region, parameters[3].ParameterType));
        ConstructorInfo create = typeof(Sample).GetConstructor(new[] { typeof(double), typeof(double) });
        Expression body = Expression.Block(new[] { sample },
            Expression.Assign(sample, call),
            Expression.New(create,
                Expression.Convert(Expression.Field(sample, distance), typeof(double)),
                Expression.Convert(Expression.Field(sample, bank), typeof(double))));

        return Expression.Lambda<System.Func<int, int, object, object, Sample>>(body, x, z, segments, region).Compile();
    }

    /// <summary>Reads a field of a Rivers object by name, converted.</summary>
    /// <typeparam name="T">The type wanted.</typeparam>
    /// <param name="instance">The object.</param>
    /// <param name="field">The field's name.</param>
    /// <returns>The value.</returns>
    private static T Read<T>(object instance, string field) =>
        (T)Convert.ChangeType(AccessTools.Field(instance.GetType(), field).GetValue(instance), typeof(T));

    /// <summary>
    /// Takes Rivers' own terrain generator out of the worldgen pass.
    ///
    /// <c>TurnOffGeneration</c> only governs its patches on vanilla's <c>GenTerra</c> - whether
    /// vanilla is allowed to register a handler at all. <c>NewGenTerra.StartServerSide</c>
    /// registers its own Terrain-pass handler regardless, so standing Rivers down leaves both it
    /// and this mod filling every column: the world comes out as the union of two landscapes, with
    /// only one generator's heightmaps recorded, so the surface layers are buried and what a player
    /// walks on is bare stone with the other terrain's peaks sticking through it.
    ///
    /// Only its terrain fill is removed. The river network, the boulders, the gravel and the block
    /// layer patches are registered separately and all keep working - this mod writes the per-chunk
    /// river data its boats and rendering read back.
    /// </summary>
    /// <returns>True if a handler was removed.</returns>
    public static bool RemoveTerrainHandler(ICoreServerAPI api,
                                            System.Collections.Generic.List<ChunkColumnGenerationDelegate> terrainPass)
    {
        Type newGenTerra = AccessTools.TypeByName("Rivers.NewGenTerra");
        if (newGenTerra == null) return false;

        int removed = terrainPass.RemoveAll(d => d?.Target != null && newGenTerra.IsInstanceOfType(d.Target));
        if (removed == 0) return false;

        api.Logger.Notification(
            "[{0}] Took Rivers' own terrain generator out of the world generator; this mod fills the " +
            "chunks and cuts its rivers into them.", DiffusionPaths.ModId);
        return true;
    }

    /// <summary>Rivers' running config (<c>RiverConfig.Loaded</c>), or null without Rivers.</summary>
    /// <returns>The config.</returns>
    private static object LoadedConfig() =>
        AccessTools.Property(AccessTools.TypeByName("Rivers.RiverConfig"), "Loaded")?.GetValue(null);

    /// <summary>Rivers' config as it is running, as JSON, or null without Rivers.</summary>
    public static string ConfigJson()
    {
        object config = LoadedConfig();
        return config == null ? null : Newtonsoft.Json.JsonConvert.SerializeObject(config);
    }

    /// <summary>Reads an integer from Rivers' running config.</summary>
    /// <param name="field">The field's name.</param>
    /// <returns>The value.</returns>
    private static int ReadInt(string field) => Read<int>(LoadedConfig(), field);

    /// <summary>
    /// Removes the patches and forgets everything resolved, so the next world starts clean.
    /// </summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
        _modelSea = null;
        _api = null;
        _instance = null;
        _resolved = false;
        _available = false;
        _networkResolved = false;
        _valleysResolved = false;
        ForgetCachedContexts();
        _getRiverRegion = null;
        _getSegments = null;
        Installed = false;
        _samplesForChunk = null;
        _riverDistance = null;
        _bankFactor = null;
        _valleyNoise = null;
        _sampleRiver = null;
    }
}
