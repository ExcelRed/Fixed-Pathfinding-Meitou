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
/// doesn't is closed for the rest of the trip, for the size it was found with and larger; when no other way is left the grid search crosses one again.
/// Those that are walls for sure are also kept for later trips (<see cref="DeadEnds"/>); such a one is looked at again when a route would cross it.
/// Written and read on the path threads.
/// </summary>
sealed class WayMemory(DeadEnds saved)
{
    /// <summary>What the search on this thread is for.</summary>
    sealed record Search(WayMemory Memory, NavmeshWalkability Nav, float Radius)
    {
        /// <summary>Where the last walk towards a place it could not reach ended.</summary>
        public Vector3? Short;
        public readonly List<(NavWorld World, Vector3 End, Vector3 To, List<(int Step, int Far)> Steps)> Finds = [];
    }

    [ThreadStatic] static Search? s_current;

    /// <summary>How far round the blocked place the ground is looked at.</summary>
    const float Around = 2500;

    /// <summary>The zones a trip may have loaded to look at saved dead ends, and the times one route is planned again because of them.</summary>
    const int MostZones = 24, MostLooks = 24;

    readonly Lock _lock = new();

    /// <summary>The steps closed for this trip, with the smallest radius each is closed for (<see cref="DeadEnds.Key"/>).</summary>
    readonly Dictionary<int, float> _closed = [];

    /// <summary>Saved steps looked at on this trip and found shut, with the radius and the map they were looked at with; null: not on the loaded map.</summary>
    readonly Dictionary<int, (float Radius, ZoneNavMesh? Mesh)> _looked = [];

    /// <summary>Steps along planned ways that were tested on the loaded map and are open, with the radius and the map.</summary>
    readonly Dictionary<int, (float Radius, ZoneNavMesh? Mesh)> _open = [];

    /// <summary>Steps at the edge of the loaded map that look shut from this side, until the rest of the ground there is loaded.</summary>
    readonly Dictionary<int, float> _seeming = [];

    /// <summary>The zones asked for so far, and those still waited for.</summary>
    readonly HashSet<ZoneCoordinate> _asked = [], _waited = [];

    ushort[]? _from, _map;
    float _mapRadius;
    int _changes, _mapChanges = -1;

    /// <summary>Counts the finds of newly closed ground.</summary>
    public int Version { get; private set; }

    /// <summary>A road led into a dead end: the rest of the trip goes over open ground.</summary>
    public volatile bool OffRoads;

    bool Saves => Options.SavesDeadEnds;

    /// <summary>
    /// Runs a search for a walker of this radius with what is known. <paramref name="shortOf"/>: where it ended when it could not get to where it was
    /// headed on the detailed map.
    /// </summary>
    public PathResult? Use(NavmeshWalkability nav, float radius, Func<PathResult?> search, out Vector3? shortOf)
    {
        var before = s_current;
        var mine = s_current = new Search(this, nav, radius);
        try
        {
            var found = search();
            shortOf = mine.Short;
            s_current = null;
            if (Saves)
                foreach (var f in mine.Finds) saved.Save(nav, f.World, f.End, f.To, radius, f.Steps, road: found?.RoadWaypoints is not null);
            return found;
        }
        finally { s_current = before; }
    }

    /// <summary>Whether a dead end found on an earlier trip shuts this road.</summary>
    public bool ShutsRoad(NavmeshWalkability nav, IReadOnlyList<RoadWaypoint> road, float radius)
    {
        if (!Saves) return false;

        var missing = new List<ZoneCoordinate>();
        bool shut = saved.ShutsRoad(nav, road, 0, radius, missing);
        AskFor(missing);
        return shut;
    }

    /// <summary>The zones to load so that saved dead ends can be looked at.</summary>
    public ZoneCoordinate[] Waited { get { lock (_lock) return [.. _waited]; } }

    /// <summary>Whether the zones waited for are all loaded now, so the way is worth planning again. True only once.</summary>
    public bool Arrived(NavWorld world)
    {
        lock (_lock)
        {
            if (_waited.Count == 0 || !_waited.All(world.Contains)) return false;

            _waited.Clear();
            foreach (var step in _looked.Where(l => l.Value.Mesh is null).Select(l => l.Key).ToList()) _looked.Remove(step);
            _changes++;
            return true;
        }
    }

    /// <summary>Forgets what only seemed shut where all of the ground is loaded by now.</summary>
    void Settle(NavmeshWalkability nav)
    {
        lock (_lock)
        {
            if (_seeming.Count == 0) return;

            foreach (int step in _seeming.Keys.Where(s => DeadEnds.Loaded(nav, s)).ToList())
            {
                _seeming.Remove(step);
                _changes++;
            }
        }
    }

    void AskFor(List<ZoneCoordinate> zones)
    {
        lock (_lock)
            foreach (var zone in zones)
                if (_asked.Count < MostZones && _asked.Add(zone)) _waited.Add(zone);
    }

    /// <summary>Whether a path over the terrain grid crosses a step known to be closed for this radius.</summary>
    public bool Crosses(IReadOnlyList<Vector3> path, float radius)
    {
        lock (_lock)
            return Steps(path).Any(s => _closed.TryGetValue(s, out float least) && least <= radius || _looked.ContainsKey(s) && saved.Shuts(s, radius));
    }

    /// <summary>The steps of the grid along a path, as the game's own line check takes them.</summary>
    static IEnumerable<int> Steps(IReadOnlyList<Vector3> path)
    {
        for (int i = 1; i < path.Count; i++)
        {
            var (a, b) = (path[i - 1], path[i]);
            int x = CoarseRoute.CellOf(a.X), z = CoarseRoute.CellOf(a.Z);
            int samples = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z)) / (CoarseRoute.Cell * 0.5f)));
            for (int s = 1; s <= samples; s++)
            {
                var p = Vector3.Lerp(a, b, s / (float)samples);
                int nx = CoarseRoute.CellOf(p.X), nz = CoarseRoute.CellOf(p.Z);
                int k = Array.IndexOf(CoarseRoute.Directions, (nx - x, nz - z));
                if (k >= 0) yield return DeadEnds.Key(z * CoarseRoute.Side + x, k);
                (x, z) = (nx, nz);
            }
        }
    }

    /// <summary>The grid with the closed steps barred: this trip's, and the saved ones already looked at.</summary>
    ushort[] Apply(ushort[] map, float radius)
    {
        lock (_lock)
        {
            if (_closed.Count == 0 && _looked.Count == 0 && _seeming.Count == 0) return map;
            if (ReferenceEquals(_from, map) && _map is not null && _mapRadius == radius && _mapChanges == _changes) return _map;

            var own = (ushort[])map.Clone();
            foreach (var (step, least) in _closed)
                if (least <= radius) Bar(own, step);
            foreach (var (step, least) in _seeming)
                if (least <= radius) Bar(own, step);
            foreach (int step in _looked.Keys)
                if (saved.Shuts(step, radius)) Bar(own, step);
            (_from, _map, _mapRadius, _mapChanges) = (map, own, radius, _changes);
            return own;
        }

        static void Bar(ushort[] map, int step)
        {
            int cell = step / 4, k = step % 4;
            map[cell] |= (ushort)(1 << k);
            map[DeadEnds.Next(cell, k)] |= (ushort)(1 << (k + 4));
        }
    }

    /// <summary>
    /// Looks at the saved dead ends a route crosses that this trip has not looked at yet, with the others of the same zones. Those still there, or not
    /// on the loaded map, are closed from now on. False: there are none, the route stands.
    /// </summary>
    bool LookAlong(NavmeshWalkability nav, List<Vector3> route, float radius)
    {
        var steps = new HashSet<int>();
        foreach (int step in Steps(route))
            if (saved.Shuts(step, radius) && !Looked(step) && !steps.Contains(step)) steps.UnionWith(saved.InZoneOf(step, radius));
        if (steps.Count == 0) return false;

        var missing = new List<ZoneCoordinate>();
        foreach (int step in steps)
        {
            if (Looked(step)) continue;

            var found = saved.Look(nav, step, radius, missing);
            lock (_lock)
            {
                if (found != DeadEnds.Found.Open) _looked[step] = (radius, found == DeadEnds.Found.Unknown ? null : DeadEnds.MeshOf(nav, step));
                else
                {
                    // Open now, so what this trip took over from it is too.
                    _looked.Remove(step);
                    _closed.Remove(step);
                }

                _changes++;
            }
        }

        AskFor(missing);
        return true;

        // A zone built anew since has to be looked at again; one unloaded since has not.
        bool Looked(int step)
        {
            lock (_lock)
                if (!_looked.TryGetValue(step, out var l) || l.Radius != radius) return false;
                else if (l.Mesh is null ? !DeadEnds.Loaded(nav, step) : DeadEnds.MeshOf(nav, step) is not { } now || ReferenceEquals(now, l.Mesh)) return true;

            return false;
        }
    }

    /// <summary>
    /// Tests the steps a way over the grid takes against the detailed map, as far as that is loaded, and closes those with a wall between, with the rest
    /// of the wall: the grid knows nothing of it, and would lead a group that has just come round it straight back. True: it crosses a closed one.
    /// </summary>
    public bool Shut(NavmeshWalkability nav, IReadOnlyList<Vector3> way, float radius, out bool found)
    {
        const int most = 1500;
        bool crosses = found = false;
        int tests = 0;
        foreach (int step in Steps(way))
        {
            if (!DeadEnds.EndsLoaded(nav, step)) continue;
            if (!Closed(step))
            {
                if (!Test(step)) continue;

                found = true;
                var walls = new Queue<int>([step]);
                while (walls.TryDequeue(out int wall) && tests < most)
                    foreach (int near in DeadEnds.Near(wall))
                        if (!Closed(near) && DeadEnds.EndsLoaded(nav, near) && Test(near)) walls.Enqueue(near);
            }

            crosses = true;
        }

        return crosses;

        bool Closed(int step)
        {
            lock (_lock)
                return _closed.TryGetValue(step, out float least) && least <= radius || _looked.ContainsKey(step) && saved.Shuts(step, radius)
                    || _seeming.TryGetValue(step, out least) && least <= radius;
        }

        bool Test(int step)
        {
            if (!DeadEnds.Loaded(nav, step))
            {
                tests++;
                if (!DeadEnds.SeemsShut(nav, step, radius)) return false;

                lock (_lock)
                {
                    _seeming[step] = radius;
                    _changes++;
                }

                return true;
            }

            var mesh = DeadEnds.MeshOf(nav, step);
            lock (_lock)
                if (_open.TryGetValue(step, out var o) && o.Radius >= radius && ReferenceEquals(o.Mesh, mesh)) return false;

            tests++;
            bool shut = saved.Test(nav, step, radius, Saves) == DeadEnds.Found.Blocked;
            lock (_lock)
            {
                if (!shut) _open[step] = (radius, mesh);
                else if (Saves) _looked[step] = (radius, mesh);
                else _closed[step] = radius;
                if (shut) _changes++;
            }

            return shut;
        }
    }

    /// <summary>The way to <paramref name="to"/> ended at <paramref name="end"/>: closes the steps between reached and unreached ground there.</summary>
    void Learn(NavmeshWalkability nav, NavWorld world, Vector3 end, Vector3 to, Search search)
    {
        var steps = new List<(int Step, int Far)>();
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
                        if (Reached(x, z) is { } a && Reached(nx, nz) is { } b && a != b)
                            steps.Add((DeadEnds.Key(z * CoarseRoute.Side + x, k), a ? nz * CoarseRoute.Side + nx : z * CoarseRoute.Side + x));
                    }

            search.Finds.Add((world, end, to, steps));
        }
        else
        {
            // The search gave up before it had seen all the ground: only the way straight on from the nearest point is known not to lead there. Not saved.
            var way = new Vector2(to.X - end.X, to.Z - end.Z);
            var on = new Vector2(end.X, end.Z) + Vector2.Normalize(way) * MathF.Min(way.Length(), CoarseRoute.Cell);
            int cx = CoarseRoute.CellOf(end.X), cz = CoarseRoute.CellOf(end.Z);
            int k = Array.IndexOf(CoarseRoute.Directions, (CoarseRoute.CellOf(on.X) - cx, CoarseRoute.CellOf(on.Y) - cz));
            if (k >= 0) steps.Add((DeadEnds.Key(cz * CoarseRoute.Side + cx, k), 0));
        }

        lock (_lock)
        {
            bool added = false;
            foreach (var (step, _) in steps)
            {
                if (_closed.TryGetValue(step, out float least) && least <= search.Radius) continue;

                added = true;
                _closed[step] = search.Radius;
            }

            if (!added) return;

            Version++;
            _changes++;
        }
    }

    /// <summary>The game's walk to the reachable point nearest a place: where it doesn't get there, that is remembered.</summary>
    [HarmonyPatch(typeof(NavmeshWalkability), nameof(NavmeshWalkability.Toward), typeof(NavQuery), typeof(Vector3), typeof(Vector3), typeof(NavAgent))]
    public static class TowardPatch
    {
        static void Postfix(NavmeshWalkability __instance, NavQuery query, Vector3 to, PathResult __result)
        {
            if (s_current is not { } search || !__result.Found || __result.Points.Count == 0) return;

            var end = __result.Points[^1];
            if (Vector2.Distance(new(end.X, end.Z), new(to.X, to.Z)) <= NavQuery.GoalSnap) return;

            search.Short = end;
            search.Memory.Learn(__instance, query.World, end, to, search);
        }
    }

    /// <summary>The search over the terrain grid as the game runs it, with the remembered steps closed.</summary>
    [HarmonyPatch(typeof(CoarseRoute), nameof(CoarseRoute.Find), typeof(Vector3), typeof(Vector3), typeof(WaterCost), typeof(Func<Vector3, bool>))]
    public static class GridPatch
    {
        static bool Prefix(CoarseRoute __instance, Vector3 from, Vector3 to, WaterCost water, Func<Vector3, bool>? shut, ref List<Vector3> __result)
        {
            if (s_current is not { } search) return true;

            var memory = search.Memory;
            var grid = __instance.CurrentGrid;
            int gx = CoarseRoute.CellOf(to.X), gz = CoarseRoute.CellOf(to.Z);
            int start = DeadEnds.CellFor(search.Nav, from, search.Radius), goal = DeadEnds.CellFor(search.Nav, to, search.Radius);
            (gx, gz) = (goal % CoarseRoute.Side, goal / CoarseRoute.Side);
            var cells = shut is null ? null : new CoarseRoute.ShutCells(shut, __instance._terrain);
            memory.Settle(search.Nav);
            for (int look = 0; ; look++)
            {
                // The saved dead ends are left out of the first plan; only those it runs into are looked at.
                var map = memory.Apply(grid.Cells, search.Radius);
                __result = grid.Components[start] == grid.Components[goal]
                    ? __instance.Find(map, start, goal, gx, gz, from, to, water, true, cells)
                    : [];
                if (__result.Count == 0) __result = __instance.Find(map, start, goal, gx, gz, from, to, water, false, cells);
                if (look >= MostLooks) return false;
                if (memory.Saves && memory.LookAlong(search.Nav, __result, search.Radius)) continue;

                memory.Shut(search.Nav, __result, search.Radius, out bool more);
                if (!more) return false;
            }
        }
    }
}
