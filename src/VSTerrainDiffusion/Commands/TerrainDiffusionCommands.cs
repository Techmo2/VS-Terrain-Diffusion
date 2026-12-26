using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Native;
using VSTerrainDiffusion.Pipeline;
using VSTerrainDiffusion.WorldGen;

namespace VSTerrainDiffusion.Commands;

/// <summary>
/// The <c>/terraindiffusion</c> (<c>/tdiff</c>) server command: registration, and the subcommands that
/// inspect or steer the generator. The climate and column readouts are in <see cref="ClimateReadouts"/>.
/// </summary>
public sealed class TerrainDiffusionCommands
{
    /// <summary>The server API.</summary>
    private readonly ICoreServerAPI _api;

    /// <summary>The mod system, for the world's current provider, settings and water.</summary>
    private readonly TerrainDiffusionModSystem _mod;

    /// <summary>The climate readout subcommands.</summary>
    private readonly ClimateReadouts _readouts;

    /// <summary>Creates the command handlers for one server.</summary>
    /// <param name="api">The server API.</param>
    /// <param name="mod">The mod system whose current world state the commands read.</param>
    public TerrainDiffusionCommands(ICoreServerAPI api, TerrainDiffusionModSystem mod)
    {
        _api = api;
        _mod = mod;
        _readouts = new ClimateReadouts(api, mod);
    }

    /// <summary>Registers <c>/terraindiffusion</c> and its subcommands with the server.</summary>
    public void Register()
    {
        CommandArgumentParsers parsers = _api.ChatCommands.Parsers;
        _api.ChatCommands
            .Create("terraindiffusion")
            .WithAlias("tdiff")
            .WithDescription("Inspect the Terrain Diffusion generator")
            .RequiresPrivilege(Privilege.controlserver)
            .BeginSubCommand("status")
                .WithDescription("Show the model, device and world scaling in use")
                .HandleWith(Charged(OnStatus))
            .EndSubCommand()
            .BeginSubCommand("gpulimit")
                .WithDescription("Show or set the share of the time inference may keep the device busy")
                .WithArgs(parsers.OptionalInt("percent"))
                .HandleWith(Charged(OnGpuLimit))
            .EndSubCommand()
            .BeginSubCommand("map")
                .WithDescription("Show the address of the debug map, if it is running")
                .HandleWith(Charged(OnMap))
            .EndSubCommand()
            .BeginSubCommand("here")
                .WithDescription("Show the model's elevation and climate at your position")
                .RequiresPlayer()
                .HandleWith(Charged(_readouts.OnHere))
            .EndSubCommand()
            .BeginSubCommand("season")
                .WithDescription("Show the seasonal temperature and rainfall cycle at a position")
                .WithArgs(parsers.Int("x"), parsers.Int("z"))
                .HandleWith(Charged(_readouts.OnSeason))
            .EndSubCommand()
            .BeginSubCommand("climate")
                .WithDescription("Show the climate other mods see at a position: monthly temperature and rain, diurnal range, Köppen class")
                .WithArgs(parsers.OptionalInt("x"), parsers.OptionalInt("z"))
                .HandleWith(Charged(_readouts.OnClimate))
            .EndSubCommand()
            .BeginSubCommand("rivers")
                .WithDescription("Show the Rivers network around a position (diagnostics)")
                .WithArgs(parsers.OptionalInt("x"), parsers.OptionalInt("z"))
                .HandleWith(Charged(OnRivers))
            .EndSubCommand()
            .BeginSubCommand("tiles")
                .WithDescription("Show this world's tile database, or empty it with 'clear'")
                .WithArgs(parsers.OptionalWord("clear"))
                .HandleWith(Charged(OnTiles))
            .EndSubCommand()
            .BeginSubCommand("pregen")
                .WithDescription("Pregenerate into the tile database: [circle|square] <radius> [x z], " +
                                 "rect <north/south> <east/west> [x z], or stop. No argument: progress")
                .WithArgs(parsers.OptionalWord("shape|radius|stop"), parsers.OptionalWord("radius|x"),
                          parsers.OptionalWord("x|z|radius"), parsers.OptionalWord("z|x"), parsers.OptionalWord("z"))
                .HandleWith(Charged(OnPregen))
            .EndSubCommand()
            .BeginSubCommand("render")
                .WithDescription("Top-down PNG render to TerrainDiffusionRenders/<name>: <size> [x z] [name], or stop. " +
                                 "No argument: progress")
                .WithArgs(parsers.OptionalWord("size|stop"), parsers.OptionalWord("x|name"), parsers.OptionalWord("z|x"),
                          parsers.OptionalWord("name|z"))
                .HandleWith(Charged(OnRender))
            .EndSubCommand()
            .BeginSubCommand("coast")
                .WithDescription("Show the nearest coarse-model sea to a position and a shore block (diagnostics)")
                .WithArgs(parsers.OptionalInt("x"), parsers.OptionalInt("z"))
                .HandleWith(Charged(OnCoast))
            .EndSubCommand()
            .BeginSubCommand("column")
                .WithDescription("Show the generated block column at a position (diagnostics)")
                .WithArgs(parsers.Int("x"), parsers.Int("z"))
                .HandleWith(Charged(_readouts.OnColumn))
            .EndSubCommand();
    }

    /// <summary>
    /// A command handler whose terrain reads are the commands' (<see cref="TerrainCallerKind.Commands"/>): a share of
    /// the device of their own, so a typed command neither waits behind a flood of other mods' requests nor holds up
    /// the world's chunks.
    /// </summary>
    private static OnCommandDelegate Charged(OnCommandDelegate handler) => args =>
    {
        using (TerrainCaller.ActingFor(TerrainCallerKind.Commands)) return handler(args);
    };

    /// <summary>
    /// The block column two optional int arguments name, or the caller's when either is missing.
    /// </summary>
    /// <param name="args">The command's arguments.</param>
    /// <param name="first">Index of the x argument; z follows it.</param>
    /// <param name="x">Column X.</param>
    /// <param name="z">Column Z.</param>
    /// <returns>False when the arguments are missing and the caller has no entity.</returns>
    internal static bool TryPositionOrCaller(TextCommandCallingArgs args, int first, out int x, out int z)
    {
        if (!args.Parsers[first].IsMissing && !args.Parsers[first + 1].IsMissing)
        {
            x = (int)args[first];
            z = (int)args[first + 1];
            return true;
        }

        Entity caller = args.Caller?.Entity;
        x = caller == null ? 0 : (int)caller.Pos.X;
        z = caller == null ? 0 : (int)caller.Pos.Z;
        return caller != null;
    }

    /// <summary><c>/tdiff status</c>: the model, device, caches, timings and world scaling in use.</summary>
    private TextCommandResult OnStatus(TextCommandCallingArgs args)
    {
        DiffusionWorldSettings settings = _mod.Settings;
        TerrainDiffusionProvider provider = _mod.Provider;
        if (settings == null) return TextCommandResult.Success("Terrain Diffusion has not initialised yet.");
        if (!settings.Enabled) return TextCommandResult.Success("Terrain Diffusion is disabled for this world.");
        if (provider == null)
        {
            string reason = PipelineModels.LoadFailure?.Message ?? "still loading";
            return TextCommandResult.Success("Terrain Diffusion is not running: " + reason);
        }

        InferenceSettings inference = InferenceSettings.Current;
        Debug.DebugMapServer debugMap = _mod.DebugMap;
        WorldWater water = _mod.Water;
        TilePregenerator pregen = _mod.Pregeneration.Current;
        var lines = new List<string>
        {
            "Terrain Diffusion active",
            "",
            $"Requested device: {inference.InferenceDevice}",
            $"Models: coarse fp32, base {inference.BaseSpec.Code}, decoder {inference.DecoderPrecision}",
            $"River inputs: {RiverInputsLine(inference)}",
            $"Runtime: {OnnxRuntimeBootstrap.ActiveRuntimeDescription}",
            $"Provider: {OnnxModel.ActiveProvider}",
            $"Worker restarts: {PipelineModels.DescribeRestarts() ?? "none"}",
            $"Model resolution: {WorldPipelineModelConfig.Instance.NativeResolution:0.##} m per pixel",
            $"CPU threads: {(inference.CpuThreads > 0 ? inference.CpuThreadsOr(0) : "auto")}",
            $"Models resident: {(inference.OffloadModels ? "no, one at a time (terraindiffusionOffloadModels)" : "yes")}",
            $"Latent batch: {provider.LatentBatchSize}",
            $"Pipeline cache: {provider.PipelineCachedBytes / 1048576.0:0.#} / " +
            $"{DiffusionConfig.Instance.TileCacheMegabytes} MB",
            $"Pipeline windows computed: {provider.PipelineComputedWindows}",
            $"Translocator search: {TranslocatorSearchCompat.Describe()}",
            $"Stored terrain only: {StoredTerrainGate.Describe()}",
            $"Device: {provider.DeviceStatus}",
            $"Device limit: {InferenceThrottle.Describe()}",
            $"Settings screen: {(ConfigLibCompat.IsPresent(_api) ? "ConfigLib" : "not installed")}",
            $"Debug map: {(debugMap?.IsRunning == true ? debugMap.Url : "off")}",
            $"Tiles generated: {provider.TilesGenerated}",
            $"Water: {(water == null ? "off" : water.Describe())}",
            $"Open sea: {provider.OpenSea.Describe()}",
            $"Tile database: {DescribeTileStore(provider.Store)}",
            $"Pregeneration: {(pregen == null ? "none" : pregen.Describe())}",
            $"Tile size: {provider.TileSize}x{provider.TileSize} blocks",
            $"Average tile time: {provider.AverageTileMillis} ms",
            $"Model inference: {provider.ModelTimingSummary}",
            $"Inference share of tile time: {provider.InferenceSharePercent}%",
            $"Scratch arrays: {ScratchArrays.Describe()}",
            "",
            $"Horizontal scale: {settings.MetersPerBlock:0.##} m per block (scale {settings.Scale})",
            $"Vertical scale: {settings.DescribeHeight()}",
            $"Sea level: Y {settings.SeaLevel}",
            $"World height: {settings.MapSizeY}",
            $"Headroom: {settings.HeadroomBlocks} blocks above sea level",
            $"Linear up to: {settings.LinearRangeMeters:0} m of elevation",
            $"Climate: {settings.ClimateMode.ToString().ToLowerInvariant()}"
        };

        // Each consumer's share of the device, under the device's own line.
        lines.InsertRange(lines.FindIndex(line => line.StartsWith("Device:")) + 1,
            provider.DeviceShares.Select(share => "  " + share));

        // A mod that fills the terrain itself reports beside the water and sea it took over.
        if (TerrainTakeovers.For(_api) is { } takeover)
            lines.InsertRange(lines.FindIndex(line => line.StartsWith("Tile database:")), takeover.Describe());

        if (!settings.Climate.IsNeutral) lines.Add($"Global climate: {settings.Climate}");
        lines.Add($"Latitude bands: {settings.Latitude.Status}");

        return TextCommandResult.Success(string.Join("\n", lines));
    }

    /// <summary>
    /// One line on the rivers the base model is told: which sources draw them, or why none do. The
    /// sources registered but not drawing (the base model does not read rivers) are named too, so a
    /// player wondering why Rivers changes nothing can see that it would.
    /// </summary>
    private static string RiverInputsLine(InferenceSettings inference)
    {
        IReadOnlyList<string> active = Api.RiverInputs.ActiveIds, registered = Api.RiverInputs.RegisteredIds;
        if (!inference.BaseSpec.CarvesRivers)
        {
            return registered.Count == 0
                ? "none (this base model does not read rivers)"
                : $"not read by this base model (registered: {string.Join(", ", registered)})";
        }

        return active.Count == 0
            ? "none registered: the model is told no rivers"
            : string.Join(", ", active);
    }

    /// <summary>One line on the tile database: size, and this session's reads and writes.</summary>
    private static string DescribeTileStore(TerrainTileStore store) => store == null
        ? "off (terraindiffusionTileDatabase)"
        : $"{store.CountTiles()} tiles and {store.CountCoarseWindows()} coarse windows, " +
          $"{store.SizeOnDisk() / 1048576.0:0.#} MB; this session {store.TilesLoaded} tiles read " +
          $"({store.AverageLoadMillis:0.#} ms each), {store.TilesSaved} written ({store.AverageTileBytes / 1024} KB, " +
          $"{store.AverageSaveMillis:0.#} ms each), {store.TilesPending} queued; {store.CoarseWindowsLoaded} coarse " +
          $"windows read, {store.CoarseWindowsSaved} written";

    /// <summary><c>/tdiff gpulimit [percent]</c>: shows or sets, and saves with the world, the inference duty cycle.</summary>
    private TextCommandResult OnGpuLimit(TextCommandCallingArgs args)
    {
        // An omitted OptionalInt reads back as 0 rather than null, which would clamp to the lowest
        // setting instead of printing the current one. ArgCount is no help either: it is how many
        // tokens the parsers consume, not how many were given.
        if (args.Parsers[0].IsMissing)
        {
            return TextCommandResult.Success(
                $"Inference is limited to {InferenceThrottle.Describe()}. " +
                "Pass a percentage from 5 to 100 to change it.");
        }

        int requested = (int)args[0];
        InferenceThrottle.UtilizationPercent = requested;
        int applied = InferenceThrottle.UtilizationPercent;
        InferenceSettings.Current.GpuUtilizationPercent = applied;

        // Saved with the world, as the Customize screen's own value is.
        string code = InferenceSettings.Code(nameof(InferenceSettings.GpuUtilizationPercent));
        _api.WorldManager.SaveGame.WorldConfiguration.SetInt(code, applied);
        string persisted = $"Saved to this world's {code}.";

        string effect = applied >= 100
            ? "World generation runs at full speed."
            : $"World generation will take roughly {100f / applied:0.#} times as long, " +
              "in exchange for the device being free between model runs.";

        return TextCommandResult.Success($"Inference is now limited to {applied}% of the time. {effect} {persisted}");
    }

    /// <summary><c>/tdiff map</c>: the debug map's address, or how to turn it on.</summary>
    private TextCommandResult OnMap(TextCommandCallingArgs args)
    {
        Debug.DebugMapServer debugMap = _mod.DebugMap;
        if (debugMap == null || !debugMap.IsRunning)
        {
            return TextCommandResult.Success(
                $"The debug map is off. Set debugMapPort in {DiffusionPaths.ModId}.json (8088 is a reasonable " +
                "choice) and restart the server.");
        }

        return TextCommandResult.Success(
            $"Debug map: {debugMap.Url}\n" +
            $"Remembering {debugMap.TileCount} of the last {DiffusionConfig.Instance.DebugMapHistoryTiles} tiles.");
    }

    /// <summary><c>/tdiff rivers [x z]</c>: the Rivers network around a position, the caller's by default.</summary>
    private TextCommandResult OnRivers(TextCommandCallingArgs args)
    {
        if (!RiversCompat.Installed) return TextCommandResult.Success("Rivers is not generating this world's rivers.");

        if (!TryPositionOrCaller(args, 0, out int x, out int z))
            return TextCommandResult.Error("Give an x and z, or run this as a player.");

        return TextCommandResult.Success(RiversCompat.DescribeRegion(x, z));
    }

    /// <summary>Coarse cells searched out from the position, each way: about 490 km at the default scale.</summary>
    private const int CoastSearchCells = 64;

    /// <summary>Coarse cells read per model call while searching for the coast.</summary>
    private const int CoastBlockCells = 16;

    /// <summary>
    /// <c>/tdiff coast [x z]</c>: the nearest coarse sea cell to a position, searched square by square outward,
    /// and the land cell beside it nearest the position (its shore), in blocks.
    /// </summary>
    private TextCommandResult OnCoast(TextCommandCallingArgs args)
    {
        TerrainDiffusionProvider provider = _mod.Provider;
        if (provider == null) return TextCommandResult.Error("Terrain Diffusion is not generating this world.");
        int x, z;
        if (!args.Parsers[0].IsMissing && !args.Parsers[1].IsMissing)
        {
            x = (int)args[0];
            z = (int)args[1];
        }
        else if (args.Caller.Entity != null)
        {
            x = (int)args.Caller.Entity.Pos.X;
            z = (int)args.Caller.Entity.Pos.Z;
        }
        else if (SpawnBlock() is { } spawn)
        {
            x = spawn.X;
            z = spawn.Z;
        }
        else return TextCommandResult.Error("Give an x and z (the world has no spawn yet).");

        // Read the coarse model in blocks of cells around the position, nearest blocks first
        (int ci, int cj) = provider.CoarseCellOfBlock(x, z);
        int span = 2 * CoastSearchCells + CoastBlockCells, origin = -CoastSearchCells - CoastBlockCells / 2;
        int blocks = span / CoastBlockCells;
        var order = new List<(int Bi, int Bj)>();
        for (int bi = 0; bi < blocks; bi++)
        for (int bj = 0; bj < blocks; bj++) order.Add((bi, bj));
        int middle = blocks / 2;
        order.Sort((a, b) => Math.Max(Math.Abs(a.Bi - middle), Math.Abs(a.Bj - middle))
            .CompareTo(Math.Max(Math.Abs(b.Bi - middle), Math.Abs(b.Bj - middle))));

        var elevation = new float[CoastBlockCells * CoastBlockCells];
        var precipitation = new float[elevation.Length];
        var temperature = new float[elevation.Length];
        var sea = new Dictionary<(int I, int J), bool>();
        (int I, int J)? nearest = null;
        double nearestDistance = double.PositiveInfinity;
        int ring = -1;
        foreach ((int bi, int bj) in order)
        {
            int blockRing = Math.Max(Math.Abs(bi - middle), Math.Abs(bj - middle));
            if (nearest != null && blockRing > ring + 1) break;     // nothing farther can be nearer
            int i0 = ci + origin + bi * CoastBlockCells, j0 = cj + origin + bj * CoastBlockCells;
            if (!provider.CoarseRegion(i0, j0, CoastBlockCells, elevation, precipitation, temperature))
            {
                return TextCommandResult.Error("The coarse model failed; see the server log.");
            }
            for (int k = 0; k < elevation.Length; k++)
            {
                int i = i0 + k / CoastBlockCells, j = j0 + k % CoastBlockCells;
                bool isSea = elevation[k] <= 0f;
                sea[(i, j)] = isSea;
                double distance = Math.Sqrt((double)(i - ci) * (i - ci) + (double)(j - cj) * (j - cj));
                if (isSea && distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = (i, j);
                    ring = blockRing;
                }
            }
        }
        if (nearest is not { } found)
        {
            return TextCommandResult.Success(
                $"No sea within {CoastSearchCells} coarse cells ({CoastSearchCells * provider.CoarseCellBlocks / 1000} km) " +
                $"of {x}, {z}.");
        }

        // The shore: the land cell beside the sea cell nearest the position
        (int I, int J) shore = found;
        double shoreDistance = double.PositiveInfinity;
        for (int di = -1; di <= 1; di++)
        for (int dj = -1; dj <= 1; dj++)
        {
            (int I, int J) cell = (found.I + di, found.J + dj);
            if (!sea.TryGetValue(cell, out bool isSea) || isSea) continue;
            double distance = Math.Sqrt((double)(cell.I - ci) * (cell.I - ci) + (double)(cell.J - cj) * (cell.J - cj));
            if (distance < shoreDistance)
            {
                shoreDistance = distance;
                shore = cell;
            }
        }
        (double seaX, double seaZ) = provider.CoarseCellCentre(found.I, found.J);
        (double shoreX, double shoreZ) = provider.CoarseCellCentre(shore.I, shore.J);
        double km = nearestDistance * provider.CoarseCellBlocks * _mod.Settings.MetersPerBlock / 1000.0;
        return TextCommandResult.Success(
            $"Nearest coarse sea to {x}, {z}: {seaX:0}, {seaZ:0} ({km:0} km). Shore (land beside it): {shoreX:0}, {shoreZ:0}.");
    }

    /// <summary>The world's spawn block, or null before it has one (the game throws until then).</summary>
    private BlockPos SpawnBlock()
    {
        try
        {
            return _api.World.DefaultSpawnPosition?.AsBlockPos;
        }
        catch (NullReferenceException)
        {
            return null;
        }
    }

    /// <summary><c>/tdiff tiles [clear]</c>: shows or empties the world's tile database.</summary>
    private TextCommandResult OnTiles(TextCommandCallingArgs args)
    {
        TerrainDiffusionProvider provider = _mod.Provider;
        TerrainTileStore store = provider?.Store;
        if (store == null)
        {
            return TextCommandResult.Success(
                "This world keeps no tile database. Turn on terraindiffusionTileDatabase with /worldconfig and reload the world.");
        }

        string action = args.Parsers[0].IsMissing ? "" : ((string)args[0]).Trim().ToLowerInvariant();
        if (action == "") return TextCommandResult.Success($"{store.Path}\n{DescribeTileStore(store)}");
        if (action != "clear") return TextCommandResult.Error("The only action is 'clear'.");

        long removed = provider.ClearStoredTiles();
        return TextCommandResult.Success(
            $"Removed {removed} stored tiles; terrain not yet in a chunk will be generated again.");
    }

    /// <summary>
    /// <c>/tdiff pregen [[circle|square] radius [x z] | rect northSouth eastWest [x z] | stop]</c>:
    /// starts, stops or reports pregeneration. A bare radius is a circle.
    /// </summary>
    private TextCommandResult OnPregen(TextCommandCallingArgs args)
    {
        PregenerationController pregeneration = _mod.Pregeneration;
        var words = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            if (!args.Parsers[i].IsMissing) words.Add(((string)args[i]).Trim().ToLowerInvariant());
        }
        if (words.Count == 0) return TextCommandResult.Success(pregeneration.Describe());
        if (words.Count == 1 && words[0] == "stop") return StopPregen(pregeneration);

        if (!TryParsePregenShape(words, out PregenShape shape, out int[] radii, out int? atX, out int? atZ,
                out string error))
        {
            return TextCommandResult.Error(error);
        }

        TerrainDiffusionProvider provider = _mod.Provider;
        if (provider == null) return TextCommandResult.Error("Terrain Diffusion is not generating this world.");
        if (provider.Store == null)
        {
            return TextCommandResult.Error(
                "Pregen needs the tile database. Turn on terraindiffusionTileDatabase with /worldconfig, then " +
                "reload the world.");
        }
        if (pregeneration.IsRunning)
        {
            return TextCommandResult.Error(
                $"A pregen is already running: {pregeneration.Current.Describe()}. Stop it first with /tdiff pregen stop.");
        }

        int x, z;
        if (atX.HasValue && atZ.HasValue)
        {
            x = atX.Value;
            z = atZ.Value;
        }
        else
        {
            BlockPos spawn = SpawnBlock();
            x = spawn?.X ?? _api.WorldManager.MapSizeX / 2;
            z = spawn?.Z ?? _api.WorldManager.MapSizeZ / 2;
        }

        PregenArea area = shape switch
        {
            PregenShape.Square => PregenArea.Square(x, z, radii[0]),
            PregenShape.Rectangle => PregenArea.Rectangle(x, z, radii[0], radii[1]),
            _ => PregenArea.Circle(x, z, radii[0])
        };
        TilePregenerator job = pregeneration.Start(provider, area, args.Caller.Player?.PlayerUID);

        // From this session's tile times, so only once some tile has been generated.
        int minutes = (int)Math.Ceiling(job.TileCount * provider.AverageTileMillis / 60000.0);
        string eta = minutes > 0 ? $" ETA {minutes} minute{(minutes == 1 ? "" : "s")}." : "";
        return TextCommandResult.Success(
            $"Pregen started over {area.Describe()} " +
            $"({TilePregenerator.Count(job.TileCount)} tiles and {job.CoarseAreaCount} coarse tiles).{eta} " +
            "Stop with /tdiff pregen stop.");
    }

    /// <summary>
    /// Reads the words of <c>/tdiff pregen</c> after it: an optional shape (a bare number is a
    /// circle's radius), its radii - one for a circle or square, north/south then east/west for a
    /// rectangle - and an optional centre.
    /// </summary>
    /// <param name="words">The arguments, trimmed and lower case.</param>
    /// <param name="shape">The shape named.</param>
    /// <param name="radii">Its radii in blocks, each 1 to <see cref="PregenerationController.MaxRadius"/>.</param>
    /// <param name="x">The centre's X, or null when none was given.</param>
    /// <param name="z">The centre's Z, or null when none was given.</param>
    /// <param name="error">Why the words don't parse.</param>
    /// <returns>False, with <paramref name="error"/> set, when they don't.</returns>
    private static bool TryParsePregenShape(List<string> words, out PregenShape shape, out int[] radii,
                                            out int? x, out int? z, out string error)
    {
        shape = PregenShape.Circle;
        radii = null;
        x = z = null;
        error = "Usage: " + PregenerationController.UsageText + ", or /tdiff pregen stop.";

        int next = 0;
        switch (words[0])
        {
            case "circle": next = 1; break;
            case "square": shape = PregenShape.Square; next = 1; break;
            case "rect" or "rectangle": shape = PregenShape.Rectangle; next = 1; break;
        }

        int radiusCount = shape == PregenShape.Rectangle ? 2 : 1;
        int rest = words.Count - next - radiusCount;
        if (rest != 0 && rest != 2) return false;

        var values = new int[words.Count - next];
        for (int i = 0; i < values.Length; i++)
        {
            if (!int.TryParse(words[next + i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
                return false;
        }

        radii = values[..radiusCount];
        foreach (int radius in radii)
        {
            if (radius < 1) return false;
            if (radius > PregenerationController.MaxRadius)
            {
                error = $"A radius can be at most {TilePregenerator.Count(PregenerationController.MaxRadius)} blocks.";
                return false;
            }
        }

        if (rest == 2)
        {
            x = values[radiusCount];
            z = values[radiusCount + 1];
        }
        return true;
    }

    /// <summary>
    /// <c>/tdiff render</c>: starts a top-down render of the world as built (<see cref="Debug.WorldRender"/>),
    /// stops it, or shows its progress.
    /// </summary>
    private TextCommandResult OnRender(TextCommandCallingArgs args)
    {
        Debug.WorldRender current = _mod.Render;
        string word = args.Parsers[0].IsMissing ? "" : ((string)args[0]).Trim().ToLowerInvariant();
        if (word == "") return TextCommandResult.Success(current?.Describe() ?? "No render yet. Start one with /tdiff render <size> [x z] [name].");
        if (word == "stop")
        {
            if (current == null || !current.Running) return TextCommandResult.Error("No render is running.");
            current.Stop();
            return TextCommandResult.Success($"Stopped render {current.Name}.");
        }

        if (!int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out int size) || size < 32
            || size > Debug.WorldRender.MaxSizeBlocks)
        {
            return TextCommandResult.Error(
                $"Usage: /tdiff render <size 32-{Debug.WorldRender.MaxSizeBlocks}> [x z] [name], or /tdiff render stop.");
        }
        if (current != null && current.Running)
            return TextCommandResult.Error($"A render is already running: {current.Describe()}. Stop it first with /tdiff render stop.");

        // The rest is "[x z] [name]" or "[name] [x z]": a name is whatever is not a number.
        var rest = new List<string>();
        for (int i = 1; i <= 3; i++) if (!args.Parsers[i].IsMissing) rest.Add(((string)args[i]).Trim());
        string given = null;
        if (rest.Count > 0 && !int.TryParse(rest[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            given = rest[0];
            rest.RemoveAt(0);
        }
        else if (rest.Count == 3)
        {
            given = rest[2];
            rest.RemoveAt(2);
        }
        int x, z;
        if (rest.Count == 2 && int.TryParse(rest[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
            && int.TryParse(rest[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out z))
        {
        }
        else if (rest.Count == 0)
        {
            BlockPos spawn = SpawnBlock();
            x = spawn?.X ?? _api.WorldManager.MapSizeX / 2;
            z = spawn?.Z ?? _api.WorldManager.MapSizeZ / 2;
        }
        else
        {
            return TextCommandResult.Error("Usage: /tdiff render <size> [x z] [name], or /tdiff render <size> <name> [x z].");
        }
        string name = given == null
            ? $"render-{x}-{z}-{size}"
            : string.Concat(given.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        if (name.Length == 0) return TextCommandResult.Error("The name must have letters, digits, - or _.");

        var job = new Debug.WorldRender(_api, _mod.BuiltSurface, name, x, z, size, vegetation: false);
        _mod.Render = job;
        job.Start();
        return TextCommandResult.Success($"Render {name} started: {job.Describe()}. Files go to {job.Directory}.");
    }

    /// <summary><c>/tdiff pregen stop</c>: stops the running job after its current tile and forgets it.</summary>
    private static TextCommandResult StopPregen(PregenerationController pregeneration)
    {
        TilePregenerator job = pregeneration.Current;
        if (job == null || !job.IsRunning)
        {
            pregeneration.Forget();
            return TextCommandResult.Success("No pregen is running.");
        }
        if (job.IsStopping) return TextCommandResult.Success($"Pregen is already stopping: {job.Describe()}.");

        string progress = job.Describe();
        job.Stop();
        pregeneration.Forget();
        return TextCommandResult.Success(
            $"Pregen stopping after the current tile: {progress}. Start it again with the same radius to resume.");
    }
}
