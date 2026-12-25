using Meitou.Modding;

namespace GroupPathfinding;

/// <summary>Keeps the members of one move order who start near each other on one route for the whole trip.</summary>
public sealed class GroupPathfindingMod : IMod
{
    public void Initialize(ModContext context)
    {
        GroupRoutes.Log = context.Log;
        context.AddSettings(new Settings());
        GroupRoutes.Install(context.Harmony);
    }
}
