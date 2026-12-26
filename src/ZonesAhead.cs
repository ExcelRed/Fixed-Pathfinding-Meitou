using System.Numerics;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;

namespace GroupPathfinding;

/// <summary>
/// Keeps the ground the ghosts walk on the detailed map. The game loads zones by its own rules; this asks for those the way of each group's front leads
/// through as far as its ghosts may go, besides. Only the map for walking is loaded: no towns or people.
/// </summary>
static class ZonesAhead
{
    /// <summary>The least way ahead (units) whose zones are asked for: the farthest the ghosts can be set to go, so a zone is ready before they need it.</summary>
    const float Least = 4000;

    /// <summary>The way beyond the ghosts' reach whose zones are asked for: a detailed stretch ends short of ground that is not loaded.</summary>
    const float Past = 2 * NavmeshWalkability.HandoverStep;

    const float SampleStep = 100;

    /// <summary>Ticks between two looks.</summary>
    const int LookTicks = 10;

    static volatile ZoneCoordinate[] s_wanted = [];

    /// <summary>Works out the zones for the fronts' ways; the host reads them on its own thread.</summary>
    public static void Look(World world, IEnumerable<(Vector3 At, Vector3[] Path, int Cursor, float Reach)> fronts, IEnumerable<ZoneCoordinate> others)
    {
        if (world.Tick % LookTicks != 0) return;

        var zones = new HashSet<ZoneCoordinate>();
        foreach (var (at, path, cursor, reach) in fronts) Along(at, path, cursor, MathF.Max(Least, reach) + Past, zones);
        zones.UnionWith(others);
        s_wanted = [.. zones];
    }

    /// <summary>
    /// Adds the zones within <paramref name="length"/> units along the path from <paramref name="at"/> on, with those its detailed part needs beside it:
    /// that part ends where a zone nearby is not loaded.
    /// </summary>
    public static void Along(Vector3 at, Vector3[] path, int cursor, float length, HashSet<ZoneCoordinate> into)
    {
        for (int i = cursor; i < path.Length && length > 0; i++)
        {
            float leg = Vector2.Distance(new(at.X, at.Z), new(path[i].X, path[i].Z)), walked = MathF.Min(leg, length);
            for (float d = 0; ; d = MathF.Min(d + SampleStep, walked))
            {
                var p = Vector3.Lerp(at, path[i], d / MathF.Max(leg, 1e-3f));
                for (int dz = -1; dz <= 1; dz += 2)
                    for (int dx = -1; dx <= 1; dx += 2)
                        if (WorldLayout.ZoneOf(p.X + dx * NavmeshWalkability.HandoverMargin, p.Z + dz * NavmeshWalkability.HandoverMargin) is { IsInsideGrid: true } zone)
                            into.Add(zone);
                if (d >= walked) break;
            }

            length -= leg;
            at = path[i];
        }
    }

    [HarmonyPatch(typeof(NavmeshWalkability), nameof(NavmeshWalkability.RouteZones))]
    public static class RouteZonesPatch
    {
        static void Postfix(ref IEnumerable<ZoneCoordinate> __result)
        {
            var wanted = s_wanted;
            if (wanted.Length > 0) __result = __result.Concat(wanted);
        }
    }

    // ---- Roads

    /// <summary>How far along a road the game plans in detail at once; the route check needs more when it looks farther.</summary>
    const float RoadStretch = NavmeshWalkability.RoadHandover;

    /// <summary>What this thread's search may plan; 0: the game's own.</summary>
    [ThreadStatic] static float s_road;

    /// <summary>The detailed stretch of a road trip that a check <paramref name="reach"/> units ahead needs, with some to walk before the next is asked for.</summary>
    public static float RoadFor(float reach) => Parts.Roads.Works ? Math.Clamp(reach + 1000, RoadStretch, 5000) : RoadStretch;

    public static T WithRoad<T>(float stretch, Func<T> search)
    {
        float before = s_road;
        s_road = stretch;
        try { return search(); }
        finally { s_road = before; }
    }

    static float Whole() => MathF.Max(s_road, RoadStretch);
    static float Half() => Whole() * 0.5f;

    [HarmonyPatch]
    public static class RoadPatch
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods() =>
        [
            AccessTools.Method(typeof(NavmeshWalkability), nameof(NavmeshWalkability.WalkRoadWaypoints)),
            AccessTools.Method(typeof(NavmeshWalkability), nameof(NavmeshWalkability.TryPartialRoadStep)),
        ];

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            foreach (var c in code)
            {
                if (c.opcode == OpCodes.Ldc_R4 && c.operand is RoadStretch or RoadStretch * 0.5f)
                {
                    string name = c.operand is RoadStretch ? nameof(Whole) : nameof(Half);
                    (c.opcode, c.operand) = (OpCodes.Call, AccessTools.Method(typeof(ZonesAhead), name));
                }

                yield return c;
            }
        }
    }
}
