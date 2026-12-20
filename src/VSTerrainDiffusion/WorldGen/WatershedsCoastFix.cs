using System;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Keeps Algernon's Watersheds (7.0.6) from dropping streams that drain into the sea.
///
/// <para><b>The fault.</b> A stream map's curve is built in <c>GenerateCurvePoints</c> and stored in
/// <c>CurvePoints</c> when that returns. On the way, its meandering asks for the coastline at the
/// stream's mouth (<c>EnsureDrainCoastline</c>), and tracing that coast seeds its direction from the
/// stream's heading, <c>TryHeadingTangent</c>, which reads <c>CurvePoints</c>: still null on that first
/// pass. It throws, Watersheds logs "Failed to build ... stream map; falling back to no influence", retries
/// the work three times, and the stream is left out: no channel, no water, no valley in the model's
/// terrain. It happens wherever a stream reaches the sea at a mouth that may migrate along the coast,
/// which this mod's worlds, with every river reaching the sea, have plenty of (seen in every headless test
/// world, 2026-12-19).</para>
///
/// <para><b>The fix.</b> While <c>CurvePoints</c> is not there yet, the heading is taken the same way from
/// the curve being meandered, the stream's base Bézier curve (<c>originalBezierPoints</c>, the same
/// course before meandering, mouth first). Once <c>CurvePoints</c> exists Watersheds' own code runs
/// unchanged. Should neither curve exist, the answer is "no heading", which Watersheds already handles by
/// leaving that coastline out.</para>
/// </summary>
internal static class WatershedsCoastFix
{
    /// <summary>The Harmony instance id, kept apart from this mod's other patches.</summary>
    private const string HarmonyId = DiffusionPaths.ModId + ".watersheds-coast";

    /// <summary>The generic stream map holding the faulty method.</summary>
    private const string StreamMapTypeName = "Watersheds.WorldGen.StreamSystems.StreamMapping.StreamMapBase`1";

    /// <summary>Its chunk coordinate structs: one stream map instantiation each, each patched separately.</summary>
    private static readonly string[] CoordinateTypeNames =
    {
        "Watersheds.WorldGen.Coordinates.SmallChunkMapCoordinate",
        "Watersheds.WorldGen.Coordinates.LargeChunkMapCoordinate",
        "Watersheds.WorldGen.Coordinates.MassiveChunkMapCoordinate"
    };

    /// <summary>Watersheds' own look-ahead along the curve for the heading: up to 8 points from the mouth.</summary>
    private const int HeadingPoints = 8;

    /// <summary>The patches, while installed.</summary>
    private static Harmony _harmony;

    /// <summary>
    /// Patches the stream maps' heading. Does nothing without Watersheds; safe to call again, for the next world.
    /// </summary>
    /// <param name="api">The server, for Watersheds' presence and the log.</param>
    public static void Install(ICoreAPI api)
    {
        Uninstall();
        if (!api.ModLoader.IsModEnabled(WatershedsCompat.WatershedsModId)) return;

        _harmony = new Harmony(HarmonyId);
        Type streamMap = AccessTools.TypeByName(StreamMapTypeName);
        int patched = 0;
        foreach (string coordinateName in CoordinateTypeNames)
        {
            Type coordinate = AccessTools.TypeByName(coordinateName);
            if (streamMap == null || coordinate == null) continue;
            try
            {
                Type closed = streamMap.MakeGenericType(coordinate);
                MethodInfo heading = AccessTools.Method(closed, "TryHeadingTangent");
                if (heading == null || AccessTools.Property(closed, "CurvePoints") == null
                    || AccessTools.Field(closed, "originalBezierPoints") == null)
                {
                    continue;
                }
                _harmony.Patch(heading, prefix: new HarmonyMethod(typeof(WatershedsCoastFix), nameof(BeforeHeadingTangent)));
                patched++;
            }
            catch (Exception e)
            {
                api.Logger.Warning("[{0}] Could not patch Watersheds' stream heading for {1}: {2}",
                                   DiffusionPaths.ModId, coordinateName, e.Message);
            }
        }

        if (patched > 0)
        {
            api.Logger.Notification("[{0}] Watersheds' streams that drain into the sea are no longer dropped while " +
                                    "their mouths are traced ({1} stream map kinds).", DiffusionPaths.ModId, patched);
        }
        else
        {
            api.Logger.Notification("[{0}] Watersheds' stream heading has changed shape; left as it is.",
                                    DiffusionPaths.ModId);
        }
    }

    /// <summary>Removes the patches. Safe to call when nothing is installed.</summary>
    public static void Uninstall()
    {
        _harmony?.UnpatchAll(HarmonyId);
        _harmony = null;
    }

    /// <summary>
    /// Runs before <c>TryHeadingTangent</c>: lets it run when its curve exists, and otherwise answers from
    /// the base curve with its own formula (the direction from the mouth to the point 8 along, turned a
    /// quarter, so along the coast). Rare: once per stream mouth traced, so read by reflection.
    /// </summary>
    /// <returns>Whether Watersheds' own method should run.</returns>
    private static bool BeforeHeadingTangent(object __instance, ref Vector2 tangent, ref bool __result)
    {
        if (Traverse.Create(__instance).Property("CurvePoints").GetValue() is Vector2[] { Length: >= 2 }) return true;

        var basis = Traverse.Create(__instance).Field("originalBezierPoints").GetValue() as Vector2[];
        tangent = Vector2.Zero;
        __result = false;
        if (basis is not { Length: >= 2 }) return false;

        Vector2 heading = basis[Math.Min(HeadingPoints, basis.Length - 1)] - basis[0];
        if (heading.LengthSquared() < 1e-6f) return false;

        heading = Vector2.Normalize(heading);
        tangent = new Vector2(-heading.Y, heading.X);
        __result = true;
        return false;
    }
}
