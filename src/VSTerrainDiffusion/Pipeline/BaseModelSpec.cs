using System;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// A base (latent) model a world can be generated with: the world's "Base model" setting
/// (<c>terraindiffusionBaseModel</c>, <see cref="Core.InferenceSettings.BaseModel"/>). The base model
/// is most of the work in a tile. Each choice is a set of weights at one precision:
/// <list type="bullet">
/// <item><b>original</b>: the released 30 m base, at FP32 or FP16;</item>
/// <item><b>riveraware</b>: the released base taught to read the rivers other mods draw for it (river input
/// sources, <see cref="Api.RiverInputs"/>), with no adapter (terrain-diffusion's RIVER_AWARE_STACK.md,
/// stage 1, run 3: the base frozen, a river convolution beside its first layer and a level anchor after it,
/// 2026-12-15). Its inputs are the base's plus the river drawing and a strength; at strength 0 it is the
/// released base, so a world set to it loads no other base model (<see cref="Rivers.RiverModel"/>). It costs
/// the base's step plus ~0.4 %.</item>
/// </list>
/// <para>
/// Development builds of 0.12.0 also offered <c>rivers-fp16</c>, the released base with the conditioning
/// lab's river control adapter, and five graphs from the mixed-precision quantization study, for testing.
/// No published version had them (0.11.x had only the base precision, fp32 or fp16, which maps to the two
/// original choices). They were removed on 2026-12-22; <see cref="RetiredCodes"/> keeps their names so a
/// test world made with one is refused with the reason (<see cref="Core.InferenceCompatibility"/>).
/// </para>
/// Which files each choice downloads is <see cref="ModelAssetManager"/>'s business; this names them.
/// </summary>
public sealed class BaseModelSpec
{
    /// <summary>The released base at full precision: what every world was made with before the setting existed.</summary>
    public static readonly BaseModelSpec OriginalFp32 = new("original-fp32", "fp32", carvesRivers: false);

    /// <summary>The released base exported at half precision; needs a GPU provider.</summary>
    public static readonly BaseModelSpec OriginalFp16 = new("original-fp16", "fp16", carvesRivers: false);

    /// <summary>The river-aware base (run 3), which only comes in FP16; needs a GPU provider.</summary>
    public static readonly BaseModelSpec RiverAwareFp16 = new("riveraware-fp16", "fp16", carvesRivers: true);

    /// <summary>
    /// What a new world is made with, as <c>worldconfig.json</c>'s default: the river-aware FP16 base, which
    /// reads other mods' rivers (<see cref="Api.RiverInputs"/>) at the base's own speed. With no river mod it
    /// is told no rivers.
    /// </summary>
    public static BaseModelSpec NewWorldDefault => RiverAwareFp16;

    /// <summary>Every model, in the order the Customize screen lists them.</summary>
    private static readonly BaseModelSpec[] All = { OriginalFp32, OriginalFp16, RiverAwareFp16 };

    /// <summary>Every model's <see cref="Code"/>, for the world config's choices, in settings-screen order.</summary>
    public static readonly string[] AllCodes = Array.ConvertAll(All, model => model.Code);

    /// <summary>
    /// The codes of models development builds offered and this version does not: the river control adapter's
    /// base and the quantization study's graphs (removed 2026-12-22). Only for the message that refuses a world
    /// made with one.
    /// </summary>
    public static readonly string[] RetiredCodes =
    {
        "rivers-fp16", "original-fp8", "original-int8-w8a8", "original-int8w",
        "original-modelopt-5m", "original-modelopt-10m"
    };

    /// <summary>Whether <paramref name="code"/> names a model a development build offered (<see cref="RetiredCodes"/>).</summary>
    /// <param name="code">A setting value, already trimmed and lower-cased.</param>
    public static bool IsRetired(string code) => Array.IndexOf(RetiredCodes, code) >= 0;

    /// <summary>The world config value naming this model.</summary>
    public readonly string Code;

    /// <summary>"fp32" or "fp16": the precision its file was exported at, which decides where it can run.</summary>
    public readonly string Precision;

    /// <summary>Whether it carves rivers: it takes the rivers' drawing (control image and strength) as inputs.</summary>
    public readonly bool CarvesRivers;

    /// <summary>Only the instances above exist.</summary>
    /// <param name="code">See <see cref="Code"/>.</param>
    /// <param name="precision">See <see cref="Precision"/>.</param>
    /// <param name="carvesRivers">See <see cref="CarvesRivers"/>.</param>
    private BaseModelSpec(string code, string precision, bool carvesRivers)
    {
        Code = code;
        Precision = precision;
        CarvesRivers = carvesRivers;
    }

    /// <summary>The model a world config value names, or null when none does.</summary>
    /// <param name="code">A <see cref="Code"/>, already trimmed and lower-cased.</param>
    public static BaseModelSpec TryByCode(string code) => Array.Find(All, model => model.Code == code);

    /// <summary>The model a world config value names.</summary>
    /// <param name="code">A <see cref="Code"/>.</param>
    /// <exception cref="ArgumentException">No model has that code.</exception>
    public static BaseModelSpec ByCode(string code) =>
        TryByCode(code)
        ?? throw new ArgumentException($"\"{code}\" is not a base model; expected one of {string.Join(", ", AllCodes)}");

    /// <summary>
    /// The code of the original base at a precision, for a world made when the setting was the base
    /// precision alone. A precision that was never valid gives a code that is not either, so the world
    /// is refused as it was before rather than quietly given another model.
    /// </summary>
    /// <param name="precision">The world's old base precision, trimmed and lower-cased.</param>
    public static string OriginalCode(string precision) => "original-" + precision;

    /// <inheritdoc/>
    public override string ToString() => Code;
}
