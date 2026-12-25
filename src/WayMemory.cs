using System.Numerics;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Navigation;

namespace GroupPathfinding;

/// <summary>
/// What a group has found out on its trip about ways that don't lead on. The game plans long trips over a coarse terrain grid that knows no walls or
/// cliffs, and forgets a dead end as soon as it has turned back from it. Here each step of that grid between ground the group reaches and ground it
/// doesn't is closed for the rest of the trip; when no other way is left the grid search crosses one again.
/// Written and read on the path threads.
/// </summary>
sealed class WayMemory
{
    [ThreadStatic] static WayMemory? s_current;

    /// <summary>How far round the blocked place the ground is looked at.</summary>
    const float Around = 2500;

    readonly Lock _lock = new();

    /// <summary>The closed steps of each cell, as the grid's own bits.</summary>
    readonly Dictionary<int, byte> _closed = [];
    ushort[]? _from, _map;

    /// <summary>Counts the finds of newly closed ground.</summary>
    public int Version { get; private set; }

    /// <summary>A road led into a dead end: the rest of the trip goes over open ground.</summary>
    public volatile bool OffRoads;

    public T Use<T>(Func<T> search)
    {
        var before = s_current;
        s_current = this;
        try { return search(); }
        finally { s_current = before; }
    }

    /// <summary>The grid with the closed steps barred.</summary>
    ushort[] Apply(ushort[] map)
    {
        lock (_lock)
        {
            if (_closed.Count == 0) return map;
            if (ReferenceEquals(_from, map) && _map is not null) return _map;

            var own = (ushort[])map.Clone();
            foreach (var (cell, steps) in _closed) own[cell] |= steps;
            (_from, _map) = (map, own);
            return own;
        }
    }

    /// <summary>The way to <paramref name="to"/> ended at <paramref name="end"/>: closes the steps between reached and unreached ground there.</summary>
    void Learn(NavmeshWalkability nav, NavWorld world, Vector3 end, Vector3 to)
    {
        var steps = new List<(int Cell, int K, int Next)>();
        if (NavQuery.LastSearchExhaustive)
        {
            var ground = NavQuery.LastSearchReachedRanges();
            int x0 = CoarseRoute.CellOf(MathF.Min(end.X, to.X) - Around), x1 = CoarseRoute.CellOf(MathF.Max(end.X, to.X) + Around);
            int z0 = CoarseRoute.CellOf(MathF.Min(end.Z, to.Z) - Around), z1 = CoarseRoute.CellOf(MathF.Max(end.Z, to.Z) + Around);
            var reached = new Dictionary<int, bool?>();
            bool? Reached(int x, int z)
            {
                int cell = z * CoarseRoute.Side + x;
                if (reached.TryGetValue(cell, out var known)) return known;

                var c = CoarseRoute.Centre(x, z);
                bool? found = null;
                if (world.Contains(WorldLayout.ZoneOf(c.X, c.Y)))
                {
                    var at = new Vector3(c.X, MathF.Max(nav._ground(c.X, c.Y), WorldWater.Height), c.Y);
                    if (world.TryFindPolygon(at, CoarseRoute.Cell / 2, out var face, out _)) found = NavKeyRange.Contains(ground, face.Key);
                }

                return reached[cell] = found;
            }

            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    for (int k = 0; k < 4; k++)
                    {
                        var (dx, dz) = CoarseRoute.Directions[k];
                        int nx = x + dx, nz = z + dz;
                        if (nx < 0 || nz < 0 || nx >= CoarseRoute.Side || nz >= CoarseRoute.Side) continue;
                        if (Reached(x, z) is { } a && Reached(nx, nz) is { } b && a != b) steps.Add((z * CoarseRoute.Side + x, k, nz * CoarseRoute.Side + nx));
                    }
        }
        else
        {
            // The search gave up before it had seen all the ground: only the way straight on from the nearest point is known not to lead there.
            var way = new Vector2(to.X - end.X, to.Z - end.Z);
            var on = new Vector2(end.X, end.Z) + Vector2.Normalize(way) * MathF.Min(way.Length(), CoarseRoute.Cell);
            int cx = CoarseRoute.CellOf(end.X), cz = CoarseRoute.CellOf(end.Z);
            int gx = CoarseRoute.CellOf(on.X), gz = CoarseRoute.CellOf(on.Y);
            for (int k = 0; k < 4; k++)
            {
                var (dx, dz) = CoarseRoute.Directions[k];
                if ((cx + dx, cz + dz) == (gx, gz)) steps.Add((cz * CoarseRoute.Side + cx, k, gz * CoarseRoute.Side + gx));
                if ((gx + dx, gz + dz) == (cx, cz)) steps.Add((gz * CoarseRoute.Side + gx, k, cz * CoarseRoute.Side + cx));
            }
        }

        lock (_lock)
        {
            bool added = false;
            foreach (var (cell, k, next) in steps)
            {
                byte before = _closed.GetValueOrDefault(cell), after = (byte)(before | 1 << k);
                if (before == after) continue;

                added = true;
                _closed[cell] = after;
                _closed[next] = (byte)(_closed.GetValueOrDefault(next) | 1 << (k + 4));
            }

            if (!added) return;

            Version++;
            _map = null;
        }
    }

    /// <summary>The game's walk to the reachable point nearest a place: where it doesn't get there, that is remembered.</summary>
    [HarmonyPatch(typeof(NavmeshWalkability), nameof(NavmeshWalkability.Toward), typeof(NavQuery), typeof(Vector3), typeof(Vector3), typeof(NavAgent))]
    public static class TowardPatch
    {
        static void Postfix(NavmeshWalkability __instance, NavQuery query, Vector3 to, PathResult __result)
        {
            if (s_current is not { } memory || !__result.Found || __result.Points.Count == 0) return;

            var end = __result.Points[^1];
            if (Vector2.Distance(new(end.X, end.Z), new(to.X, to.Z)) > NavQuery.GoalSnap) memory.Learn(__instance, query.World, end, to);
        }
    }

    /// <summary>The search over the terrain grid as the game runs it, with the remembered steps closed.</summary>
    [HarmonyPatch(typeof(CoarseRoute), nameof(CoarseRoute.Find), typeof(Vector3), typeof(Vector3), typeof(WaterCost), typeof(Func<Vector3, bool>))]
    public static class GridPatch
    {
        static bool Prefix(CoarseRoute __instance, Vector3 from, Vector3 to, WaterCost water, Func<Vector3, bool>? shut, ref List<Vector3> __result)
        {
            if (s_current is not { Version: > 0 } memory) return true;

            var grid = __instance.CurrentGrid;
            var map = memory.Apply(grid.Cells);
            int gx = CoarseRoute.CellOf(to.X), gz = CoarseRoute.CellOf(to.Z);
            int start = CoarseRoute.CellOf(from.Z) * CoarseRoute.Side + CoarseRoute.CellOf(from.X), goal = gz * CoarseRoute.Side + gx;
            var cells = shut is null ? null : new CoarseRoute.ShutCells(shut, __instance._terrain);

            __result = grid.Components[start] == grid.Components[goal]
                ? __instance.Find(map, start, goal, gx, gz, from, to, water, true, cells)
                : [];
            if (__result.Count == 0) __result = __instance.Find(map, start, goal, gx, gz, from, to, water, false, cells);
            return false;
        }
    }
}
