using Meitou.Modding;

namespace GroupPathfinding;

/// <summary>Keeps the members of one move order who start near each other on one route for the whole trip.</summary>
public sealed class GroupPathfindingMod : IMod
{
    public void Initialize(ModContext context)
    {
        Parts.Log = context.Log;
        context.AddSettings(new Settings());
        Parts.Saving.Try(() => context.AddSystem("dead ends", _ => new DeadEnds(), Meitou.Simulation.SystemAnchor.End));
        context.AddFrame(frame => Ghosts.Draw(context, frame));

        // Last: it says in the log which parts this version of the game has no place for.
        Parts.Install(context.Harmony);
    }
}
