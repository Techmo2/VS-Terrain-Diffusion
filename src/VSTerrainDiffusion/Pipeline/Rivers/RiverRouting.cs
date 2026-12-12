using System;
using System.Linq;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// What the rivers base model's rivers are routed on (the world setting "River routing",
/// <c>terraindiffusionRiverControlRouting</c>): the conditioning lab's routed river modes
/// (terrain-diffusion <c>inference/stream_field.py</c>, <c>SOURCES</c>).
/// <list type="bullet">
/// <item><see cref="Draft"/>: the draft, the bare base model's first sampling step, decoded. The
/// world keeps the layout the model drew and has its own valleys carved as rivers. It costs a third
/// base call and a second decoder pass per tile, and the draft is decoded well around what is
/// generated, so the first tiles of an area are slow. The lab's best (2026-12-05).</item>
/// <item><see cref="CoarseMap"/>: the coarse map, roughened with noise as rough as each coarse
/// cell's relief (<see cref="CoarseRoutingTerrain"/>). No model runs for the rivers, so tiles cost
/// what they cost without them; the rivers follow the coarse map's valleys between its 7.7 km
/// cells and the noise's within them, so the adapter carves valleys the model did not plan.</item>
/// </list>
/// </summary>
public sealed class RiverRouting
{
    /// <summary>Rivers routed on the draft.</summary>
    public static readonly RiverRouting Draft = new("draft", usesDraft: true, identity: "draft");

    /// <summary>Rivers routed on the roughened coarse map.</summary>
    public static readonly RiverRouting CoarseMap = new("coarse", usesDraft: false, identity: CoarseRoutingTerrain.Identity);

    /// <summary>Every routing, in the order the world setting lists them.</summary>
    private static readonly RiverRouting[] All = { Draft, CoarseMap };

    /// <summary>What a world gets without the setting.</summary>
    public static RiverRouting Default => Draft;

    /// <summary>The setting's codes, in order.</summary>
    public static string[] AllCodes => All.Select(routing => routing.Code).ToArray();

    private RiverRouting(string code, bool usesDraft, string identity)
    {
        Code = code;
        UsesDraft = usesDraft;
        Identity = identity;
    }

    /// <summary>The world setting's value.</summary>
    public string Code { get; }

    /// <summary>Whether the rivers are routed on the draft, which then has to be generated.</summary>
    public bool UsesDraft { get; }

    /// <summary>What the routing does to the terrain, for the tile database's fingerprint.</summary>
    public string Identity { get; }

    /// <summary>The routing with a code, or null if none has it.</summary>
    public static RiverRouting TryByCode(string code) => All.FirstOrDefault(routing => routing.Code == code);

    /// <summary>The routing with a code.</summary>
    /// <exception cref="ArgumentException">No routing has it.</exception>
    public static RiverRouting ByCode(string code) => TryByCode(code)
        ?? throw new ArgumentException($"\"{code}\" is not a river routing: one of {string.Join(", ", AllCodes)}");

    /// <inheritdoc />
    public override string ToString() => Code;
}
