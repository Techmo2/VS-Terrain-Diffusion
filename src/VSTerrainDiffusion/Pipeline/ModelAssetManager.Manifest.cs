using System.Collections.Generic;
using System.Globalization;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// The pinned model files - where each comes from, its size and SHA-256 - and which of them the
/// current settings select.
/// </summary>
public static partial class ModelAssetManager
{
    /// <summary>The Hugging Face repository the FP32 models come from.</summary>
    private const string RepositorySlug = "xandergos/terrain-diffusion-30m-onnx";

    /// <summary>The pinned commit of <see cref="RepositorySlug"/>.</summary>
    private const string Revision = "ad2df557eca5645f588766101cf3bc3682455c3e";

    /// <summary>One pinned file.</summary>
    private sealed class Asset
    {
        /// <summary>Its name on disk and in the repository.</summary>
        public string FileName;

        /// <summary>Its SHA-256, lower-case hex.</summary>
        public string Sha256;

        /// <summary>Its size, which is checked before the hash.</summary>
        public long SizeBytes;

        /// <summary>Where it comes from when not the pinned repository, or null.</summary>
        public string UrlOverride;

        /// <summary>Where it is downloaded from.</summary>
        public string Url => UrlOverride ??
            $"https://huggingface.co/{RepositorySlug}/resolve/{Revision}/{FileName}?download=true";
    }

    /// <summary>
    /// Pinned manifest for the commit above. Sizes and hashes come from the Hugging Face
    /// <c>paths-info</c> API; regenerate them with tools/refresh-manifest.sh when bumping the revision.
    /// </summary>
    private static readonly Asset[] CommonAssets =
    {
        new()
        {
            FileName = "pipeline_data.json",
            SizeBytes = 12226,
            Sha256 = "e3132c3ef0c65d8613615f9278ffe23bbd9363ddcd87f1cc6f18456bcc9efe5c"
        },
        new()
        {
            FileName = "world_pipeline_config.json",
            SizeBytes = 774,
            Sha256 = "c60f0b74d89317e64cfc623fbfdd828f1b5b2e50aa75020ac4001103381853bd"
        }
    };

    /// <summary>The annual coarse model (<see cref="CoarseModelSpec.Annual"/>).</summary>
    private static readonly Asset Fp32CoarseAsset = new()
    {
        FileName = "coarse_model.onnx",
        SizeBytes = 22497125,
        Sha256 = "d6ca15b21b2e35d5e594a9ac7a4249a2376590c0ad2b5b49a1e6e2d033450008"
    };

    /// <summary>
    /// The seasonal coarse model (<see cref="CoarseModelSpec.Seasonal"/>), exported from
    /// <c>td30m_seasonal_ft</c> with the reference repository's ONNX exporter.
    /// </summary>
    private static readonly Asset SeasonalCoarseAsset = new()
    {
        FileName = "coarse_model.seasonal.onnx",
        SizeBytes = 22626150,
        Sha256 = "7aa8783fa496b5c742014a5a0f17f6d39246b9d490cc9e62aa90f241206079ef",
        UrlOverride = ReleaseUrl("coarse-seasonal-v1", "coarse_model.seasonal.onnx")
    };

    /// <summary>The base (latent) model at full precision.</summary>
    private static readonly Asset Fp32BaseAsset = new()
    {
        FileName = "base_model.onnx",
        SizeBytes = 2029994361,
        Sha256 = "543de788f73d0a4012685c908259f615601102aace4751aeccec64154ba145c0"
    };

    /// <summary>The decoder at full precision.</summary>
    private static readonly Asset Fp32DecoderAsset = new()
    {
        FileName = "decoder_model.onnx",
        SizeBytes = 223854143,
        Sha256 = "6473ae47ca6ec4d743d30fe4f5d381fe4158899714eff09b762005bdbdef68c1"
    };

    /// <summary>An asset published by one of this repository's model releases.</summary>
    private static string ReleaseUrl(string tag, string fileName) =>
        $"https://github.com/Techmo2/VS-Terrain-Diffusion/releases/download/{tag}/{fileName}";

    /// <summary>
    /// Half-precision exports for GPU providers: float32 in and out, narrower maths inside. Each is
    /// a separate export, not a conversion of the file above, because a naive conversion of the base
    /// model overflows its conditioning normalisation.
    /// <para>
    /// These are the v1 exports (built by the *-fp16-release workflows) rewritten by terrain-diffusion's
    /// <c>onnx/fusable.py</c> (2026-12-16): each magnitude-preserving sum's stack-and-reduce becomes a
    /// chain of adds, and each overflow-safe norm (a max-abs prescale around ReduceL2) becomes a sum of
    /// squares in FP32. The maths is the same; TensorRT can now fuse those ops into the convolutions
    /// instead of converting layouts around them. On an RTX 3060 under TensorRT RTX the decoder runs
    /// 8 % faster (20.10 → 18.49 ms per 256 px window) and the base 1-2 % (11.69 → 11.44 ms at batch 1),
    /// both within rounding of v1 against FP32 (decoder 0.33 %, base 0.43 % relative RMS). Being the
    /// same weights to rounding, like the FP16 exports themselves, they keep <see cref="ModelIdentity"/>.
    /// Not published yet: the release URLs are placeholders, so the files are copied into the model
    /// directory by hand, and the release workflows still build v1 (they need the rewrite as a step).
    /// </para>
    /// </summary>
    private static readonly Asset Fp16BaseAsset = new()
    {
        FileName = "base_model.fp16.fusable.onnx",
        SizeBytes = 507772976,
        Sha256 = "7cebf71884e8726e3c48ab307ed2d6c3aa0d6130e757e9b8cfe8c4ad7cd080db",
        UrlOverride = ReleaseUrl("base-fp16-v2", "base_model.fp16.fusable.onnx")
    };

    /// <summary>
    /// H/W are fixed at export, so the file name and release tag carry the window. 256 is what the
    /// decoder stage asks for (<see cref="WorldPipeline.DecoderTileSize"/>). Rewritten like
    /// <see cref="Fp16BaseAsset"/>.
    /// </summary>
    private static readonly Asset Fp16DecoderAsset = new()
    {
        FileName = "decoder_model.fp16.fusable.256.onnx",
        SizeBytes = 56228495,
        Sha256 = "ad7d3c1689e067ed097580d760d28273b229782cee10c746961cd6801de5db0b",
        UrlOverride = ReleaseUrl("decoder-fp16-256-v2", "decoder_model.fp16.fusable.256.onnx")
    };

    /// <summary>
    /// The base model with the river control adapter (<see cref="BaseModelSpec.RiversFp16"/>,
    /// <see cref="RiverControlConfig"/>), at half precision: terrain-diffusion's <c>onnx/export_controlled.py</c> of the released base and the
    /// conditioning lab's 30 m adapter (run 4b, 2026-12-08). Inputs are the base's plus
    /// <c>control</c> [B, 6, 512, 512] (<see cref="Rivers.ControlImage"/>) and <c>control_scale</c>
    /// [B]; the output is the base's. Not published yet: the release URL is a placeholder, so the
    /// file has to be copied into the model directory by hand.
    /// </summary>
    private static readonly Asset ControlledBaseAsset = new()
    {
        FileName = "base_model.rivers.fp16.onnx",
        SizeBytes = 717282435,
        Sha256 = "7114bf0825120645667cb589c2327d1482dc867152eceb0e27f869e193619261",
        UrlOverride = ReleaseUrl("river-adapter-30m-v1", "base_model.rivers.fp16.onnx")
    };

    /// <summary>
    /// The river-aware base (<see cref="BaseModelSpec.RiverAwareFp16"/>), at half precision:
    /// terrain-diffusion's <c>onnx/export_river_aware.py</c> of run 3's epoch-20 EMA (the released base
    /// frozen, a river convolution and a level anchor; 2026-12-15). The same inputs and output as
    /// <see cref="ControlledBaseAsset"/>: <c>control_scale</c> scales the pooled rivers and the level
    /// anchor's pull, and 0 is the released base. Not published: copied into the model directory by hand.
    /// </summary>
    private static readonly Asset RiverAwareBaseAsset = new()
    {
        FileName = "base_model.riveraware.fp16.onnx",
        SizeBytes = 508203697,
        Sha256 = "07a3619bd0ae8364e7aea7147587f6152dd59b84e2e7351fce8bd5c1595040c1",
        UrlOverride = ReleaseUrl("river-aware-base-30m-v1", "base_model.riveraware.fp16.onnx")
    };

    /// <summary>Whether the world's base model carves rivers (takes the drawing as inputs).</summary>
    internal static bool RiverControlEnabled => InferenceSettings.Current.BaseSpec.CarvesRivers;

    /// <summary>The decoder with INT8 weights, for the CPU.</summary>
    private static readonly Asset Int8DecoderAsset = new()
    {
        FileName = "decoder_model.int8.onnx",
        SizeBytes = 43497445,
        Sha256 = "0ae464c884593b3016a19365caf3ae43a7e26743c8ef1234814e10bbbd9b5b74",
        UrlOverride = ReleaseUrl("decoder-int8-v1", "decoder_model.int8.onnx")
    };

    /// <summary>
    /// The quantization study's graphs (terrain-diffusion <c>onnx/quantization/</c>, run on an RTX 5080 pod,
    /// 2026-12-16; <see cref="InferenceCompatibility.QuantizedPrecisions"/>), for testing. Each is the FP32 model
    /// with QuantizeLinear/DequantizeLinear pairs around its layers, float32 in and out, the same inputs as the
    /// FP16 exports. The decoders are fixed at one 256 px window, which is all the decoder stage asks for. Not
    /// published: copied into the model directory by hand. Keyed by precision code.
    /// </summary>
    private static readonly Dictionary<string, Asset> QuantizedDecoderAssets = new()
    {
        ["fp8"] = Quantized("decoder_model.fp8.256.onnx", 29383557, "69fbd71b15ad53283da687244084680225132b01046b7f976fa6925c993c06b3"),
        ["int8-w8a8"] = Quantized("decoder_model.int8-w8a8.256.onnx", 29383557, "6947f4fb0587ba74e2004cfb533f1d4daf9eee0c2cd03a7a3eb103199f3725cc"),
        ["int8w"] = Quantized("decoder_model.int8w.256.onnx", 29360893, "6e5f52aa2c130a8be3508eb14e8210f9571ff527174aedc562cf6daeba57188e"),
        ["modelopt-3m"] = Quantized("decoder_model.modelopt-3m.256.onnx", 17343976, "339723de5eb5c8b543fb8a1eb1ca66b23067b6e531acd98eacb269aee8da6260"),
    };

    /// <summary>The study's base models (see <see cref="QuantizedDecoderAssets"/>), keyed by precision code.</summary>
    private static readonly Dictionary<string, Asset> QuantizedBaseAssets = new()
    {
        ["fp8"] = Quantized("base_model.fp8.onnx", 254647050, "5ad429b41ef92d47957b81529552561aaf502898d0fb0c3359c7909af2409b4c"),
        ["int8-w8a8"] = Quantized("base_model.int8-w8a8.onnx", 254647050, "561e21dde7831f51dd77e8cdf9de26683954f03f46861df5d2c1dbf8f2fde8c7"),
        ["int8w"] = Quantized("base_model.int8w.onnx", 254623836, "7c7508b1be002443748a5b4e525e03ad7aecdff8db7867f28a6a78919456585a"),
        ["modelopt-5m"] = Quantized("base_model.modelopt-5m.onnx", 312239281, "395a947ab17093c39b61dce0f0dd198e64668459739933edfc1c714217d42600"),
        ["modelopt-10m"] = Quantized("base_model.modelopt-10m.onnx", 254473456, "a87d3b9161b53d9d50433204217d5cb988a364fd1a3dddd6fd5d65478d75d6c4"),
    };

    /// <summary>A study graph: placeholder release URL, so a missing file names where it should go.</summary>
    private static Asset Quantized(string fileName, long sizeBytes, string sha256) => new()
    {
        FileName = fileName,
        SizeBytes = sizeBytes,
        Sha256 = sha256,
        UrlOverride = ReleaseUrl("quantization-study-v1", fileName)
    };

    /// <summary>
    /// Which trained models these are, whatever precision they run at: the FP16 and INT8 files are
    /// exports of the same weights, so they are named by the FP32 originals. With a base model that
    /// reads rivers, its file and what it reads are part of it (they change the terrain): this mod's
    /// own routing and its settings while that is on (<see cref="OwnRivers"/>), else the world's river
    /// input sources and how each draws (<see cref="Api.RiverInputSet.Identity"/>), and the world's
    /// strength either way; with the original
    /// base at either precision it is what it always was, so existing tile databases stay valid.
    /// A quantization study graph, base or decoder, draws different terrain, so its file is part of it
    /// too; the other choices keep the identity they always had.
    /// </summary>
    public static string ModelIdentity
    {
        get
        {
            string models = $"{RepositorySlug}@{Revision}|{SelectedCoarseAsset.Sha256}|{Fp32BaseAsset.Sha256}|{Fp32DecoderAsset.Sha256}";
            if (QuantizedBaseAssets.TryGetValue(InferenceSettings.Current.BaseSpec.Precision, out Asset quantizedBase))
                models += $"|base {quantizedBase.Sha256}";
            if (QuantizedDecoderAssets.TryGetValue(InferenceSettings.Current.DecoderPrecision, out Asset quantizedDecoder))
                models += $"|decoder {quantizedDecoder.Sha256}";
            if (!RiverControlEnabled) return models;

            float strength = InferenceSettings.Current.RiverControlStrength;
            string rivers = OwnRivers.Enabled
                ? DiffusionConfig.Instance.RiverControl.IdentityFor(InferenceSettings.Current.RiverRouting, strength)
                : (Api.RiverInputs.World?.Identity ?? "inputs:none") +
                  string.Create(CultureInfo.InvariantCulture, $":strength{strength:R}");
            return $"{models}|{SelectedBaseAsset.Sha256}|{rivers}";
        }
    }

    /// <summary>The decoder at the configured precision.</summary>
    /// <remarks>
    /// Every precision is matched by name. The config is validated at startup, so the default arms are
    /// unreachable; they throw rather than pick a file, because a model nobody selected must never load.
    /// </remarks>
    /// <exception cref="ModelAssetException">The precision names no model.</exception>
    private static Asset SelectedDecoderAsset => InferenceSettings.Current.DecoderPrecision switch
    {
        "fp32" => Fp32DecoderAsset,
        "fp16" => Fp16DecoderAsset,
        "int8" => Int8DecoderAsset,
        var quantized when QuantizedDecoderAssets.TryGetValue(quantized, out Asset asset) => asset,
        var other => throw UnknownPrecision(nameof(InferenceSettings.DecoderPrecision), other)
    };

    /// <summary>
    /// The world's coarse model, always FP32: there is no half-precision coarse model to download,
    /// because it is not worth shipping until its layernorms are re-exported.
    /// </summary>
    private static Asset SelectedCoarseAsset => InferenceSettings.Current.ClimateModel switch
    {
        "annual" => Fp32CoarseAsset,
        "seasonal" => SeasonalCoarseAsset,
        var other => throw new ModelAssetException($"{nameof(InferenceSettings.ClimateModel)} \"{other}\" does not name a model")
    };

    /// <summary>
    /// The world's base model: the river model, or the original base at the model's precision. With
    /// river control the river model is the base as well, run with its adapter switched off
    /// (<see cref="Rivers.RiverModel"/>), so the original base's file is neither needed nor loaded.
    /// </summary>
    /// <exception cref="ModelAssetException">The precision names no model.</exception>
    private static Asset SelectedBaseAsset
    {
        get
        {
            BaseModelSpec model = InferenceSettings.Current.BaseSpec;
            if (model == BaseModelSpec.RiverAwareFp16) return RiverAwareBaseAsset;
            if (model.CarvesRivers) return ControlledBaseAsset;
            return model.Precision switch
            {
                "fp32" => Fp32BaseAsset,
                "fp16" => Fp16BaseAsset,
                var quantized when QuantizedBaseAssets.TryGetValue(quantized, out Asset asset) => asset,
                var other => throw UnknownPrecision(nameof(InferenceSettings.BaseModel), other)
            };
        }
    }

    /// <summary>The error for a precision setting that names no model.</summary>
    /// <param name="setting">The setting's name.</param>
    /// <param name="value">Its value.</param>
    /// <returns>The exception, to throw.</returns>
    private static ModelAssetException UnknownPrecision(string setting, string value) =>
        new($"{setting} \"{value}\" does not name a model");

    /// <summary>Where the player can download the files by hand.</summary>
    public static string OfflineHelpUrl => $"https://huggingface.co/{RepositorySlug}/tree/{Revision}";

    /// <summary>
    /// Every file the current settings need: the shared data, then the coarse, base and decoder models.
    /// </summary>
    /// <returns>The files.</returns>
    private static IEnumerable<Asset> RequiredAssets()
    {
        foreach (Asset asset in CommonAssets) yield return asset;
        yield return SelectedCoarseAsset;
        yield return SelectedBaseAsset;
        yield return SelectedDecoderAsset;
    }

    /// <summary>The files the current configuration asks for, as a comparable key.</summary>
    private static string CurrentSelection()
    {
        var names = new List<string>();
        foreach (Asset asset in RequiredAssets()) names.Add(asset.FileName);
        return string.Join('|', names);
    }
}
