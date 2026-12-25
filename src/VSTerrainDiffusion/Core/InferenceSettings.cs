using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.API.Util;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// How the model runs for the loaded world, from the world's Terrain Diffusion settings: the
/// <c>terraindiffusion</c> tab of the Customize screen (<c>worldconfig.json</c>), or
/// <c>/worldconfig</c> afterwards. Each attribute code is <see cref="CodePrefix"/> plus the property
/// name.
///
/// Read once as the server starts, before anything is downloaded. The Customize screen is built by
/// the game before any mod code runs, so it lists every device and precision; one this machine
/// cannot run stops the game here (<see cref="InferenceCompatibility"/>) rather than being swapped
/// for another.
/// </summary>
public sealed class InferenceSettings
{
    /// <summary>
    /// Prefixes every setting's world config code, e.g. <c>terraindiffusionInferenceDevice</c>.
    /// </summary>
    public const string CodePrefix = "terraindiffusion";

    /// <summary>The values <see cref="ModelLoadMode"/> accepts.</summary>
    public static readonly string[] AllModelLoadModes = { "file", "memory" };

    /// <summary>
    /// "auto", "cpu", "openvino", "cuda", "tensorrt-rtx", "migraphx", "directml" or "coreml". OpenVINO,
    /// TensorRT RTX and MIGraphX are used only when named.
    /// </summary>
    public string InferenceDevice { get; private init; } = "auto";

    /// <summary>"file" or "memory": where ONNX sessions load model graphs from.</summary>
    public string ModelLoadMode { get; private init; } = "file";

    /// <summary>
    /// Keep only one model resident on the GPU at a time. Holds peak VRAM near 1.5 GB instead of
    /// about 2.5 GB, and roughly triples tile time.
    /// </summary>
    public bool OffloadModels { get; private init; }

    /// <summary>
    /// Let MIGraphX fuse reductions and pointwise operations when it compiles a model (MIGraphX only). Off works around
    /// GPUs and ROCm versions whose compiler fails with them; see <see cref="Native.MigraphxFusion"/>.
    /// </summary>
    public bool MigraphxFusion { get; private init; } = true;

    /// <summary>
    /// Share of the time, as a percentage, that world generation may keep the inference device
    /// busy; see <see cref="Pipeline.InferenceThrottle"/>. 100 is unlimited.
    /// </summary>
    public int GpuUtilizationPercent { get; internal set; } = 100;

    /// <summary>
    /// CPU threads for inference on the CPU (ONNX Runtime's CPU provider and OpenVINO). 0 leaves
    /// each runtime its own default.
    /// </summary>
    public int CpuThreads { get; private init; }

    /// <summary><see cref="CpuThreads"/>, capped at this machine's logical CPUs, or <paramref name="auto"/> when 0.</summary>
    public int CpuThreadsOr(int auto) => CpuThreads > 0 ? Math.Min(CpuThreads, Environment.ProcessorCount) : auto;

    /// <summary>Verify SHA-256 of pre-existing model files on startup.</summary>
    public bool ValidateModelHashes { get; private init; } = true;

    /// <summary>Download the ONNX Runtime and OpenVINO native libraries automatically.</summary>
    public bool DownloadRuntime { get; private init; } = true;

    /// <summary>
    /// "fp32", "fp16" or "int8", or a quantization study graph (<see cref="InferenceCompatibility.QuantizedPrecisions"/>).
    /// FP16 and the study graphs need a GPU provider; INT8 is for CPU and OpenVINO. New worlds default to
    /// <see cref="NewWorldDecoderPrecision"/> in <c>worldconfig.json</c>; a world made before that keeps FP32
    /// (<see cref="PinDecoderPrecision"/>), which is the default here.
    /// </summary>
    public string DecoderPrecision { get; private init; } = "fp32";

    /// <summary>The decoder precision a new world is made with, as <c>worldconfig.json</c>'s default.</summary>
    public const string NewWorldDecoderPrecision = "fp16";

    /// <summary>
    /// Which base (latent) model draws the terrain, and at which precision: a
    /// <see cref="Pipeline.BaseModelSpec"/> code. The base model is most of the work in a tile. New
    /// worlds default to <see cref="Pipeline.BaseModelSpec.NewWorldDefault"/> in <c>worldconfig.json</c>; a
    /// world made before the setting existed keeps the original model at its old base precision
    /// (<see cref="PinBaseModel"/>), which is the default here.
    /// </summary>
    public string BaseModel { get; private init; } = Pipeline.BaseModelSpec.OriginalFp32.Code;

    /// <summary>The model <see cref="BaseModel"/> names.</summary>
    public Pipeline.BaseModelSpec BaseSpec => Pipeline.BaseModelSpec.ByCode(BaseModel);

    /// <summary>
    /// How strongly the river-aware base follows the rivers (its <c>control_scale</c>, which scales the
    /// pooled rivers and the level anchor's pull): 0 is the released base, 1 the strength it was trained at.
    /// (The adapter model this setting was made for, removed 2026-12-22, carved 77 m below the levels and
    /// lifted the land between rivers 93 m at 2; mod, 2026-12-09.) World setting
    /// <c>terraindiffusionRiverControlStrength</c>, in hundredths (the mod DB refuses the decimal slider
    /// type), up to <see cref="MaxRiverControlStrength"/>.
    /// </summary>
    public float RiverControlStrength { get; private init; } = 1f;

    /// <summary>The strongest <see cref="RiverControlStrength"/> accepted, far past where the terrain is ruined.</summary>
    public const float MaxRiverControlStrength = 8f;

    /// <summary>
    /// The setting <see cref="BaseModel"/> replaced: the original base model's precision, "fp32" or
    /// "fp16". Worlds made before the change still hold it, and it is carried over from there.
    /// </summary>
    private const string LegacyBasePrecision = "BasePrecision";

    /// <summary>
    /// The setting that chose what this mod's own rivers were routed on (the draft or the coarse map), before
    /// its own rivers were moved out. Worlds made before then still hold it; it is read by nothing.
    /// </summary>
    private const string LegacyRiverControlRouting = "RiverControlRouting";

    /// <summary>Keep every generated terrain tile on disk; see <see cref="WorldGen.TerrainTileStore"/>.</summary>
    public bool TileDatabase { get; private init; } = true;

    /// <summary>
    /// Which coarse model the world is generated with (<see cref="Pipeline.CoarseModelSpec"/>). It
    /// shapes the land as well as the climate, so it is part of the tile database's fingerprint, not
    /// one of <see cref="AllCodes"/>. A world saved before the setting existed has none and keeps the
    /// annual model it was made with; new worlds default to seasonal in <c>worldconfig.json</c>.
    /// </summary>
    public string ClimateModel { get; private init; } = Pipeline.CoarseModelSpec.Annual.Code;

    /// <summary>The coarse model <see cref="ClimateModel"/> names.</summary>
    public Pipeline.CoarseModelSpec CoarseModel => Pipeline.CoarseModelSpec.ByCode(ClimateModel);

    /// <summary>
    /// The world config codes of the settings that only decide how terrain is computed, never what
    /// it is - or, for the device, the precisions, the base model and its river control, whose effect
    /// is recorded another way (the base model's and the river control's in
    /// <see cref="Pipeline.ModelAssetManager.ModelIdentity"/>, only where they shape the terrain). The
    /// old base precision stays listed: worlds made with it still carry it.
    /// </summary>
    public static IEnumerable<string> AllCodes => new[]
    {
        nameof(InferenceDevice), nameof(ModelLoadMode), nameof(OffloadModels), nameof(MigraphxFusion),
        nameof(GpuUtilizationPercent),
        nameof(CpuThreads), nameof(ValidateModelHashes), nameof(DownloadRuntime), nameof(DecoderPrecision), nameof(BaseModel),
        LegacyBasePrecision, LegacyRiverControlRouting, nameof(RiverControlStrength), nameof(TileDatabase)
    }.Select(Code);

    /// <summary>Backing field of <see cref="Current"/>.</summary>
    private static InferenceSettings _current;

    /// <summary>The loaded world's settings, or the defaults when no world has been loaded (offline tools).</summary>
    public static InferenceSettings Current => _current ??= new InferenceSettings();

    /// <summary>The world config attribute code of a setting, e.g. <c>terraindiffusionInferenceDevice</c>.</summary>
    public static string Code(string setting) => CodePrefix + setting;

    /// <summary>
    /// Reads the settings from the world being loaded and stops the game if this machine cannot run
    /// them. The save is loaded, and a new world's config written, before any mod's
    /// <c>StartPre</c>, so this can run there, ahead of the model download.
    /// </summary>
    public static InferenceSettings Load(ICoreServerAPI api)
    {
        ITreeAttribute world = api.WorldManager.SaveGame?.WorldConfiguration;
        var defaults = new InferenceSettings();
        TurnOnTileDatabaseOnce(api, world);
        PinBaseModel(api, world);
        PinDecoderPrecision(api, world);
        RespellDevice(api, world);

        var settings = new InferenceSettings
        {
            InferenceDevice = NormalizeDevice(Read(world, nameof(InferenceDevice), defaults.InferenceDevice)),
            ModelLoadMode = Normalize(Read(world, nameof(ModelLoadMode), defaults.ModelLoadMode)),
            OffloadModels = Read(world, nameof(OffloadModels), "false").ToBool(defaults.OffloadModels),
            MigraphxFusion = Read(world, nameof(MigraphxFusion), "true").ToBool(defaults.MigraphxFusion),
            GpuUtilizationPercent = Pipeline.InferenceThrottle.Clamp(
                Read(world, nameof(GpuUtilizationPercent), "").ToInt(defaults.GpuUtilizationPercent)),
            CpuThreads = Math.Max(0, Read(world, nameof(CpuThreads), "0").ToInt(defaults.CpuThreads)),
            ValidateModelHashes = Read(world, nameof(ValidateModelHashes), "true").ToBool(defaults.ValidateModelHashes),
            DownloadRuntime = Read(world, nameof(DownloadRuntime), "true").ToBool(defaults.DownloadRuntime),
            DecoderPrecision = Normalize(Read(world, nameof(DecoderPrecision), defaults.DecoderPrecision)),
            BaseModel = Normalize(Read(world, nameof(BaseModel), defaults.BaseModel)),
            RiverControlStrength = Math.Clamp(Read(world, nameof(RiverControlStrength), "100").ToInt(100), 0,
                                              (int)(MaxRiverControlStrength * 100)) / 100f,
            TileDatabase = Read(world, nameof(TileDatabase), "true").ToBool(defaults.TileDatabase),
            ClimateModel = Normalize(Read(world, nameof(ClimateModel), defaults.ClimateModel))
        };

        if (Array.IndexOf(AllModelLoadModes, settings.ModelLoadMode) < 0)
        {
            throw DiffusionFailure.Fatal(api.Logger,
                $"World setting {Code(nameof(ModelLoadMode))} is \"{settings.ModelLoadMode}\", which is not one of " +
                $"{string.Join(", ", AllModelLoadModes)}. Change it with /worldconfig.");
        }

        if (Array.IndexOf(Pipeline.CoarseModelSpec.AllCodes, settings.ClimateModel) < 0)
        {
            throw DiffusionFailure.Fatal(api.Logger,
                $"World setting {Code(nameof(ClimateModel))} is \"{settings.ClimateModel}\", which is not one of " +
                $"{string.Join(", ", Pipeline.CoarseModelSpec.AllCodes)}.");
        }

        InferenceCompatibility compatibility = InferenceCompatibility.Current;
        compatibility.Log(api.Logger);
        compatibility.Require(settings, api.Logger);

        _current = settings;
        return settings;
    }

    /// <summary>One spelling per device, so "RTX" and "tensorrt-rtx" are the same choice.</summary>
    internal static string NormalizeDevice(string device) => Normalize(device) switch
    {
        "dml" => "directml",
        "trt-rtx" or "tensorrtrtx" or "rtx" => "tensorrt-rtx",
        // MIGraphX was offered as "rocm", the platform it runs on, until 0.12.0-dev.4.
        "rocm" => "migraphx",
        var other => other
    };

    /// <summary>Trims and lowercases a setting value; null becomes empty.</summary>
    private static string Normalize(string value) => (value ?? "").Trim().ToLowerInvariant();

    /// <summary>Save data key marking a world whose tile database was switched on by <see cref="TurnOnTileDatabaseOnce"/>.</summary>
    private const string TileDatabaseDefaultKey = "terraindiffusionTileDatabaseDefaultOn";

    /// <summary>
    /// The tile database is on by default since 0.11.4. Worlds created before that hold "false" from
    /// the old default, so every existing world is switched on once. A new world keeps what it was
    /// created with, and turning it off later sticks.
    /// </summary>
    private static void TurnOnTileDatabaseOnce(ICoreServerAPI api, ITreeAttribute world)
    {
        ISaveGame save = api.WorldManager.SaveGame;
        if (save == null || world == null || save.GetData(TileDatabaseDefaultKey) != null) return;
        save.StoreData(TileDatabaseDefaultKey, new byte[] { 1 });
        if (save.IsNew) return;

        string code = Code(nameof(TileDatabase));
        bool wasOff = !Read(world, nameof(TileDatabase), "true").ToBool(true);
        world.SetBool(code, true);
        if (wasOff)
        {
            api.Logger.Notification("[{0}] Turned on the tile database for this world, now the default. " +
                "Turn it off with /worldconfig {1} false.", DiffusionPaths.ModId, code);
        }
    }

    /// <summary>
    /// Writes the world's device setting back in its one spelling (<see cref="NormalizeDevice"/>), so the Customize
    /// screen and <c>/worldconfig</c> show the choice the world runs with: a world saved with "rocm", MIGraphX's
    /// name before 0.12.0-dev.4, shows "migraphx". An unknown device is left for the settings check to refuse.
    /// </summary>
    private static void RespellDevice(ICoreServerAPI api, ITreeAttribute world)
    {
        string code = Code(nameof(InferenceDevice));
        string stored = Read(world, nameof(InferenceDevice), "");
        string device = NormalizeDevice(stored);
        if (stored.Length == 0 || stored == device || Array.IndexOf(InferenceCompatibility.AllDevices, device) < 0) return;

        world.SetString(code, device);
        api.Logger.Notification("[{0}] World setting {1} \"{2}\" is now spelled \"{3}\".", DiffusionPaths.ModId, code,
            stored, device);
    }

    /// <summary>
    /// Settles the base model of a world that has none, once, and writes it into the world's settings
    /// so <c>/worldconfig</c> shows it. A world made when the setting was the base precision keeps the
    /// original model at that precision, so the ground it generates from here on meets the ground it
    /// has. A new world without one, as a server can create, takes what the Customize screen would
    /// have given it; any other world predates both settings and was made with the original FP32 model.
    /// </summary>
    private static void PinBaseModel(ICoreServerAPI api, ITreeAttribute world)
    {
        ISaveGame save = api.WorldManager.SaveGame;
        string code = Code(nameof(BaseModel));
        if (save == null || world == null || world.HasAttribute(code)) return;

        string legacyPrecision = Normalize(Read(world, LegacyBasePrecision, ""));
        string model = legacyPrecision.Length > 0 ? Pipeline.BaseModelSpec.OriginalCode(legacyPrecision)
            : save.IsNew ? Pipeline.BaseModelSpec.NewWorldDefault.Code
            : Pipeline.BaseModelSpec.OriginalFp32.Code;
        world.SetString(code, model);
        // An invalid old precision is refused as the settings are checked, which says why.
        if (!save.IsNew && Pipeline.BaseModelSpec.TryByCode(model) != null)
        {
            api.Logger.Notification("[{0}] This world was made before the base model setting, so it keeps the " +
                "model it was made with: {1} {2}.", DiffusionPaths.ModId, code, model);
        }
    }

    /// <summary>
    /// Settles the decoder precision of a world that has none, once, and writes it into the world's settings
    /// so <c>/worldconfig</c> shows it. The decoder draws the final heights, so a world keeps the one it was
    /// made with: a new world without one, as a server can create, takes what the Customize screen would have
    /// given it (<see cref="NewWorldDecoderPrecision"/>), and any other world was made when FP32 was the
    /// default.
    /// </summary>
    private static void PinDecoderPrecision(ICoreServerAPI api, ITreeAttribute world)
    {
        ISaveGame save = api.WorldManager.SaveGame;
        string code = Code(nameof(DecoderPrecision));
        if (save == null || world == null || world.HasAttribute(code)) return;

        string precision = save.IsNew ? NewWorldDecoderPrecision : "fp32";
        world.SetString(code, precision);
        if (!save.IsNew)
        {
            api.Logger.Notification("[{0}] This world was made when the decoder defaulted to FP32, so it keeps it: {1} {2}.",
                DiffusionPaths.ModId, code, precision);
        }
    }

    /// <summary>Reads one setting from the world config as text.</summary>
    /// <param name="world">The world config.</param>
    /// <param name="setting">The property name; prefixed by <see cref="Code"/>.</param>
    /// <param name="fallback">Returned when the setting is absent or blank.</param>
    private static string Read(ITreeAttribute world, string setting, string fallback) =>
        DiffusionWorldSettings.ReadWorldConfig(world, Code(setting), fallback);
}
