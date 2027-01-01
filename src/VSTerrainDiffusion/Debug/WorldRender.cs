using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;

namespace VSTerrainDiffusion.Debug;

/// <summary>
/// A top-down render of a square of the world as the game actually built it: every chunk column of the
/// square is generated through the game's own chunk loading and recorded into the
/// <see cref="BuiltSurfaceMap"/> as it finishes, and the square is then written as a PNG pyramid, one pixel
/// per block and every halving down to <see cref="SmallestLevelPixels"/>.
/// </summary>
/// <remarks>
/// <para>Started by <c>/tdiff render</c>. Requests are paced (<see cref="MaxOutstanding"/> chunk columns at a
/// time, nearest the centre first) from a server tick; each column is recorded on the main thread in its load
/// callback, while it is loaded. The same records feed the debug map's "built world" overlay, so the square
/// can be watched filling in there. Encoding runs on a worker thread once every column is in.</para>
/// <para>Files go to <c>&lt;data path&gt;/TerrainDiffusionRenders/&lt;name&gt;/</c>: <c>z1.png</c>,
/// <c>z2.png</c>, <c>z4.png</c>, ... (blocks per pixel) and <c>info.json</c>. Ground never sampled is magenta.
/// When done it logs <c>Render &lt;name&gt; finished: &lt;directory&gt;</c>, which scripts wait for.</para>
/// </remarks>
public sealed class WorldRender
{
    /// <summary>Largest square edge, blocks (the map holds at most <see cref="BuiltSurfaceMap.MaxChunks"/> chunk columns).</summary>
    public const int MaxSizeBlocks = 8192;

    /// <summary>Chunk columns requested and not yet loaded, at most.</summary>
    private const int MaxOutstanding = 48;

    /// <summary>Milliseconds between request ticks.</summary>
    private const int TickMillis = 250;

    /// <summary>The pyramid stops once a level is this many pixels across or fewer.</summary>
    private const int SmallestLevelPixels = 256;

    /// <summary>Seconds without any column finishing before outstanding requests are made again.</summary>
    private const double StallSeconds = 180.0;

    /// <summary>Seconds before a column reported loaded but not fully generated is asked for again.</summary>
    private const double RetrySeconds = 3.0;

    /// <summary>Edge of a chunk, blocks.</summary>
    private const int ChunkBlocks = GlobalConstants.ChunkSize;

    /// <summary>The server.</summary>
    private readonly ICoreServerAPI _api;

    /// <summary>Where the columns are recorded.</summary>
    private readonly BuiltSurfaceMap _map;

    /// <summary>West and north edges of the square, block X and Z.</summary>
    private readonly int _x0, _z0;

    /// <summary>Edge of the square, blocks.</summary>
    private readonly int _size;

    /// <summary>Whether vegetation is drawn instead of looked through.</summary>
    private readonly bool _vegetation;

    /// <summary>Chunk columns still to request, nearest the centre last (popped first).</summary>
    private readonly List<(int X, int Z)> _queue = new();

    /// <summary>Chunk columns requested and not yet recorded.</summary>
    private readonly HashSet<(int X, int Z)> _outstanding = new();

    /// <summary>Outstanding chunk columns that loaded before generation finished, and when to ask again.</summary>
    private readonly List<(int X, int Z, double Due)> _retry = new();

    /// <summary>All chunk columns of the square.</summary>
    private readonly int _total;

    /// <summary>Time since the render started.</summary>
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>Chunk columns recorded.</summary>
    private int _done;

    /// <summary>The request tick, while requesting.</summary>
    private long _tick;

    /// <summary>Clock reading when a column last finished.</summary>
    private double _lastProgress;

    /// <summary>Last tenth of the way logged.</summary>
    private int _loggedTenth;

    /// <summary>A render of the square of <paramref name="size"/> blocks centred on (x, z); call <see cref="Start"/>.</summary>
    /// <param name="api">The server.</param>
    /// <param name="map">Where columns are recorded and rendered from.</param>
    /// <param name="name">Folder name for the output.</param>
    /// <param name="centreX">Block X of the centre.</param>
    /// <param name="centreZ">Block Z of the centre.</param>
    /// <param name="size">Edge of the square, blocks (rounded up to whole chunks, at most <see cref="MaxSizeBlocks"/>).</param>
    /// <param name="vegetation">Draw vegetation instead of looking through it.</param>
    public WorldRender(ICoreServerAPI api, BuiltSurfaceMap map, string name, int centreX, int centreZ, int size, bool vegetation)
    {
        _api = api;
        _map = map;
        Name = name;
        int chunks = (Math.Clamp(size, ChunkBlocks, MaxSizeBlocks) + ChunkBlocks - 1) / ChunkBlocks;
        _size = chunks * ChunkBlocks;
        int cx0 = (int)Math.Floor((centreX - _size / 2.0) / ChunkBlocks), cz0 = (int)Math.Floor((centreZ - _size / 2.0) / ChunkBlocks);
        _x0 = cx0 * ChunkBlocks;
        _z0 = cz0 * ChunkBlocks;
        _vegetation = vegetation;
        Directory = Path.Combine(GamePaths.DataPath, "TerrainDiffusionRenders", name);

        for (int dz = 0; dz < chunks; dz++)
        for (int dx = 0; dx < chunks; dx++)
            _queue.Add((cx0 + dx, cz0 + dz));
        double mid = (chunks - 1) / 2.0;
        _queue.Sort((a, b) => Distance(b, cx0, cz0, mid).CompareTo(Distance(a, cx0, cz0, mid)));
        _total = _queue.Count;
    }

    /// <summary>The output folder's name.</summary>
    public string Name { get; }

    /// <summary>Where the files go.</summary>
    public string Directory { get; }

    /// <summary>Whether every column is recorded (the files may still be being written).</summary>
    public bool Sampled => _done == _total;

    /// <summary>Whether the files are written.</summary>
    public bool Finished { get; private set; }

    /// <summary>Whether the render is still requesting or writing.</summary>
    public bool Running => !Finished && (_tick != 0 || Sampled);

    /// <summary>Starts requesting chunk columns.</summary>
    public void Start()
    {
        _api.Logger.Notification("[{0}] Render {1}: {2} x {2} blocks from ({3}, {4}), {5} chunk columns.",
            DiffusionPaths.ModId, Name, _size, _x0, _z0, _total);
        _tick = _api.Event.RegisterGameTickListener(_ => Pump(), TickMillis);
    }

    /// <summary>Stops requesting; columns already asked for still load, and are recorded only by the map.</summary>
    public void Stop()
    {
        if (_tick != 0) _api.Event.UnregisterGameTickListener(_tick);
        _tick = 0;
        _queue.Clear();
        _outstanding.Clear();
        _retry.Clear();
    }

    /// <summary>One line on the render's progress.</summary>
    /// <returns>The line.</returns>
    public string Describe() =>
        Finished
            ? $"Render {Name} finished: {Directory}"
            : $"Render {Name}: {_done} of {_total} chunk columns ({100.0 * _done / _total:0.#}%), " +
              $"{_outstanding.Count} loading, {_clock.Elapsed.TotalSeconds:0} s" + (Sampled ? "; writing images" : "");

    /// <summary>Keeps <see cref="MaxOutstanding"/> requests in flight; asks again after a stall.</summary>
    private void Pump()
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (_outstanding.Count > 0 && now - _lastProgress > StallSeconds)
        {
            _api.Logger.Warning("[{0}] Render {1}: nothing finished for {2:0} s; asking again for {3} chunk columns.",
                DiffusionPaths.ModId, Name, StallSeconds, _outstanding.Count);
            foreach ((int x, int z) in _outstanding) Request(x, z);
            _lastProgress = now;
        }
        for (int i = _retry.Count - 1; i >= 0; i--)
        {
            if (_retry[i].Due > now) continue;
            Request(_retry[i].X, _retry[i].Z);
            _retry.RemoveAt(i);
        }
        while (_outstanding.Count < MaxOutstanding && _queue.Count > 0)
        {
            (int x, int z) = _queue[^1];
            _queue.RemoveAt(_queue.Count - 1);
            _outstanding.Add((x, z));
            Request(x, z);
        }
        if (_queue.Count == 0 && _outstanding.Count == 0 && _tick != 0)
        {
            _api.Event.UnregisterGameTickListener(_tick);
            _tick = 0;
        }
    }

    /// <summary>Asks the game to generate and load a chunk column, recording it when ready.</summary>
    private void Request(int chunkX, int chunkZ)
    {
        _api.WorldManager.LoadChunkColumnPriority(chunkX, chunkZ, new ChunkLoadOptions
        {
            KeepLoaded = false,
            OnLoaded = () => OnLoaded(chunkX, chunkZ),
        });
    }

    /// <summary>A requested column is ready: records it (once), and writes the files after the last.</summary>
    private void OnLoaded(int chunkX, int chunkZ)
    {
        if (!_outstanding.Contains((chunkX, chunkZ))) return;
        if (!_map.Record(chunkX, chunkZ, _vegetation))
        {
            // Loaded before its generation finished (or gone again): ask again in a moment.
            _retry.Add((chunkX, chunkZ, _clock.Elapsed.TotalSeconds + RetrySeconds));
            return;
        }
        _outstanding.Remove((chunkX, chunkZ));
        _done++;
        _lastProgress = _clock.Elapsed.TotalSeconds;

        int tenth = _done * 10 / _total;
        if (tenth > _loggedTenth && !Sampled)
        {
            _loggedTenth = tenth;
            _api.Logger.Notification("[{0}] {1}", DiffusionPaths.ModId, Describe());
        }
        if (Sampled) Task.Run(Write);
    }

    /// <summary>The pyramid and the summary; logs the finish line.</summary>
    private void Write()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            for (int zoom = 1; ; zoom *= 2)
            {
                int edge = _size / zoom;
                byte[] rgb = Opaque(_map.Render(_x0, _z0, edge, edge, zoom));
                PngWriter.WriteRgb(Path.Combine(Directory, $"z{zoom}.png"), rgb, edge, edge);
                if (edge <= SmallestLevelPixels || edge % 2 != 0) break;
            }
            File.WriteAllText(Path.Combine(Directory, "info.json"), Summary());
            Finished = true;
            _api.Logger.Notification("[{0}] Render {1} finished: {2}", DiffusionPaths.ModId, Name, Directory);
        }
        catch (Exception e)
        {
            _api.Logger.Error("[{0}] Render {1} failed: {2}", DiffusionPaths.ModId, Name, e);
        }
    }

    /// <summary>RGBA to RGB over magenta, so ground never sampled stands out.</summary>
    private static byte[] Opaque(byte[] rgba)
    {
        var rgb = new byte[rgba.Length / 4 * 3];
        for (int p = 0, q = 0; p < rgba.Length; p += 4, q += 3)
        {
            int a = rgba[p + 3];
            rgb[q] = (byte)((rgba[p] * a + 255 * (255 - a) + 127) / 255);
            rgb[q + 1] = (byte)((rgba[p + 1] * a + 127) / 255);
            rgb[q + 2] = (byte)((rgba[p + 2] * a + 255 * (255 - a) + 127) / 255);
        }
        return rgb;
    }

    /// <summary>The render's extent, time and what share of its columns each kind covers, as JSON.</summary>
    private string Summary()
    {
        double[] shares = _map.Shares(_x0, _z0, _size);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{{\n  \"name\": \"{Name}\",\n  \"x0\": {_x0},\n  \"z0\": {_z0},\n");
        text.Append(CultureInfo.InvariantCulture, $"  \"sizeBlocks\": {_size},\n  \"seed\": {WorldgenSeed.Of(_api)},\n");
        text.Append(CultureInfo.InvariantCulture, $"  \"seconds\": {_clock.Elapsed.TotalSeconds:0.0},\n  \"share\": {{");
        SurfaceKind[] kinds = Enum.GetValues<SurfaceKind>();
        for (int k = 0; k < kinds.Length; k++)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{(k == 0 ? "" : ",")}\n    \"{kinds[k].ToString().ToLowerInvariant()}\": {shares[(int)kinds[k]]:0.######}");
        }
        text.Append("\n  }\n}\n");
        return text.ToString();
    }

    /// <summary>Squared distance of a chunk column from the square's middle, in chunks.</summary>
    private static double Distance((int X, int Z) chunk, int cx0, int cz0, double mid) =>
        Math.Pow(chunk.X - cx0 - mid, 2) + Math.Pow(chunk.Z - cz0 - mid, 2);
}
