using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;

namespace GroupPathfinding;

/// <summary>One request's work on a path thread. Holds copies only, never the world's live state.</summary>
abstract class Plan
{
    public required NavmeshWalkability Nav { get; init; }
    public required Needs Needs { get; init; }

    /// <summary>The character's path when the request was sent, to tell whether its answer was taken.</summary>
    public required Vector3[]? Before { get; init; }

    /// <summary>Set by the path thread before its answer: the answer is a new route for the whole group.</summary>
    public volatile bool Leads;

    /// <summary>Set by the path thread before its answer: nothing leads this member to the goal, so it goes as near as it can by itself.</summary>
    public volatile bool Alone;

    /// <summary>The path; null: the game's own search answers.</summary>
    public abstract PathResult? Run(PathRequest r);

    /// <summary>The member's way by itself when it can't join the others: its own route, or the nearest it can get.</summary>
    protected PathResult? ByItself(PathRequest r)
    {
        Alone = true;
        var own = NavAdapter.AgentFor(r.Radius, r.Water, r.RoadPreference);
        if (Nav.FindPath(r.From, r.To, own) is { Found: true } solo) return solo;

        var near = new NavQuery(Nav.World, Nav.Doors).FindPathToward(r.From, r.To, own);
        return near.Found ? Nav.FromWalker(r.From, near) : null;
    }

    internal static bool Meets(Vector3 a, Vector3 b) => Vector2.DistanceSquared(new(a.X, a.Z), new(b.X, b.Z)) <= 1 && MathF.Abs(a.Y - b.Y) < 20;
}

/// <summary>What a route must suit: the members' sizes (largest first), the slowest member's water costs, the closed buildings and the known snags.</summary>
sealed record Needs(float[] Radii, WaterCost Water, IReadOnlySet<string> Barred, Snag[] Snags, WayMemory Memory)
{
    /// <summary>
    /// A route for the largest member that has one; the larger ones then go along it as far as they can. A route through a building that keeps a member
    /// out is swapped for one round it when there is one.
    /// </summary>
    /// <remarks>
    /// A search that runs into a dead end is made again with it remembered, so the group turns before it walks in; and it stays remembered.
    /// </remarks>
    /// <param name="current">The route the group is on, when nothing blocks it: another is only taken for a real gain. Null: any.</param>
    /// <param name="stretch">Only the next stretch of a route: the largest member has to get there, else the whole way is asked for.</param>
    public PathResult? Route(NavmeshWalkability nav, PathRequest r, bool roads, PathResult? current = null, bool stretch = false)
    {
        PathResult? found = null;
        float size = 0;
        foreach (float radius in stretch ? Radii.Take(1) : Radii)
        {
            if (Planned(nav, r, roads, radius, out bool deadEnd) is not { } route) continue;
            // For the largest even a way that only goes on into the unknown, unless a smaller member has a better one.
            if (found is null || !deadEnd) (found, size) = (route, radius);
            if (!deadEnd) break;
        }

        if (found is null) return null;

        found = Refine(nav, found, NavAdapter.AgentFor(size, Water, 0));
        return current is not null && Parts.Loyalty.Works ? Loyalty.Choose(nav, this, current, found, size) : found;
    }

    /// <summary>The route for one size, planned again round each dead end it runs into. <paramref name="deadEnd"/>: the last one still ends in one.</summary>
    PathResult? Planned(NavmeshWalkability nav, PathRequest r, bool roads, float radius, out bool deadEnd)
    {
        PathResult? found = null;
        deadEnd = false;
        for (int k = 0; k < 4; k++)
        {
            int known = Memory.Version;
            Vector3? shortOf = null;
            var next = ZonesAhead.WithRoad(GroupRoutes.RoadStretch(nav),
                () => Memory.Use(nav, radius, () => Search(nav, r, roads && !Memory.OffRoads, Memory.OffRoads ? 0 : r.RoadPreference, radius), out shortOf));
            if (next is null) break;

            found = next;
            deadEnd = shortOf is { } end && next.IsProvisional && Plan.Meets(next.Points[Math.Max(0, next.Exact - 1)], end);
            // A road known to be shut from an earlier trip.
            if (!Memory.OffRoads && r.RoadWaypoints is null && next.RoadWaypoints is { } road && Memory.ShutsRoad(nav, road, radius))
            {
                Memory.OffRoads = true;
                continue;
            }

            if (Memory.Version == known || !next.IsProvisional) break;
            if (next.RoadWaypoints is not null) Memory.OffRoads = true;
        }

        return found;
    }

    PathResult? Search(NavmeshWalkability nav, PathRequest r, bool roads, float roadPreference, float radius)
    {
        var agent = NavAdapter.AgentFor(radius, Water, roadPreference);
        var found = roads && r.RoadWaypoints is { } stops
            ? nav.ContinueRoad(r.From, r.To, stops, r.RoadStartIndex, r.RoadExitChecked, agent)
            : nav.FindPath(r.From, r.To, agent);
        return found is { Found: true, IsDeadEnd: false } ? found : null;
    }

    /// <summary>
    /// The path with its detailed part led round snags and closed buildings. Where no way round all snags exists, round those that stop the next
    /// largest member too; as it was where there is none either.
    /// </summary>
    public PathResult Refine(NavmeshWalkability nav, PathResult path, NavAgent agent)
    {
        if (Snags.Length == 0 && Barred.Count == 0) return path;

        int exact = Math.Min(path.Exact, path.Points.Count);
        if (exact < 2) return path;

        // Both when a way round both exists, else round the buildings, else round the snags.
        int before = -1;
        foreach (float size in Radii.Prepend(float.MaxValue))
        {
            Snag[] snags = [.. Snags.Where(s => s.Radius <= size)];
            if (snags.Length == before) continue;

            before = snags.Length;
            if (Round(nav, path, exact, agent, snags, buildings: true) is { } both) return both;
            if (snags.Length > 0 && Barred.Count > 0 && Round(nav, path, exact, agent, snags, buildings: false) is { } round) return round;
        }

        return Round(nav, path, exact, agent, [], buildings: true) ?? path;
    }

    /// <summary>Whether the detailed part of a path goes through a spot that stops a walker of this radius.</summary>
    public bool Stopped(PathResult path, float radius)
    {
        int exact = Math.Min(path.Exact, path.Points.Count);
        return Snags.Any(s => s.Radius <= radius && Passes(path.Points, exact, s.At, MathF.Max(radius, 6) + 4));
    }

    /// <summary>
    /// The path led round what is asked for: <paramref name="path"/> itself when nothing of it is in the way, null when there is no way round.
    /// </summary>
    PathResult? Round(NavmeshWalkability nav, PathResult path, int exact, NavAgent agent, Snag[] snags, bool buildings)
    {
        var (from, to) = (path.Points[0], path.Points[exact - 1]);
        float body = MathF.Max(agent.Radius, 6);
        var rules = new SearchRules { SnagReach = body };

        // A building the trip starts or ends in stays open.
        var open = new[] { nav.InteriorNear(from, 5), nav.InteriorNear(to, 5) };
        var points = path.Points;
        int count = exact;
        for (int k = 0; k < 6; k++)
        {
            int known = rules.Buildings.Count;
            if (buildings) AddBarred(nav, points, count, open, rules.Buildings);
            bool entered = rules.Buildings.Count > known;

            bool snagged = snags.Any(s => Passes(points, count, s.At, body + 4));
            if (!entered && !snagged) return k == 0 ? path : Joined(path, points, exact);

            // The narrow place round a snag can be one long polygon, its crossings farther from the spot than a body.
            if (snagged && rules.Snags.Count == 0) rules.Snags.AddRange(snags.Select(s => s.At));
            else if (snagged && rules.SnagReach >= WideReach) return null;
            else if (snagged) rules.SnagReach = MathF.Min(WideReach, rules.SnagReach * 3);

            var query = new NavQuery(nav.World, nav.Doors);
            var round = rules.Run(() => nav.Exact(query, from, to, agent));
            if (!round.Found || !Plan.Meets(round.Points[^1], to)) return null;

            (points, count) = (round.Points, round.Points.Count);
        }

        return null;
    }

    const float WideReach = 60;

    static PathResult Joined(PathResult old, IReadOnlyList<Vector3> head, int exact)
    {
        Vector3[] points = [.. head, .. old.Points.Skip(exact)];
        // Its road stops all count as reached at the end of the new part.
        return old with
        {
            Points = points,
            Exact = old.Exact >= old.Points.Count ? int.MaxValue : head.Count,
            RoadStopCursors = old.RoadStopCursors is { } stops ? [.. stops.Select(_ => head.Count - 2)] : null,
        };
    }

    internal static bool Passes(IReadOnlyList<Vector3> points, int count, Vector3 spot, float reach)
    {
        for (int i = 1; i < count; i++)
            if (Trunk.SegmentDistance(new(spot.X, spot.Z), new(points[i - 1].X, points[i - 1].Z), new(points[i].X, points[i].Z), out float t) <= reach
                && MathF.Abs(float.Lerp(points[i - 1].Y, points[i].Y, t) - spot.Y) < 40)
                return true;

        return false;
    }

    void AddBarred(NavmeshWalkability nav, IReadOnlyList<Vector3> points, int count, string?[] open, HashSet<string> into)
    {
        if (Barred.Count == 0) return;

        for (int i = 1; i < count; i++)
        {
            float length = Vector3.Distance(points[i - 1], points[i]);
            for (float d = 0; d <= length; d += 10)
                if (nav.InteriorNear(Vector3.Lerp(points[i - 1], points[i], length > 0 ? d / length : 0), 5) is { } inside
                    && Barred.Contains(inside) && !open.Contains(inside))
                    into.Add(inside);
        }
    }
}

/// <summary>A spot that stops walkers of this radius and larger though the map has a way there, and the zone's map it was found on.</summary>
sealed record Snag(Vector3 At, float Radius, ZoneNavMesh? Mesh);

/// <summary>The leader's search: a new route, or the next stretch of the one it is on.</summary>
sealed class LeadPlan : Plan
{
    /// <summary>The path to lead round the known snags instead of searching for a new one; null: search.</summary>
    public PathResult? Round { get; init; }

    /// <summary>The route the group is on, when it is planned again though nothing blocks it; null: any new one is taken.</summary>
    public PathResult? Current { get; init; }

    /// <summary>With a stretch: the rough part of the way it is on; null: it has none, or it is a road.</summary>
    public Vector3[]? Rough { get; init; }

    /// <summary>Whether this asks for a stretch of the way only: a point of it out of reach says nothing of the goal.</summary>
    public bool Stretch { get; init; }

    /// <summary>Where the other members stand.</summary>
    public required Vector3[] Others { get; init; }

    public override PathResult? Run(PathRequest r)
    {
        Leads = true;
        if (Round is { } path)
        {
            // From where it stands, not where the old path began.
            var refined = Needs.Refine(Nav, path, NavAdapter.AgentFor(Needs.Radii[0], Needs.Water, 0));
            if (!Needs.Stopped(refined, Needs.Radii[0])) return refined;

            // No way round it to the same place: another route may do without that place.
            return Needs.Route(Nav, r, roads: true) ?? refined;
        }

        // The rough way past the stretch asked for runs into a wall on the map by now: the whole way is asked for next, instead of walking up to it.
        if (Rough is { } rough && Needs.Memory.Shut(Nav, rough, Needs.Radii[0], out _))
        {
            Leads = false;
            return PathResult.NotFound;
        }

        if (Needs.Route(Nav, r, roads: true, Current, Stretch) is { } route) return route;

        // No way from here. When another member has one, this one is cut off and another leads; when none has, the game's own answer stands.
        Leads = false;
        if (Stretch) return null;

        var agent = NavAdapter.AgentFor(Needs.Radii[^1], Needs.Water, 0);
        foreach (var other in Others)
            if (Nav.FindPath(other, r.To, agent) is { Found: true, IsDeadEnd: false }) return ByItself(r);

        return null;
    }
}

/// <summary>
/// A follower's way onto the shared route and off its last turn to its own spot. When there is no way onto the route the member is truly cut off:
/// the group gets a new route from where it stands.
/// </summary>
sealed class FollowPlan : Plan
{
    public required Trunk Trunk { get; init; }

    /// <summary>
    /// Whether a new route found from here is for the whole group. Not right after another such route: two parts of a group on either side of a door
    /// that shut would each send the other round in turn. Such a member takes its own way.
    /// </summary>
    public bool MayLead { get; init; }

    /// <summary>How many route points to pass over when joining: the last tries to get onto it here were stopped.</summary>
    public int Skip { get; init; }

    /// <summary>Spots that stopped this member before, on ways it does not try again.</summary>
    public Vector3[] Avoid { get; init; } = [];

    /// <summary>The way it is on, kept when it still can't get onto the shared route; null: it needs a new one then.</summary>
    public PathResult? Otherwise { get; init; }

    /// <summary>Set by the path thread before its answer: the answer is a way of its own, not along the shared route.</summary>
    public volatile bool Own;

    public override PathResult? Run(PathRequest r)
    {
        // The group's costs, not the member's own: a better or worse swimmer keeps to the same side of a river as the rest.
        var agent = NavAdapter.AgentFor(r.Radius, Needs.Water, 0);
        var query = new NavQuery(Nav.World, Nav.Doors);
        PathResult? best = null;
        float shortest = float.MaxValue;
        foreach (var (leg, on, distance) in Trunk.NearestLegs(r.From, 4))
        {
            // One that already joins it nearby is not improved on by a leg far off.
            if (best is not null && distance > 600) break;
            if (Join(query, agent, r, Math.Min(leg + Skip, Trunk.Points.Length - 1), on, distance) is not { } path || GivenUp(path, r)) continue;

            float length = Trunk.Length(path.Points);
            if (length < shortest) (best, shortest) = (path, length);
        }

        if (best is not null) return best;
        if (FarJoin(query, agent, r) is { } far && !GivenUp(far, r)) return far;
        if (Otherwise is not null)
        {
            Own = true;
            return Otherwise;
        }

        if (Needs.Route(Nav, r, roads: false) is { } route)
        {
            Leads = MayLead && !GivenUp(route, r);
            Own = !Leads;
            return route;
        }

        return ByItself(r);
    }

    /// <summary>Whether a way goes through a spot that stopped this member before. The walker may still stand a body's radius from one.</summary>
    bool GivenUp(PathResult path, PathRequest r)
    {
        int exact = Math.Min(path.Exact, path.Points.Count);
        return Avoid.Any(spot => Needs.Passes(path.Points, exact, spot, r.Radius * 0.8f));
    }

    /// <summary>
    /// Whether a way keeps to the leg it joins: nowhere much farther from it than the member stands now or its own spot lies. One past the other side
    /// of a wall or lake does not.
    /// </summary>
    static bool Beside(IReadOnlyList<Vector3> way, Vector3 on, Vector3 target, float distance)
    {
        float most = distance + 60;
        foreach (var p in way)
            if (Trunk.SegmentDistance(new(p.X, p.Z), new(on.X, on.Z), new(target.X, target.Z), out _) > most) return false;

        return true;
    }

    /// <summary>The shortest walk to any part of the route's detailed stretch, however far round, then along it.</summary>
    PathResult? FarJoin(NavQuery query, NavAgent agent, PathRequest r)
    {
        int end = Math.Min(Trunk.Exact, Trunk.Points.Length) - 1;
        PathResult? best = null;
        int joins = 0;
        float shortest = float.MaxValue;
        for (int k = 0, before = -1; k < FarTries && end > 0; k++)
        {
            int leg = end * k / (FarTries - 1);
            if (leg == before) continue;

            before = leg;
            var target = leg == Trunk.Points.Length - 1 ? r.To : Trunk.Points[leg];
            var way = Nav.Exact(query, r.From, target, agent);
            if (!way.Found || !Meets(way.Points[^1], target)) continue;

            float length = Trunk.Length(way.Points);
            if (length < shortest) (best, shortest, joins) = (way, length, leg);
        }

        return best is null ? null : Along(query, agent, r, [.. best.Points], joins);
    }

    const int FarTries = 6;

    PathResult? Join(NavQuery query, NavAgent agent, PathRequest r, int leg, Vector3 on, float distance)
    {
        var points = Trunk.Points;
        int last = points.Length - 1;

        // Everything ahead is still the rough guess: follow it from here; its detailed part comes with the leader's next stretch.
        if (leg >= Trunk.Exact) return new PathResult([r.From, .. points[leg..last], r.To]) { Exact = 1 };

        var target = leg == last ? r.To : points[leg];
        var way = Nav.Exact(query, r.From, target, agent);
        List<Vector3> joined;
        if (way.Found && Meets(way.Points[^1], target) && Beside(way.Points, on, target, distance))
            joined = [.. way.Points];
        else
        {
            // Something stands between it and that point: walk to the route first, then along it.
            var step = Nav.Exact(query, r.From, on, agent);
            if (!step.Found || !Meets(step.Points[^1], on) || Trunk.Length(step.Points) > distance * 3 + 200) return null;

            var rest = Nav.Exact(query, step.Points[^1], target, agent);
            if (!rest.Found || !Meets(rest.Points[^1], target) || !Beside(rest.Points, on, target, 60)) return null;

            joined = [.. step.Points, .. rest.Points.Skip(1)];
        }

        return Along(query, agent, r, joined, leg);
    }

    /// <summary>A way that has reached route point <paramref name="leg"/>, led on along the route to the member's own spot.</summary>
    PathResult? Along(NavQuery query, NavAgent agent, PathRequest r, List<Vector3> joined, int leg)
    {
        var points = Trunk.Points;
        int last = points.Length - 1;
        if (leg == last) return new PathResult(joined);

        if (Trunk.IsProvisional)
        {
            for (int i = leg + 1; i < last; i++) joined.Add(points[i]);
            joined.Add(r.To);
            return new PathResult(joined) { Exact = joined.Count - (points.Length - Trunk.Exact) };
        }

        for (int i = leg + 1; i < last; i++) joined.Add(points[i]);
        var end = Nav.Exact(query, joined[^1], r.To, agent, skipClosedDoorStart: true);
        if (!end.Found) return null;

        joined.AddRange(end.Points.Skip(1));
        return new PathResult(joined);
    }
}
