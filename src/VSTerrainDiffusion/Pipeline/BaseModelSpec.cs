using System;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// A base (latent) model a world can be generated with: the world's "Base model" setting
/// (<c>terraindiffusionBaseModel</c>, <see cref="Core.InferenceSettings.BaseModel"/>). The base model
/// is most of the work in a tile. Each choice is a set of weights at one precision:
/// <list type="bullet">
/// <item><b>original</b>: the released 30 m base, at FP32 or FP16;</item>
/// <item><b>rivers</b>: the released base with the river control adapter attached
/// (<see cref="Core.RiverControlConfig"/>), which carves the rivers routed on the model's own draft.
/// It is the original base as well, run with its adapter switched off
/// (<see cref="Rivers.RiverModel"/>), so a world set to it loads no other base model.</item>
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

    /// <summary>What a new world is made with, as <c>worldconfig.json</c>'s default.</summary>
    public static BaseModelSpec NewWorldDefault => RiversFp16;

    /// <summary>Every model, in the order the Customize screen lists them.</summary>
    private static readonly BaseModelSpec[] All = { OriginalFp32, OriginalFp16, RiversFp16 };

    /// <summary>Every model's <see cref="Code"/>, for the world config's choices, in settings-screen order.</summary>
    public static readonly string[] AllCodes = Array.ConvertAll(All, model => model.Code);

    /// <summary>The world config value naming this model.</summary>
    public readonly string Code;

    /// <summary>"fp32" or "fp16": the precision its file was exported at, which decides where it can run.</summary>
    public readonly string Precision;

    /// <summary>Whether it carves rivers with the control adapter.</summary>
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
