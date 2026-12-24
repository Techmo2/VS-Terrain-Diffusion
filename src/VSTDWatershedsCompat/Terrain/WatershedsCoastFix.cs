using System;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;

namespace VSTDWatershedsCompat.Terrain;

/// <summary>
/// Keeps Algernon's Watersheds (7.0.6) from dropping streams that drain into the sea.
///
/// <para><b>Fault.</b> <c>GenerateCurvePoints</c> stores the curve in <c>CurvePoints</c> only on return. Meanwhile
/// meandering traces the coastline at the mouth (<c>EnsureDrainCoastline</c>), seeding its direction from
/// <c>TryHeadingTangent</c>, which reads <c>CurvePoints</c>: still null. It throws; Watersheds logs "Failed to build
/// ... stream map; falling back to no influence", retries three times and drops the stream (no channel, water or
/// valley). Affects every stream whose mouth may migrate along the coast, common here since every river reaches the
/// sea.</para>
///
/// <para><b>Fix.</b> While <c>CurvePoints</c> is null the heading comes from the base Bézier curve
/// (<c>originalBezierPoints</c>, the course before meandering, mouth first). Otherwise Watersheds' code runs
/// unchanged. With neither curve the answer is "no heading", which Watersheds handles by skipping that
/// coastline.</para>
/// </summary>
internal static class WatershedsCoastFix
{
    /// <summary>The Harmony instance id, kept apart from this mod's other patches.</summary>
    private const string HarmonyId = WatershedsCompatModSystem.ModId + ".watersheds-coast";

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
        if (!api.ModLoader.IsModEnabled(WatershedsCompatModSystem.WatershedsModId)) return;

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
                                   WatershedsCompatModSystem.ModId, coordinateName, e.Message);
            }
        }

        if (patched > 0)
        {
            api.Logger.Notification("[{0}] Watersheds' streams that drain into the sea are no longer dropped while " +
                                    "their mouths are traced ({1} stream map kinds).", WatershedsCompatModSystem.ModId, patched);
        }
        else
        {
            api.Logger.Notification("[{0}] Watersheds' stream heading has changed shape; left as it is.",
                                    WatershedsCompatModSystem.ModId);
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
