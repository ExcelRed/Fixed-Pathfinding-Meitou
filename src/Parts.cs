using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace GroupPathfinding;

/// <summary>
/// The mod's parts, each hooked into the game by itself. On a game version that changed something a part needs, only that part (and what builds on
/// it) stays off and the game's own behaviour applies there; the log says which.
/// </summary>
sealed class Part(string name, Func<Type[]> code, Func<Type[]> patches)
{
    /// <summary>Whether the game has all it needs, and it has not failed since.</summary>
    public bool Works { get; private set; } = true;

    public void Install(Harmony harmony)
    {
        try
        {
            foreach (var type in code()) Check(type);
            foreach (var patch in patches()) harmony.CreateClassProcessor(patch).Patch();
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    /// <summary>Does something the part needs; it is off when that fails.</summary>
    public void Try(Action action)
    {
        try { action(); }
        catch (Exception e) { Fail(e); }
    }

    public void Fail(Exception e)
    {
        if (!Works) return;

        Works = false;
        while (e is HarmonyException or TargetInvocationException && e.InnerException is { } inner) e = inner;
        Parts.Log($"\"{name}\" is turned off, because it does not work with this version of MeitouClient: {e.GetType().Name}: {e.Message}");
    }

    /// <summary>An error in the middle of play. A single one costs one step or one path, for which the game's own applies; the part goes off when they go on.</summary>
    public void Stumble(Exception e)
    {
        const int most = 20;
        if (e is MissingMemberException or TypeLoadException || Interlocked.Increment(ref _stumbles) >= most)
        {
            Fail(e);
            return;
        }

        if (_stumbles <= 3) Parts.Log($"\"{name}\" had an error and goes on: {e.GetType().Name}: {e.Message} {e.StackTrace?.Split('\n')[0].Trim()}");
    }

    int _stumbles;

    /// <summary>Compiles all of a type's code now, so a member the game no longer has shows here and not in the middle of play.</summary>
    static void Check(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
            if (!method.IsAbstract && !method.ContainsGenericParameters) RuntimeHelpers.PrepareMethod(method.MethodHandle);

        foreach (var nested in type.GetNestedTypes(all))
            if (!nested.ContainsGenericParameters) Check(nested);
    }
}

/// <summary>All of them. Names no type of the game itself, so it loads whatever the version; each part's own are looked up while it is installed.</summary>
static class Parts
{
    public static Action<string> Log { get; set; } = _ => { };

    /// <summary>The shared routes and the route check, which most of the rest builds on.</summary>
    public static readonly Part Routes = new("Keep groups on one route",
        () => [typeof(GroupRoutes), typeof(Plan), typeof(Needs), typeof(LeadPlan), typeof(FollowPlan), typeof(Trunk), typeof(Ghost), typeof(Snag),
            typeof(WayMemory), typeof(DeadEnds)],
        () => [typeof(GroupRoutes.OrderPatch), typeof(GroupRoutes.PathForPatch), typeof(GroupRoutes.SubmitPatch), typeof(GroupRoutes.AnswersPatch),
            typeof(GroupRoutes.SchedulePatch)]);

    public static readonly Part Roads = new("Checking far ahead along roads", () => [], () => [typeof(ZonesAhead.RoadPatch)]);
    public static readonly Part Pace = new("Group speed and Run", () => [typeof(GroupPace)], () => [typeof(GroupPace.GatherPatch), typeof(GroupPace.OfPatch)]);

    public static readonly Part Saving = new("Keeping dead ends in the save", () => [], () => []);
    public static readonly Part Loyalty = new("Keeping to the current route", () => [typeof(Loyalty)], () => []);

    static readonly Part[] s_all =
    [
        Routes, Roads, Pace, Loyalty, Saving,
        new("Going round tight spots", () => [typeof(SearchRules)], () => [typeof(SearchRules.PortalPatch)]),
        new("Remembering dead ends", () => [typeof(WayMemory)], () => [typeof(WayMemory.TowardPatch), typeof(WayMemory.GridPatch)]),
        new("Loading zones for the ghosts", () => [typeof(ZonesAhead)], () => [typeof(ZonesAhead.RouteZonesPatch)]),
        new("Same acceleration for everyone", () => [typeof(Acceleration)], () => [typeof(Acceleration.Patch)]),
    ];

    /// <summary>Hooks each part in; one the game has no place for any more stays off.</summary>
    public static void Install(Harmony harmony)
    {
        foreach (var part in s_all) part.Install(harmony);
    }

    public static bool AllWork => s_all.All(p => p.Works);
}
