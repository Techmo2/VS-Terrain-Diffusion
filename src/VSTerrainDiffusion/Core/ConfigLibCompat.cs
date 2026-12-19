using System;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// Optional integration with ConfigLib, which gives every mod that describes its settings an
/// in-game settings screen.
///
/// There is no compile-time or run-time dependency on ConfigLib here, and there deliberately is no
/// C# API call either. ConfigLib picks up <c>assets/vsterraindiffusion/config/configlib-patches.json</c>
/// on its own and edits <c>ModConfig/vsterraindiffusion.json</c> in place - the same file this mod
/// reads at startup, keys and nesting untouched - so with ConfigLib absent nothing changes and with
/// it present the file simply gains a GUI. All this class does is listen on the event bus so the
/// handful of settings that can take effect without a restart do: the Terrain Sampler's height source,
/// the stored-terrain limits, verbose logging and the bare-rock settings.
///
/// Because ConfigLib owns the file once it is installed, nothing here writes
/// <see cref="DiffusionConfig.Instance"/> back to disk, and nothing here applies a world-shaping
/// setting to the running world: terrain tiles are cached, so a value that changed halfway through
/// a session would leave a seam between the chunks generated before it and the ones after. Those
/// settings are read from the file on the next start, which is what the GUI's hover text says.
/// </summary>
public static class ConfigLibCompat
{
    /// <summary>ConfigLib's mod ID.</summary>
    private const string ModDomain = "configlib";

    /// <summary>The server, while installed.</summary>
    private static ICoreServerAPI _api;

    /// <summary>The event bus listener, while installed.</summary>
    private static EventBusListenerDelegate _listener;

    /// <summary>Whether ConfigLib is installed, and therefore whether the settings screen exists.</summary>
    public static bool IsPresent(ICoreAPI api) => api.ModLoader.IsModEnabled(ModDomain);

    /// <summary>
    /// Listens for ConfigLib's setting-changed events, if ConfigLib is installed. Idempotent.
    /// </summary>
    /// <param name="api">The server API.</param>
    public static void Install(ICoreServerAPI api)
    {
        if (_listener != null || !IsPresent(api)) return;

        _api = api;
        _listener = OnSettingChanged;

        // Pushed on the server bus both when a client with controlserver saves the settings screen
        // and when the server applies the change to its own copy, so the value has already landed
        // in ConfigLib by the time this runs on either path.
        api.Event.RegisterEventBusListener(_listener, 0.5, $"configlib:{DiffusionPaths.ModId}:setting-changed");

        api.Logger.Notification("[{0}] ConfigLib is installed; the settings screen can edit {1}.",
            DiffusionPaths.ModId, DiffusionPaths.ModId + ".json");
    }

    /// <summary>Stops listening. Safe to call when not installed.</summary>
    public static void Uninstall()
    {
        if (_listener == null) return;
        _api?.Event.UnregisterEventBusListener(_listener);
        _listener = null;
        _api = null;
    }

    /// <summary>Applies one changed setting, logging rather than throwing if it fails.</summary>
    /// <param name="eventName">The event's name.</param>
    /// <param name="handling">Left alone.</param>
    /// <param name="data">ConfigLib's payload: the setting's path and new value.</param>
    private static void OnSettingChanged(string eventName, ref EnumHandling handling, IAttribute data)
    {
        if (data is not ITreeAttribute tree) return;

        // The setting code is the path into the config file, so a nested one arrives as
        // "WorldGen/ForestClearings".
        string code = tree.GetAsString("setting");
        if (string.IsNullOrEmpty(code)) return;

        try
        {
            Apply(code, tree);
        }
        catch (Exception e)
        {
            _api?.Logger.Warning("[{0}] Could not apply the '{1}' setting from ConfigLib: {2}",
                DiffusionPaths.ModId, code, e.Message);
        }
    }

    /// <summary>
    /// Applies a setting that can change while the server runs; others wait for the next start.
    /// </summary>
    /// <param name="code">The setting's path in the config file, e.g. "WorldGen/ForestClearings".</param>
    /// <param name="tree">ConfigLib's payload, holding the new value.</param>
    private static void Apply(string code, ITreeAttribute tree)
    {
        ILogger logger = _api?.Logger;

        switch (code)
        {
            case nameof(DiffusionConfig.TerrainSamplerHeight):
            {
                string mode = (tree.GetAsString("value") ?? "full").Trim().ToLowerInvariant();
                DiffusionConfig.Instance.TerrainSamplerHeight = mode is "coarse" or "stored" ? mode : "full";
                logger?.Notification("[{0}] Algernon's Terrain Sampler now gets {1} heights.",
                    DiffusionPaths.ModId, DiffusionConfig.Instance.TerrainSamplerHeight);
                return;
            }

            case "WorldGen/" + nameof(WorldGenConfig.TranslocatorStoredTerrainOnly):
            {
                // Read per candidate, and it never changes what a chunk contains.
                bool storedOnly = tree.GetAsBool("value", DiffusionConfig.Instance.WorldGen.TranslocatorStoredTerrainOnly);
                DiffusionConfig.Instance.WorldGen.TranslocatorStoredTerrainOnly = storedOnly;
                logger?.Notification("[{0}] Translocator searches {1}.", DiffusionPaths.ModId,
                    storedOnly ? "now only inspect stored terrain" : "inspect any terrain again");
                return;
            }

            case "WorldGen/" + nameof(WorldGenConfig.ChunksStoredTerrainOnly):
            {
                // Read per column, and a held column has nothing built to change.
                bool storedOnly = tree.GetAsBool("value", DiffusionConfig.Instance.WorldGen.ChunksStoredTerrainOnly);
                DiffusionConfig.Instance.WorldGen.ChunksStoredTerrainOnly = storedOnly;
                logger?.Notification("[{0}] Chunks {1}.", DiffusionPaths.ModId,
                    storedOnly ? "now generate from stored terrain only" : "generate anywhere again");
                return;
            }

            case "WorldGen/" + nameof(WorldGenConfig.BareSlopeRock):
            case "WorldGen/" + nameof(WorldGenConfig.BareSlopeDryDegrees):
            case "WorldGen/" + nameof(WorldGenConfig.BareSlopeHumidDegrees):
            {
                // Only how the surface is dressed: chunks generated from here on use the new values.
                WorldGenConfig worldGen = DiffusionConfig.Instance.WorldGen;
                BareSlopeRule rule = worldGen.BareSlopeRule;
                string setting = code["WorldGen/".Length..];
                if (setting == nameof(WorldGenConfig.BareSlopeRock))
                    worldGen.BareSlopeRock = tree.GetAsBool("value", worldGen.BareSlopeRock);
                else if (setting == nameof(WorldGenConfig.BareSlopeDryDegrees))
                    worldGen.UseBareSlopeRule(new BareSlopeRule((float)tree.GetDecimal("value", rule.DryDegrees), rule.HumidDegrees));
                else
                    worldGen.UseBareSlopeRule(new BareSlopeRule(rule.DryDegrees, (float)tree.GetDecimal("value", rule.HumidDegrees)));

                logger?.Notification("[{0}] Bare rock on steep slopes: {1}, for chunks generated from now on " +
                                     "(/wgen regenk redoes the chunks around you).", DiffusionPaths.ModId,
                    worldGen.BareSlopeRock ? worldGen.BareSlopeRule.ToString() : "off");
                return;
            }

            case "WorldGen/" + nameof(WorldGenConfig.TalusGravel):
            case "WorldGen/" + nameof(WorldGenConfig.TalusReposeDegrees):
            case "WorldGen/" + nameof(WorldGenConfig.TalusRunoutDegrees):
            case "WorldGen/" + nameof(WorldGenConfig.TalusLengthMeters):
            case "WorldGen/" + nameof(WorldGenConfig.TalusStoneDensity):
            {
                // Only how the surface is dressed: chunks generated from here on use the new values.
                WorldGenConfig worldGen = DiffusionConfig.Instance.WorldGen;
                TalusRule rule = worldGen.TalusRule;
                float Value(float current) => (float)tree.GetDecimal("value", current);
                switch (code["WorldGen/".Length..])
                {
                    case nameof(WorldGenConfig.TalusGravel):
                        worldGen.TalusGravel = tree.GetAsBool("value", worldGen.TalusGravel);
                        break;
                    case nameof(WorldGenConfig.TalusReposeDegrees):
                        worldGen.UseTalusRule(new TalusRule(Value(rule.ReposeDegrees), rule.RunoutDegrees, rule.LengthMeters, rule.StoneDensity));
                        break;
                    case nameof(WorldGenConfig.TalusRunoutDegrees):
                        worldGen.UseTalusRule(new TalusRule(rule.ReposeDegrees, Value(rule.RunoutDegrees), rule.LengthMeters, rule.StoneDensity));
                        break;
                    case nameof(WorldGenConfig.TalusLengthMeters):
                        worldGen.UseTalusRule(new TalusRule(rule.ReposeDegrees, rule.RunoutDegrees, Value(rule.LengthMeters), rule.StoneDensity));
                        break;
                    default:
                        worldGen.UseTalusRule(new TalusRule(rule.ReposeDegrees, rule.RunoutDegrees, rule.LengthMeters, Value(rule.StoneDensity)));
                        break;
                }

                logger?.Notification("[{0}] Talus below bare rock: {1}, for chunks generated from now on " +
                                     "(/wgen regenk redoes the chunks around you).", DiffusionPaths.ModId,
                    worldGen.TalusGravel ? worldGen.TalusRule.ToString() : "off");
                return;
            }

            case nameof(DiffusionConfig.VerboseInference):
            {
                bool verbose = tree.GetAsBool("value", DiffusionConfig.Instance.VerboseInference);
                DiffusionConfig.Instance.VerboseInference = verbose;
                logger?.Notification("[{0}] Verbose inference logging {1}.",
                    DiffusionPaths.ModId, verbose ? "on" : "off");
                return;
            }

            default:
                logger?.Notification(
                    "[{0}] '{1}' was changed in the settings screen and saved to {2}. It is read when the " +
                    "world generator starts, so it takes effect the next time the server starts.",
                    DiffusionPaths.ModId, code, DiffusionPaths.ModId + ".json");
                return;
        }
    }
}
