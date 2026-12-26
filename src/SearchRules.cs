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

    /// <summary>The search keeps within <see cref="Reach"/> units of this place; 0: anywhere.</summary>
    public Vector2 Middle { get; set; }
    public float Reach { get; set; }

    /// <summary>Runs <paramref name="search"/> on this thread under these rules.</summary>
    public T Run<T>(Func<T> search)
    {
        var before = s_current;
        s_current = this;
        try { return search(); }
        finally { s_current = before; }
    }

    [HarmonyPatch(typeof(NavQuery), nameof(NavQuery.Portal))]
    public static class PortalPatch
    {
        // The crossing itself, which has been the same since 0.46.0, not the search round it, whose nodes changed in 0.48.0.
        static void Postfix(NavQuery __instance, NavRef to, Vector3 left, Vector3 right, ref bool __result)
        {
            if (__result && s_current is { } rules) __result = rules.Allows(__instance, to, left, right);
        }
    }

    bool Allows(NavQuery query, NavRef to, Vector3 left, Vector3 right)
    {
        if (Reach > 0 && Vector2.DistanceSquared(new((left.X + right.X) / 2, (left.Z + right.Z) / 2), Middle) > Reach * Reach) return false;

        var mesh = query.World.Mesh(to.Zone);
        if (Buildings.Count > 0 && mesh.BuildingOf is { } of && of[to.Polygon] is var b and >= 0 && Buildings.Contains(mesh.BuildingIds![b]))
            return false;
        if (Snags.Count == 0) return true;

        bool near = false;
        foreach (var s in Snags) near |= mesh.DistanceXz(to.Polygon, s.X, s.Z) <= SnagReach;
        if (!near) return true;

        var (a, c) = (new Vector2(left.X, left.Z), new Vector2(right.X, right.Z));
        if (Vector2.Distance(a, c) > WideCrossing) return true;

        foreach (var s in Snags)
            if (MathF.Abs(s.Y - left.Y) < 40 && Trunk.SegmentDistance(new(s.X, s.Z), a, c, out _) <= SnagReach) return false;

        return true;
    }
}
