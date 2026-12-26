using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using ObjectCopy = System.Func<object, object>;
using Vintagestory.API.MathTools;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VSTDWatershedsCompat.Routing;

/// <summary>
/// Vanilla's landform map (<see cref="MapLayerLandforms"/>), computed privately: the same landform at every pixel,
/// but safe to compute on any number of threads at once and owing nothing to anybody else's lock.
/// </summary>
/// <remarks>
/// <para><b>Why not the layer itself.</b> A vanilla map layer is not thread safe: its random generator's state lives
/// in the instance (<see cref="NoiseBase"/>), and <see cref="NoiseLandforms"/> picks a landform by writing each
/// variant's weight into the shared static landform list (<c>LandformVariant.WeightTmp</c>), which every landform
/// layer in the process writes. Callers therefore serialise on it, and other mods add their own locks around it
/// (GhostChunks' layer turn, taken by threads that then wait for terrain). This copy keeps all of that state on the
/// caller's stack: the generator's seed in a local, the weights in a local array, and the climate noise it reads
/// (whose only changing state is its generator's seed) copied once per thread.</para>
///
/// <para><b>What is shared.</b> Only what no call writes: the wobble noise (<see cref="NormalizedSimplexNoise"/>,
/// read-only once built), the landform list's variants and their settings, and the seeds.</para>
///
/// <para><b>Identical to vanilla</b> by construction, line for line (<see cref="GenLayer"/>,
/// <see cref="LandformIndexAt"/>, <see cref="ParentLandformIndexAt"/>, <see cref="LandformSeed"/>), and checked
/// against the layer it copies when it is made (<see cref="FirstDifference"/>).</para>
/// </remarks>
internal sealed class VanillaLandformMap
{
    /// <summary>The landform noise's generator seed, from which every position's seed is made.</summary>
    private readonly long _mapGenSeed;

    /// <summary>Landform-map pixels per parent landform cell.</summary>
    private readonly float _scale;

    /// <summary>How far, in landform-map pixels, the wobble may move a pixel's landform lookup.</summary>
    private readonly float _wobbleIntensity;

    /// <summary>The wobble along X and Z.</summary>
    private readonly NormalizedSimplexNoise _wobbleX, _wobbleZ;

    /// <summary>The climate noise the layer reads, copied once per thread.</summary>
    private readonly ThreadLocal<NoiseClimate> _climate;

    /// <summary>Reads <see cref="NoiseBase"/>'s internal generator seed.</summary>
    private static readonly AccessTools.FieldRef<NoiseBase, long> MapGenSeed =
        AccessTools.FieldRefAccess<NoiseBase, long>("mapGenSeed");

    /// <summary>Copies an object field for field (<see cref="object.MemberwiseClone"/>).</summary>
    private static readonly ObjectCopy ShallowCopy = (ObjectCopy)Delegate.CreateDelegate(
        typeof(ObjectCopy), typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!);

    /// <summary>A private copy of a landform layer's map.</summary>
    private VanillaLandformMap(long mapGenSeed, float scale, float wobbleIntensity, NormalizedSimplexNoise wobbleX,
                               NormalizedSimplexNoise wobbleZ, NoiseClimate climate)
    {
        _mapGenSeed = mapGenSeed;
        _scale = scale;
        _wobbleIntensity = wobbleIntensity;
        _wobbleX = wobbleX;
        _wobbleZ = wobbleZ;
        _climate = new ThreadLocal<NoiseClimate>(() => (NoiseClimate)ShallowCopy(climate));
    }

    /// <summary>
    /// A private copy of <paramref name="layer"/>'s map, or null when the layer is not one this class can copy
    /// exactly: vanilla's <see cref="MapLayerLandforms"/> itself, reading vanilla's patchy or realistic climate noise
    /// (the only kinds whose sole changing state is their generator's seed).
    /// </summary>
    /// <param name="layer">The landform layer to copy.</param>
    /// <param name="failure">Why it cannot be copied.</param>
    public static VanillaLandformMap TryCopy(MapLayerBase layer, out string failure)
    {
        if (layer?.GetType() != typeof(MapLayerLandforms))
        {
            failure = $"its landform layer is {layer?.GetType().FullName ?? "missing"}, not vanilla's";
            return null;
        }

        var noise = Traverse.Create(layer).Field("noiseLandforms").GetValue() as NoiseLandforms;
        var climate = Traverse.Create(layer).Field("climateNoise").GetValue() as NoiseClimate;
        var wobbleX = Traverse.Create(layer).Field("noisegenX").GetValue() as NormalizedSimplexNoise;
        var wobbleZ = Traverse.Create(layer).Field("noisegenY").GetValue() as NormalizedSimplexNoise;
        object wobble = Traverse.Create(layer).Field("wobbleIntensity").GetValue();
        if (noise?.GetType() != typeof(NoiseLandforms) || wobbleX == null || wobbleZ == null || wobble is not float intensity)
        {
            failure = "its landform layer does not hold vanilla's noise";
            return null;
        }
        if (climate?.GetType() != typeof(NoiseClimatePatchy) && climate?.GetType() != typeof(NoiseClimateRealistic))
        {
            failure = $"its landform layer reads {climate?.GetType().FullName ?? "no"} climate noise, not vanilla's";
            return null;
        }

        failure = null;
        return new VanillaLandformMap(MapGenSeed(noise), noise.scale, intensity, wobbleX, wobbleZ, climate);
    }

    /// <summary>
    /// The landform index at every pixel of a window of the landform map, row-major: what
    /// <see cref="MapLayerLandforms.GenLayer"/> returns for the same window. Thread safe.
    /// </summary>
    /// <param name="xCoord">The window's first pixel along X.</param>
    /// <param name="zCoord">The window's first pixel along Z.</param>
    /// <param name="sizeX">Pixels along X.</param>
    /// <param name="sizeZ">Pixels along Z.</param>
    public int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        LandformVariant[] variants = NoiseLandforms.landforms.Variants;
        NoiseClimate climate = _climate.Value;
        var weights = new double[variants.Length];
        var seed = new LandformSeed(_mapGenSeed);

        var landforms = new int[sizeX * sizeZ];
        for (int i = 0; i < sizeX; i++)
        {
            for (int j = 0; j < sizeZ; j++)
            {
                // 1.2000000476837158 is vanilla's 1.2f widened to double.
                int wobbleX = (int)((double)_wobbleIntensity * _wobbleX.Noise(xCoord + i, zCoord + j) * 1.2000000476837158);
                int wobbleZ = (int)((double)_wobbleIntensity * _wobbleZ.Noise(xCoord + i, zCoord + j) * 1.2000000476837158);
                int x = xCoord + i + wobbleX;
                int z = zCoord + j + wobbleZ;

                // Integer division, as vanilla's: the climate is looked up at whole climate-map pixels.
                int lerpedClimate = climate.GetLerpedClimateAt(x / TerraGenConfig.climateMapScale, z / TerraGenConfig.climateMapScale);
                int rain = (lerpedClimate >> 8) & 0xFF;
                int temperature = Climate.GetScaledAdjustedTemperature((lerpedClimate >> 16) & 0xFF, 0);
                landforms[j * sizeX + i] = LandformIndexAt(variants, weights, ref seed, x, z, temperature, rain);
            }
        }
        return landforms;
    }

    /// <summary>
    /// The landform at a landform-map pixel: <see cref="NoiseLandforms.GetLandformIndexAt"/>, with its generator's
    /// state in <paramref name="seed"/> and its weights in <paramref name="weights"/>.
    /// </summary>
    private int LandformIndexAt(LandformVariant[] variants, double[] weights, ref LandformSeed seed,
                                int unscaledX, int unscaledZ, int temperature, int rain)
    {
        float scaledX = (float)unscaledX / _scale;
        float scaledZ = (float)unscaledZ / _scale;
        int parent = ParentLandformIndexAt(variants, weights, ref seed, (int)scaledX, (int)scaledZ, temperature, rain);

        LandformVariant[] mutations = variants[parent].Mutations;
        if (mutations != null && mutations.Length != 0)
        {
            seed.InitPositionSeed(unscaledX / 2, unscaledZ / 2);
            float chance = (float)seed.NextInt(101) / 100f;
            for (int i = 0; i < mutations.Length; i++)
            {
                LandformVariant mutation = mutations[i];
                if (mutation.UseClimateMap && OutsideClimate(mutation, temperature, rain)) continue;

                chance -= mutations[i].Chance;
                if (chance <= 0f) return mutations[i].index;
            }
        }
        return parent;
    }

    /// <summary>
    /// The parent landform at a parent cell: <see cref="NoiseLandforms.GetParentLandformIndexAt"/>, with the weights
    /// it writes into the shared variants (<c>WeightTmp</c>) written into <paramref name="weights"/> instead.
    /// </summary>
    private static int ParentLandformIndexAt(LandformVariant[] variants, double[] weights, ref LandformSeed seed,
                                             int x, int z, int temperature, int rain)
    {
        seed.InitPositionSeed(x, z);
        double total = 0.0;
        int i;
        for (i = 0; i < variants.Length; i++)
        {
            double weight = variants[i].Weight;
            if (variants[i].UseClimateMap && OutsideClimate(variants[i], temperature, rain)) weight = 0.0;
            weights[i] = weight;
            total += weight;
        }

        double pick = total * (double)seed.NextInt(10000) / 10000.0;
        for (i = 0; i < variants.Length; i++)
        {
            pick -= weights[i];
            if (pick <= 0.0) return variants[i].index;
        }
        // As vanilla: unreachable, since the pick is below the total (and throws there as vanilla does).
        return variants[i].index;
    }

    /// <summary>Whether a climate falls outside a landform's range: vanilla's test, as it writes it.</summary>
    private static bool OutsideClimate(LandformVariant variant, int temperature, int rain)
    {
        int rainGap = rain - GameMath.Clamp(rain, variant.MinRain, variant.MaxRain);
        double temperatureGap = (float)temperature - GameMath.Clamp(temperature, variant.MinTemp, variant.MaxTemp);
        return rainGap != 0 || temperatureGap != 0.0;
    }

    /// <summary>
    /// Where this copy's map first differs from <paramref name="layer"/>'s over a few fixed windows, or null where
    /// they agree everywhere. Calls the layer itself, so only while nothing else can be using it (world start).
    /// </summary>
    /// <param name="layer">The layer this was copied from.</param>
    /// <param name="windowSize">Pixels along each window's side.</param>
    public string FirstDifference(MapLayerBase layer, int windowSize)
    {
        // Spread over the map, away from its origin, where a seed's arithmetic would hide most differences.
        (int X, int Z)[] windows = { (0, 0), (13, 29), (101, 57), (419, 233) };
        foreach ((int wx, int wz) in windows)
        {
            int x = wx * windowSize, z = wz * windowSize;
            int[] expected = layer.GenLayer(x, z, windowSize, windowSize);
            int[] actual = GenLayer(x, z, windowSize, windowSize);
            for (int k = 0; k < expected.Length; k++)
            {
                if (expected[k] != actual[k])
                {
                    return $"landform {actual[k]} where vanilla has {expected[k]} at pixel " +
                           $"({x + k % windowSize}, {z + k / windowSize})";
                }
            }
        }
        return null;
    }

    /// <summary>
    /// <see cref="NoiseBase"/>'s random generator, as a value: its position seeding and draws, line for line, with
    /// the state on the caller's stack instead of in a shared instance.
    /// </summary>
    private struct LandformSeed
    {
        /// <summary>Multiplier of vanilla's linear congruential generator.</summary>
        private const long Multiplier = 6364136223846793005L;

        /// <summary>Increment of vanilla's linear congruential generator.</summary>
        private const long Increment = 1442695040888963407L;

        /// <summary>The noise's generator seed.</summary>
        private readonly long _mapGenSeed;

        /// <summary>The generator's current state.</summary>
        private long _current;

        /// <summary>A generator for one noise.</summary>
        public LandformSeed(long mapGenSeed)
        {
            _mapGenSeed = mapGenSeed;
            _current = 0;
        }

        /// <summary><see cref="NoiseBase.InitPositionSeed"/>.</summary>
        public void InitPositionSeed(int x, int z)
        {
            unchecked
            {
                _current = _mapGenSeed;
                _current *= _current * Multiplier + Increment;
                _current += x;
                _current *= _current * Multiplier + Increment;
                _current += z;
                _current *= _current * Multiplier + Increment;
                _current += x;
                _current *= _current * Multiplier + Increment;
                _current += z;
            }
        }

        /// <summary><see cref="NoiseBase.NextInt"/>.</summary>
        public int NextInt(int max)
        {
            unchecked
            {
                int value = (int)((_current >> 24) % max);
                if (value < 0) value += max;
                _current *= _current * Multiplier + Increment;
                _current += _mapGenSeed;
                return value;
            }
        }
    }
}
