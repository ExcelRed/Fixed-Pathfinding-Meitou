using System.Numerics;
using HarmonyLib;
using Meitou.Simulation.Navigation;

namespace GroupPathfinding;

/// <summary>
/// Places the searches of the current thread may not go through: narrow crossings at spots that stopped a walker, and buildings that keep out
/// an animal of the group. Without rules set, a search is the game's own.
/// </summary>
sealed class SearchRules
{
    [ThreadStatic] static SearchRules? s_current;

    /// <summary>A crossing wider than this is not closed: there is room beside the spot.</summary>
    const float WideCrossing = 40;

    public List<Vector3> Snags { get; } = [];
    public float SnagReach { get; set; }
    public HashSet<string> Buildings { get; } = [];

    /// <summary>Runs <paramref name="search"/> on this thread under these rules.</summary>
    public T Run<T>(Func<T> search)
    {
        var before = s_current;
        s_current = this;
        try { return search(); }
        finally { s_current = before; }
    }

    [HarmonyPatch(typeof(NavQuery), nameof(NavQuery.Relax))]
    static class RelaxPatch
    {
        static bool Prefix(NavQuery __instance, NavQuery.Node from, int edge, NavRef to) => s_current is not { } rules || rules.Allows(__instance, from.Ref, edge, to);
    }

    bool Allows(NavQuery query, NavRef from, int edge, NavRef to)
    {
        var mesh = query.World.Mesh(to.Zone);
        if (Buildings.Count > 0 && mesh.BuildingOf is { } of && of[to.Polygon] is var b and >= 0 && Buildings.Contains(mesh.BuildingIds![b]))
            return false;
        if (Snags.Count == 0) return true;

        bool near = false;
        foreach (var s in Snags) near |= mesh.DistanceXz(to.Polygon, s.X, s.Z) <= SnagReach;
        if (!near || !query.Portal(from, edge, to, out var left, out var right, out _, out _)) return true;

        var (a, c) = (new Vector2(left.X, left.Z), new Vector2(right.X, right.Z));
        if (Vector2.Distance(a, c) > WideCrossing) return true;

        foreach (var s in Snags)
            if (MathF.Abs(s.Y - left.Y) < 40 && Trunk.SegmentDistance(new(s.X, s.Z), a, c, out _) <= SnagReach) return false;

        return true;
    }
}
