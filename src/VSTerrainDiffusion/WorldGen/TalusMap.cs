using System;
using System.Buffers;
using System.Collections.Generic;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Where talus lies around one chunk: for every column, how far along the apron of rockfall debris below
/// the nearest bare rock face it is, or nothing.
/// </summary>
/// <remarks>
/// <para><b>The model.</b> Rock weathers off a bare face (ground at or above the bare-slope threshold, see
/// <see cref="BareSlopeRule"/>), falls to its foot and runs out across the ground below. The map is built
/// in three steps, all on the model's own terrain (the tiles), never on blocks:</para>
/// <list type="number">
/// <item><b>Feet.</b> A face column is the foot of its face - the <em>talus apex</em> - when the steepest
/// way down from it leaves the face. At the brink of a cliff the steepest way down runs down the face, so
/// only the bottom edge qualifies.</item>
/// <item><b>Supply.</b> From each foot the steepest way <em>up</em> is followed while it stays on the
/// face; the rise is the height of rock above the foot that sheds debris onto it. A tall cliff feeds a
/// long apron and a lone steep knob a few blocks of scree, which keeps a slope that only just tips over
/// the threshold from spreading gravel down a whole hillside.</item>
/// <item><b>Runout.</b> Debris from a foot reaches a column when the column is no higher than the foot and
/// lies within the foot's <em>reach</em>: the face height over the tangent of the runout angle, which is
/// how far a line at that angle from the top of the face carries over level ground (the rockfall "energy
/// line"; Evans and Hungr's 27.5 degrees by default), capped at <see cref="TalusRule.LengthMeters"/>.
/// A column's <em>position</em> is its distance from the foot as a share of that reach - 0 at the foot,
/// 1 at the furthest a block gets - taken from whichever foot it lies furthest inside.</item>
/// </list>
/// <para>Only columns where debris comes to rest are talus: ground gentler than the angle of repose that is
/// not itself bare. Steeper ground that still holds soil (in humid climates the bare threshold is above
/// the repose angle) is where debris rolls on, and stays as it is.</para>
/// <para><b>Seams.</b> Every column's answer depends only on the terrain around it in world space, read
/// over a window wide enough to hold every foot that can reach it and the whole climb above that foot, so
/// two chunks always agree about a column both can see. The map also covers a ring of
/// <see cref="Ring"/> columns beyond the chunk, so boulders centred just over the edge are known.</para>
/// <para><b>Cost.</b> With the defaults at 10 m a block the window is about 220 columns square. Reading
/// it is the bulk of the work; columns are only classified (and their climate worked out) when something
/// asks, and most chunks have no face anywhere near and finish after the read.</para>
/// </remarks>
public sealed class TalusMap
{
    /// <summary>Columns beyond each edge of the chunk the map covers: the largest boulder's radius.</summary>
    public const int Ring = TalusBoulders.MaxRadius;

    /// <summary>The map's edge length, in columns.</summary>
    public const int Span = 32 + 2 * Ring;

    /// <summary>The longest reach searched, in blocks, whatever the length setting: bounds the window at fine scales.</summary>
    public const int MaxReachBlocks = 64;

    /// <summary>The longest climb up a face measured, in blocks.</summary>
    private const int MaxClimbBlocks = 64;

    /// <summary>
    /// The least share of a cell's slope its steepest neighbour is guaranteed to climb, cos 22.5 degrees:
    /// with eight directions the best one is never more than 22.5 degrees off the gradient. Bounds how far
    /// a climb can wander from its foot.
    /// </summary>
    private const float SteepestStepShare = 0.92f;

    /// <summary>Position per column, <see cref="Span"/> square; NaN where the column is not talus.</summary>
    private readonly float[] _position;

    /// <summary>A finished map.</summary>
    private TalusMap(float[] position) => _position = position;

    /// <summary>
    /// How far along its talus apron a column lies: 0 at the foot of the face, 1 at the furthest a falling
    /// block reaches; NaN when the column is not talus. <paramref name="lx"/> and <paramref name="lz"/> run
    /// from -<see cref="Ring"/> to 31 + <see cref="Ring"/>.
    /// </summary>
    /// <param name="lx">Column X relative to the chunk's west edge.</param>
    /// <param name="lz">Column Z relative to the chunk's north edge.</param>
    public float PositionAt(int lx, int lz) => _position[(lz + Ring) * Span + lx + Ring];

    /// <summary>
    /// Maps the talus around a chunk, or returns null when there is none (no bare face near enough to shed
    /// onto it), which is most chunks.
    /// </summary>
    /// <param name="provider">The world's terrain tiles.</param>
    /// <param name="chunkX">The chunk's X.</param>
    /// <param name="chunkZ">The chunk's Z.</param>
    /// <param name="talus">The talus rule.</param>
    /// <param name="bare">The bare-slope rule, which says where the faces are.</param>
    public static TalusMap Build(TerrainDiffusionProvider provider, int chunkX, int chunkZ, TalusRule talus, BareSlopeRule bare)
    {
        using var window = new Window(provider, chunkX, chunkZ, talus, bare);
        return window.Map();
    }

    /// <summary>
    /// The terrain read around one chunk, and the work done on it. Rasters are rented, so a window must be
    /// disposed.
    /// </summary>
    private sealed class Window : IDisposable
    {
        /// <summary>Neighbour offsets, X then Z, the four sides first.</summary>
        private static readonly int[] StepX = { 1, -1, 0, 0, 1, 1, -1, -1 };

        /// <inheritdoc cref="StepX"/>
        private static readonly int[] StepZ = { 0, 0, 1, -1, 1, -1, 1, -1 };

        /// <summary>Length of each step, in blocks.</summary>
        private static readonly float[] StepLength = { 1f, 1f, 1f, 1f, MathF.Sqrt(2f), MathF.Sqrt(2f), MathF.Sqrt(2f), MathF.Sqrt(2f) };

        /// <summary>Face classification states.</summary>
        private const sbyte Unknown = 0, Face = 1, NotFace = -1;

        private readonly TerrainDiffusionProvider _provider;
        private readonly TalusRule _talus;
        private readonly BareSlopeRule _bare;

        /// <summary>The chunk's west and north edges, world blocks.</summary>
        private readonly int _chunkX0, _chunkZ0;

        /// <summary>The window's north-west corner, world blocks.</summary>
        private readonly int _originX, _originZ;

        /// <summary>The window's edge length, columns.</summary>
        private readonly int _size;

        /// <summary>Columns beyond the map searched for feet: the reach, in blocks.</summary>
        private readonly int _reachBlocks;

        /// <summary>The longest climb from a foot, in blocks.</summary>
        private readonly int _climbBlocks;

        /// <summary>Horizontal metres per block.</summary>
        private readonly float _metersPerBlock;

        /// <summary>Face height, metres, at which a foot's reach meets the length cap: climbing further changes nothing.</summary>
        private readonly float _capHeight;

        /// <summary>The model's ground, metres, the window square.</summary>
        private readonly float[] _elevation;

        /// <summary>The model's slope, rise over run, the window square.</summary>
        private readonly float[] _slope;

        /// <summary>Whether each column is a bare face, worked out on first ask.</summary>
        private readonly sbyte[] _face;

        /// <summary>The tile last read, for climate lookups.</summary>
        private TerrainTile _tile;

        /// <summary>Reads the window around a chunk.</summary>
        public Window(TerrainDiffusionProvider provider, int chunkX, int chunkZ, TalusRule talus, BareSlopeRule bare)
        {
            _provider = provider;
            _talus = talus;
            _bare = bare;
            _metersPerBlock = provider.Settings.MetersPerBlock;

            _reachBlocks = Math.Min(MaxReachBlocks, (int)MathF.Ceiling(talus.LengthMeters / _metersPerBlock));
            _capHeight = _reachBlocks * _metersPerBlock * talus.RunoutTangent;

            // Every step of a climb rises at least this much, so a climb that reaches the cap height stays
            // within this many blocks of its foot.
            float leastRisePerBlock = SteepestStepShare * bare.LowestThreshold * _metersPerBlock;
            _climbBlocks = leastRisePerBlock > 0f
                ? Math.Min(MaxClimbBlocks, (int)MathF.Ceiling(_capHeight / leastRisePerBlock) + 1)
                : MaxClimbBlocks;

            // Map ring + every foot that can reach it + the climb above that foot + one for its neighbours.
            int margin = Ring + _reachBlocks + _climbBlocks + 1;
            _size = 32 + 2 * margin;
            _chunkX0 = chunkX * 32;
            _chunkZ0 = chunkZ * 32;
            _originX = _chunkX0 - margin;
            _originZ = _chunkZ0 - margin;

            int cells = _size * _size;
            _elevation = ArrayPool<float>.Shared.Rent(cells);
            _slope = ArrayPool<float>.Shared.Rent(cells);
            _face = ArrayPool<sbyte>.Shared.Rent(cells);
            Array.Clear(_face, 0, cells);
            Read();
        }

        /// <summary>Returns the rasters.</summary>
        public void Dispose()
        {
            ArrayPool<float>.Shared.Return(_elevation);
            ArrayPool<float>.Shared.Return(_slope);
            ArrayPool<sbyte>.Shared.Return(_face);
        }

        /// <summary>Copies the model's ground and slope out of the tiles, a row of a tile at a time.</summary>
        private void Read()
        {
            for (int wz = 0; wz < _size; wz++)
            {
                int blockZ = _originZ + wz;
                int wx = 0;
                while (wx < _size)
                {
                    int blockX = _originX + wx;
                    _provider.GetTileAt(blockX, blockZ, ref _tile);
                    int run = Math.Min(_size - wx, _tile.BlockX + _tile.Size - blockX);
                    int from = _tile.Index(blockX - _tile.BlockX, blockZ - _tile.BlockZ);
                    Array.Copy(_tile.ElevationMeters, from, _elevation, wz * _size + wx, run);
                    Array.Copy(_tile.Slope, from, _slope, wz * _size + wx, run);
                    wx += run;
                }
            }
        }

        /// <summary>Finds the feet, then places every map column on its apron.</summary>
        public TalusMap Map()
        {
            List<Foot> feet = FindFeet();
            if (feet.Count == 0) return null;

            var position = new float[Span * Span];
            bool any = false;
            int mapOrigin = _chunkX0 - Ring - _originX; // same in both axes
            for (int mz = 0; mz < Span; mz++)
            {
                for (int mx = 0; mx < Span; mx++)
                {
                    float at = PositionOf(mapOrigin + mx, mapOrigin + mz, feet);
                    position[mz * Span + mx] = at;
                    any |= !float.IsNaN(at);
                }
            }

            return any ? new TalusMap(position) : null;
        }

        /// <summary>A face's foot: where it is, how high, and how far its debris runs.</summary>
        private readonly record struct Foot(int X, int Z, float Elevation, float Reach, float ReachSquared);

        /// <summary>
        /// Every foot within reach of the map: face columns whose steepest way down leaves the face, with
        /// the height of face above them turned into a reach. Feet that shed less than a block are dropped.
        /// </summary>
        private List<Foot> FindFeet()
        {
            var feet = new List<Foot>();
            int lo = _climbBlocks + 1, hi = _size - _climbBlocks - 1;
            float minimumReach = 1f;

            for (int wz = lo; wz < hi; wz++)
            {
                for (int wx = lo; wx < hi; wx++)
                {
                    int cell = wz * _size + wx;
                    if (!IsFace(wx, wz)) continue;

                    int down = Steepest(wx, wz, descending: true);
                    if (down < 0 || IsFace(wx + StepX[down], wz + StepZ[down])) continue;

                    float rise = Climb(wx, wz);
                    float reach = MathF.Min(_reachBlocks, rise / _talus.RunoutTangent / _metersPerBlock);
                    if (reach < minimumReach) continue;

                    feet.Add(new Foot(wx, wz, _elevation[cell], reach, reach * reach));
                }
            }

            return feet;
        }

        /// <summary>
        /// The height of face above a foot, metres: the steepest way up, followed while it stays on the
        /// face, up to the height that already gives the longest reach.
        /// </summary>
        private float Climb(int footX, int footZ)
        {
            float foot = _elevation[footZ * _size + footX];
            float top = foot;
            int x = footX, z = footZ;

            for (int step = 0; step < _climbBlocks && top - foot < _capHeight; step++)
            {
                int up = Steepest(x, z, descending: false);
                if (up < 0) break;

                int nx = x + StepX[up], nz = z + StepZ[up];
                if (!IsFace(nx, nz)) break;

                x = nx;
                z = nz;
                top = _elevation[nz * _size + nx];
            }

            return top - foot;
        }

        /// <summary>
        /// The neighbour (index into <see cref="StepX"/>) the ground falls to most steeply, or rises to most
        /// steeply when <paramref name="descending"/> is false; -1 when there is none inside the window.
        /// </summary>
        private int Steepest(int wx, int wz, bool descending)
        {
            float here = _elevation[wz * _size + wx];
            int best = -1;
            float bestGrade = 0f;

            for (int k = 0; k < 8; k++)
            {
                int nx = wx + StepX[k], nz = wz + StepZ[k];
                if ((uint)nx >= (uint)_size || (uint)nz >= (uint)_size) continue;

                float change = _elevation[nz * _size + nx] - here;
                float grade = (descending ? -change : change) / StepLength[k];
                if (grade > bestGrade)
                {
                    bestGrade = grade;
                    best = k;
                }
            }

            return best;
        }

        /// <summary>
        /// Where a column lies on its apron (see <see cref="PositionAt"/>), or NaN when debris does not
        /// rest there or no foot reaches it.
        /// </summary>
        private float PositionOf(int wx, int wz, List<Foot> feet)
        {
            int cell = wz * _size + wx;
            float elevation = _elevation[cell];
            if (elevation <= 0f || _slope[cell] >= _talus.ReposeTangent || IsFace(wx, wz)) return float.NaN;

            float best = float.NaN;
            foreach (Foot foot in feet)
            {
                if (foot.Elevation < elevation) continue;

                int dx = wx - foot.X, dz = wz - foot.Z;
                float distanceSquared = dx * dx + dz * dz;
                if (distanceSquared > foot.ReachSquared) continue;

                float share = MathF.Sqrt(distanceSquared) / foot.Reach;
                if (!(share >= best)) best = share; // NaN compares false, so the first hit always lands
            }

            if (float.IsNaN(best) || IsPermanentIce(wx, wz)) return float.NaN;
            return best;
        }

        /// <summary>
        /// Whether a column is bare rock face: land at or above its climate's bare-slope threshold and not
        /// under glacier ice. Climate is only looked up where the slope alone does not decide.
        /// </summary>
        private bool IsFace(int wx, int wz)
        {
            int cell = wz * _size + wx;
            sbyte known = _face[cell];
            if (known != Unknown) return known == Face;

            bool face = false;
            float slope = _slope[cell];
            if (_elevation[cell] > 0f && slope >= _bare.LowestThreshold)
            {
                Bioclim climate = ClimateAt(wx, wz);
                face = !climate.IsPermanentIce && slope >= _bare.ThresholdFor(climate);
            }

            _face[cell] = face ? Face : NotFace;
            return face;
        }

        /// <summary>Whether a column lies under permanent ice, which gets glacier rather than talus.</summary>
        private bool IsPermanentIce(int wx, int wz) => ClimateAt(wx, wz).IsPermanentIce;

        /// <summary>A window column's climate, from its tile.</summary>
        private Bioclim ClimateAt(int wx, int wz)
        {
            int blockX = _originX + wx, blockZ = _originZ + wz;
            _provider.GetTileAt(blockX, blockZ, ref _tile);
            return _tile.ClimateAt(_tile.Index(blockX - _tile.BlockX, blockZ - _tile.BlockZ));
        }
    }
}
