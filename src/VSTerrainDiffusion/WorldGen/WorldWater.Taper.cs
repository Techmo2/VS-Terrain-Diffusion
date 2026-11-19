using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Valleys;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Tapering: a river changes size gradually along its course, never in one step.
/// </summary>
public sealed partial class WorldWater
{
    /// <summary>
    /// Most a channel's width changes per block along the river: one block, so each bank turns aside
    /// at about 27° where the river widens.
    /// </summary>
    private const double WidthTaper = 1.0;

    /// <summary>Most a channel's centreline depth changes per block along the river.</summary>
    private const double DepthTaper = 0.25;

    /// <summary>
    /// Widest a lake on a river counts as, in widths of the river's own channel: a river opens out into a
    /// lake of about its size, and only by a short mouth into a broad one.
    /// </summary>
    private const double LakeWidths = 1.5;

    private sealed partial class BoxBuild
    {
        /// <summary>
        /// The channel sizes of a box's river cells: neighbouring cells taper against the same cells along
        /// their river.
        /// </summary>
        /// <remarks>
        /// <para>A river's size comes from the water through each cell alone: a valley stream's is one size
        /// everywhere (how much a long valley has gathered cannot be known from one box, and a river that does
        /// not vary cannot narrow), a trunk's follows the coarse discharge. So the size jumps where a stream
        /// meets a trunk, where a trunk begins, and where trunks join. A channel drawn from one size to the next
        /// over a single block shows the larger one's round end as a circle in its banks and bed.</para>
        /// <para>The taper widens a cell to within <see cref="WidthTaper"/> blocks per block of every cell
        /// along its river, and deepens it to within <see cref="DepthTaper"/>: the narrower river opens
        /// out evenly into the wider. It never narrows a cell (but for a river's head, <see cref="HeadDistance"/>),
        /// so no river carries less than its water needs, and the speed follows by continuity
        /// (<see cref="ChannelSize.Resized"/>).</para>
        /// <para>"Along its river" is the main stem (<see cref="BoxNetwork.MainInflow"/>): upstream through the
        /// largest inflow, downstream while the cell stays that inflow. A tributary does not open out to
        /// the river it joins, but the river widens evenly below and above the confluence. The walk stays
        /// within the box, like every other river measure, so each chunk tapers a cell the same.</para>
        /// <para>A lake on the river counts as a channel as wide as the lake (<see cref="Reference"/>), so a
        /// river opens out into it and narrows out of it evenly instead of meeting a round shore head on.
        /// Channels are drawn through lakes too: the lake keeps its own bed and water, and only the land
        /// the taper reaches past its shore is cut.</para>
        /// </remarks>
        private sealed class ChannelTaper
        {
            /// <summary>The box being built.</summary>
            private readonly BoxBuild _build;

            /// <summary>Each cell's own size, before tapering, once worked out.</summary>
            private readonly Dictionary<int, ChannelSize> _sizes = new();

            /// <summary>Each cell's size to taper towards (<see cref="Reference"/>), once worked out.</summary>
            private readonly Dictionary<int, ChannelSize> _references = new();

            /// <summary>Widest and deepest a channel is drawn, blocks.</summary>
            private readonly double _maxWidth, _maxDepth;

            /// <summary>The cells trunks enter the box by from its neighbours: no river begins there.</summary>
            private readonly HashSet<int> _entries = new();

            /// <summary>Tapers the rivers of one box.</summary>
            /// <param name="build">The box being built.</param>
            public ChannelTaper(BoxBuild build)
            {
                _build = build;
                _maxWidth = RiverGeometry.MaxWidthBlocks;
                _maxDepth = RiverGeometry.MaxDepthBlocks;
                foreach (Passage passage in build._rivers.Passages)
                {
                    if (passage.KnownSide >= 0 && passage.Cells.Length > 0) _entries.Add(passage.Cells[0]);
                }
            }

            /// <summary>
            /// A cell's own channel size, from the water through it alone. A trunk carries the coarse discharge,
            /// which only grows downstream. A valley stream carries the drainage a stream starts at, at typical
            /// runoff: one size everywhere, and a dry bed where the cell's own climate would not fill it.
            /// </summary>
            /// <param name="cell">The cell, row-major within the box.</param>
            /// <returns>The size.</returns>
            public ChannelSize Raw(int cell)
            {
                if (_sizes.TryGetValue(cell, out ChannelSize size)) return size;
                WorldWater o = _build._owner;
                BoxRivers rivers = _build._rivers;
                bool trunk = rivers.Kind[cell] == RiverKind.Trunk;
                double drainage = trunk ? rivers.Discharge[cell] : o._streamCells;
                double q = RiverGeometry.DischargeM3s(drainage * RiverGeometry.TypicalRunoffMm, o._settings);
                size = RiverGeometry.Size(q, o._settings, o._riverWidth, o._humanScale);
                if (!trunk && RiverGeometry.IsDry(RiverGeometry.DischargeM3s(drainage * _build._input.Runoff[cell], o._settings)))
                {
                    size = size with { Dry = true, Speed = 0.0 };
                }
                _sizes[cell] = size;
                return size;
            }

            /// <summary>
            /// A river cell's channel, widened and deepened to taper evenly into every larger channel along
            /// its river (see the class remarks).
            /// </summary>
            /// <param name="cell">The cell, row-major within the box.</param>
            /// <returns>The tapered size.</returns>
            public ChannelSize Tapered(int cell)
            {
                BoxNetwork net = _build._net;
                ChannelSize own = Reference(cell);
                if (own.Dry) return own;
                double width = own.WidthBlocks, depth = own.DepthBlocks;

                // Downstream, while this river is the main inflow of the next cell.
                double along = 0.0;
                for (int at = cell; !Settled(along, width, depth);)
                {
                    int next = net.Downstream(at);
                    if (next < 0 || net.MainInflow(next) != at) break;
                    along += StepLength(at, next);
                    Widen(Reference(next), along, ref width, ref depth);
                    at = next;
                }

                // Upstream, along the main stem.
                along = 0.0;
                for (int at = cell; !Settled(along, width, depth);)
                {
                    int inflow = net.MainInflow(at);
                    if (inflow < 0) break;
                    along += StepLength(inflow, at);
                    Widen(Reference(inflow), along, ref width, ref depth);
                    at = inflow;
                }

                // A river that begins in this box begins as a stream, however much water the coarse order gives it
                ChannelSize stream = StreamSize();
                double fromHead = HeadDistance(cell, (width - stream.WidthBlocks) / HeadWidthTaper);
                if (fromHead >= 0.0)
                {
                    width = Math.Min(width, stream.WidthBlocks + HeadWidthTaper * fromHead);
                    depth = Math.Min(depth, stream.DepthBlocks + HeadDepthTaper * fromHead);
                }

                return own.Resized(width, Math.Max(1, (int)Math.Round(depth)));
            }

            /// <summary>The one size every valley stream is drawn at.</summary>
            private ChannelSize StreamSize()
            {
                WorldWater o = _build._owner;
                double q = RiverGeometry.DischargeM3s(o._streamCells * RiverGeometry.TypicalRunoffMm, o._settings);
                return RiverGeometry.Size(q, o._settings, o._riverWidth, o._humanScale);
            }

            /// <summary>
            /// How far a cell lies below the head of its river, blocks along the main stem, where the river
            /// begins in the box within <paramref name="within"/> blocks; −1 otherwise (a trunk comes in from the
            /// next box there, or the head is further up than matters).
            /// </summary>
            /// <remarks>
            /// A trunk's size is the coarse order's, and a box can be promised a large discharge with no trunk
            /// entering it (the trunks above it left by another way). Its trunk then starts inside the box, on
            /// its stem or at the head of a cut, and drawn at its full size from the first cell it would be a
            /// wide river with a round end, coming from nothing. So below its head a river is held to a
            /// stream's size plus what grows with the distance from the head: it opens out as a wedge. This is
            /// the one place the taper narrows a channel. Valley streams are that size anyway.
            /// </remarks>
            private double HeadDistance(int cell, double within)
            {
                BoxNetwork net = _build._net;
                double along = 0.0;
                for (int at = cell; along <= within;)
                {
                    int inflow = net.MainInflow(at);
                    if (inflow < 0) return _entries.Contains(at) ? -1.0 : along;
                    along += StepLength(inflow, at);
                    at = inflow;
                }
                return -1.0;
            }

            /// <summary>Most a river widens and deepens per block along it below its head: gentler than
            /// elsewhere (<see cref="WidthTaper"/>), so a large river opens out over a few hundred blocks.</summary>
            private const double HeadWidthTaper = 0.25, HeadDepthTaper = 0.04;

            /// <summary>
            /// The size a cell's neighbours along the river taper towards: its own, or under a lake as wide
            /// as the lake across the river's path there, twice the distance to the nearer shore, so the
            /// channel stays on the lake where the path runs near one shore. At most
            /// <see cref="LakeWidths"/> of its own width.
            /// </summary>
            private ChannelSize Reference(int cell)
            {
                if (_references.TryGetValue(cell, out ChannelSize size)) return size;
                size = Raw(cell);
                if (!size.Dry && _build.LakeAcross(cell) is var across and > 0)
                {
                    double lake = Math.Min(_maxWidth, Math.Min(LakeWidths * size.WidthBlocks, 2 * across + 1));
                    if (lake > size.WidthBlocks) size = size.Resized(lake, size.DepthBlocks);
                }
                _references[cell] = size;
                return size;
            }

            /// <summary>
            /// Whether no cell this far along can widen or deepen the channel any further: even the widest
            /// and deepest would taper to less than it is.
            /// </summary>
            private bool Settled(double along, double width, double depth) =>
                _maxWidth - WidthTaper * along <= width && _maxDepth - DepthTaper * along <= depth;

            /// <summary>Widens and deepens a channel to taper into another one this far along the river.</summary>
            private static void Widen(in ChannelSize other, double along, ref double width, ref double depth)
            {
                if (other.Dry) return;
                width = Math.Max(width, other.WidthBlocks - WidthTaper * along);
                depth = Math.Max(depth, other.DepthBlocks - DepthTaper * along);
            }

            /// <summary>Blocks between two neighbouring cells' centres: 1, or √2 on a diagonal.</summary>
            private double StepLength(int from, int to)
            {
                int size = _build._size;
                return from / size != to / size && from % size != to % size ? Math.Sqrt(2.0) : 1.0;
            }
        }
    }
}
