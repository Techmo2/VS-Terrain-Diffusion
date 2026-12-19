using System;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// A base (latent) model a world can be generated with: the world's "Base model" setting
/// (<c>terraindiffusionBaseModel</c>, <see cref="Core.InferenceSettings.BaseModel"/>). The base model
/// is most of the work in a tile. Each choice is a set of weights at one precision:
/// <list type="bullet">
/// <item><b>original</b>: the released 30 m base, at FP32 or FP16;</item>
/// <item><b>rivers</b>: the released base with the river control adapter attached
/// (<see cref="Core.RiverControlConfig"/>), which carves the rivers it is given: other mods' (river input
/// sources, <see cref="Api.RiverInputs"/>), or while <see cref="Core.OwnRivers"/> is on, the rivers this
/// mod routes on the model's own draft.
/// It is the original base as well, run with its adapter switched off
/// (<see cref="Rivers.RiverModel"/>), so a world set to it loads no other base model.</item>
/// <item><b>riveraware</b>: the released base taught to read the rivers itself, with no adapter
/// (terrain-diffusion's RIVER_AWARE_STACK.md, stage 1, run 3: the base frozen, a river convolution
/// beside its first layer and a level anchor after it, 2026-12-15). It takes the rivers model's
/// inputs and is run the same way; at strength 0 it is the released base. It costs the base's step
/// plus ~0.4 %, where the adapter adds ~40 %.</item>
/// <item><b>original, quantized</b> (for testing): the released base from terrain-diffusion's
/// mixed-precision quantization study (2026-12-16, <c>onnx/quantization/</c>; results in its RESUME.md).
/// Each is a Q/DQ graph of the FP32 base with the base's inputs, one per study plan: uniform INT8 with
/// INT8 activations (W8A8), uniform FP8 (weights and activations), uniform INT8 weights only, and ModelOpt AutoQuantize's 5 m and 10 m plans
/// (FP16/FP8/INT8/INT8-weight/FP4 layers chosen to stay within that RMS of FP32 in elevation). They
/// draw a little different terrain from the original at every setting.</item>
/// </list>
/// Which files each choice downloads is <see cref="ModelAssetManager"/>'s business; this names them.
/// </summary>
public sealed class BaseModelSpec
{
    /// <summary>The released base at full precision: what every world was made with before the setting existed.</summary>
    public static readonly BaseModelSpec OriginalFp32 = new("original-fp32", "fp32", carvesRivers: false);

    /// <summary>The released base exported at half precision; needs a GPU provider.</summary>
    public static readonly BaseModelSpec OriginalFp16 = new("original-fp16", "fp16", carvesRivers: false);

    /// <summary>The released base with the river control adapter, which only comes in FP16; needs a GPU provider.</summary>
    public static readonly BaseModelSpec RiversFp16 = new("rivers-fp16", "fp16", carvesRivers: true);

    /// <summary>The river-aware base (run 3), which only comes in FP16; needs a GPU provider.</summary>
    public static readonly BaseModelSpec RiverAwareFp16 = new("riveraware-fp16", "fp16", carvesRivers: true);

    /// <summary>The original base, uniform FP8 weights and activations (study RMS 98 m vs FP32).</summary>
    public static readonly BaseModelSpec OriginalFp8 = new("original-fp8", "fp8", carvesRivers: false);

    /// <summary>The original base, uniform INT8 weights and activations (study RMS 114 m vs FP32).</summary>
    public static readonly BaseModelSpec OriginalInt8W8A8 = new("original-int8-w8a8", "int8-w8a8", carvesRivers: false);

    /// <summary>The original base, uniform INT8 weights only (study RMS 33 m vs FP32).</summary>
    public static readonly BaseModelSpec OriginalInt8W = new("original-int8w", "int8w", carvesRivers: false);

    /// <summary>The original base, ModelOpt AutoQuantize's 5 m plan (9.8 bits/param; study RMS 7.3 m).</summary>
    public static readonly BaseModelSpec OriginalModelOpt5m = new("original-modelopt-5m", "modelopt-5m", carvesRivers: false);

    /// <summary>The original base, ModelOpt AutoQuantize's 10 m plan (8.0 bits/param; study RMS 12.8 m).</summary>
    public static readonly BaseModelSpec OriginalModelOpt10m = new("original-modelopt-10m", "modelopt-10m", carvesRivers: false);

    /// <summary>
    /// What a new world is made with, as <c>worldconfig.json</c>'s default: the rivers model, or the
    /// original FP16 base while this mod's own rivers are switched off (<see cref="Core.OwnRivers"/>). A
    /// river model then reads other mods' rivers (<see cref="Api.RiverInputs"/>), which a world opts into
    /// by choosing one.
    /// </summary>
    public static BaseModelSpec NewWorldDefault => Core.OwnRivers.Enabled ? RiversFp16 : OriginalFp16;

    /// <summary>Every model, in the order the Customize screen lists them.</summary>
    private static readonly BaseModelSpec[] All =
    {
        OriginalFp32, OriginalFp16, RiversFp16, RiverAwareFp16,
        OriginalFp8, OriginalInt8W8A8, OriginalInt8W, OriginalModelOpt5m, OriginalModelOpt10m
    };

    /// <summary>Every model's <see cref="Code"/>, for the world config's choices, in settings-screen order.</summary>
    public static readonly string[] AllCodes = Array.ConvertAll(All, model => model.Code);

    /// <summary>The world config value naming this model.</summary>
    public readonly string Code;

    /// <summary>
    /// "fp32", "fp16", or a quantization study plan (<see cref="Core.InferenceCompatibility.QuantizedPrecisions"/>):
    /// the precision its file was exported at, which decides where it can run.
    /// </summary>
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
