using System.Numerics;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;

namespace GroupPathfinding;

/// <summary>
/// The pace of a group in Group speed, each member by the gap to the one behind it along the route. Running behind (the last): full speed. Catch up
/// (from the start, and once the gap is over <see cref="CatchUpMetres"/>): slower than the one behind aims for, more the bigger the gap, down to
/// <see cref="MostSlowdown"/> under the slowest member's top speed at <see cref="MostSlowdownMetres"/>. Stay together (once the gap is under
/// <see cref="TogetherMetres"/>): the slowest member's top speed. Worked out once a tick before the characters move, and only read while they do.
/// </summary>
static class GroupPace
{
    /// <summary>World units in a metre.</summary>
    const float Metre = 10;

    /// <summary>The gap in metres over which a member lets the one behind catch up, and the one under which it stays together with it.</summary>
    static int CatchUpMetres => Options.CatchUpMetres;
    static int TogetherMetres => Options.TogetherMetres;

    /// <summary>The most a member slows down for others, in percent of the slowest member's top speed (100: a halt), and the gap it does so at.</summary>
    static int MostSlowdown => Options.MostSlowdown;
    static int MostSlowdownMetres => Options.MostSlowdownMetres;

    /// <summary>How much slower a whole group goes than the slowest member of the other groups of its order that are behind it.</summary>
    const float GroupSlower = 0.95f;

    /// <summary>Searches for a way on that failed in a row before a member counts as stuck and the others stop waiting for it.</summary>
    const int StuckRepaths = 3;

    static bool Enabled => Options.Pace && Parts.Pace.Works;

    /// <summary>In Run everyone goes at their own top speed, with no pace shared by those ordered together.</summary>
    static bool FreeRun => Options.FreeRun;

    /// <summary>This tick's speed caps, by world and character slot.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GroupSpeeds, Dictionary<int, float>> s_caps = [];

    [HarmonyPatch(typeof(GroupSpeeds), nameof(GroupSpeeds.Gather))]
    public static class GatherPatch
    {
        static void Postfix(GroupSpeeds __instance, World world)
        {
            var caps = s_caps.GetOrCreateValue(__instance);
            caps.Clear();
            if (!Enabled || !GroupRoutes.Enabled) return;

            try
            {
                foreach (var squad in GroupRoutes.GroupsOf(world).GroupBy(g => g.Squad)) PaceSquad(world, squad, caps);
            }
            catch (Exception e)
            {
                caps.Clear();
                Parts.Pace.Stumble(e);
            }
        }
    }

    [HarmonyPatch(typeof(GroupSpeeds), nameof(GroupSpeeds.Of))]
    public static class OfPatch
    {
        static void Postfix(GroupSpeeds __instance, int slot, CharacterCold cold, ref float __result)
        {
            // Run (SpeedMode.Free): no shared pace, as in the original game.
            if (FreeRun && GroupSpeeds.RunsTogether(cold)) __result = float.MaxValue;
            else if (cold.RunSpeed == SpeedMode.Group && s_caps.TryGetValue(__instance, out var caps) && caps.TryGetValue(slot, out float cap)) __result = cap;
        }
    }

    /// <summary>
    /// The groups of one move order, from the one with the most way left: none goes faster than the one behind it can catch up with, so a slow
    /// member that started too far back to share the others' route is still waited for.
    /// </summary>
    static void PaceSquad(World world, IEnumerable<GroupRoutes.Group> squad, Dictionary<int, float> caps)
    {
        var groups = new List<(float Left, GroupRoutes.Group Group)>();
        int members = 0;
        foreach (var group in squad)
        {
            LineUp(world, group);
            if (group.Line.Count == 0) continue;

            members += group.Line.Count;
            int last = group.Line[0].Slot;
            float left = group.Trunk is { } trunk
                ? Trunk.Length(trunk.Points) - group.Line[0].Along + Vector3.Distance(trunk.Points[^1] with { Y = 0 }, group.Goal)
                : Vector3.Distance(world.Characters.Next[last].Position with { Y = 0 }, group.Goal);
            groups.Add((left, group));
        }

        // Alone there is nobody to keep to.
        if (members < 2) return;

        float most = float.MaxValue;
        foreach (var (_, group) in groups.OrderByDescending(g => g.Left))
        {
            Pace(group, most, caps);
            most = MathF.Min(most, group.Line.Min(m => m.Top) * GroupSlower);
        }
    }

    /// <summary>The members that keep the pace, from the last to the first.</summary>
    static void LineUp(World world, GroupRoutes.Group group)
    {
        var line = group.Line;
        line.Clear();
        foreach (var m in group.Members)
        {
            if (!GroupRoutes.Active(world, m, out int slot)) continue;

            var cold = world.Characters.Cold(slot)!;
            ref readonly var hot = ref world.Characters.Next[slot];
            string? why = cold.RunSpeed != SpeedMode.Group ? "not in Group speed"
                : cold.InCombat ? "fighting"
                : cold.Medical is { Incapacitated: true } || !cold.CarriedBy.IsNone || hot.MaxSpeed <= 0 ? "down or carried"
                : cold.BlockedRepaths >= StuckRepaths ? "stuck"
                : null;
            if (why != m.LeftOut)
            {
                // Everyone out of Group speed is no news.
                if (why is not null && why != "not in Group speed" || m.LeftOut is not null || group.Line.Count > 0)
                    Parts.Log(why is null ? $"the group waits for {cold.Name} again" : $"the group does not wait for {cold.Name}: {why}");
                m.LeftOut = why;
            }
            if (why is not null) continue;

            if (group.Trunk is { } trunk)
            {
                m.Along = trunk.Along(hot.Position, m.AlongVersion == trunk.Version ? m.Along : null);
                m.AlongVersion = trunk.Version;
            }
            line.Add((m.Along, slot, hot.MaxSpeed, m));
        }

        line.Sort();
    }

    /// <summary>Sets the pace of one group, nobody faster than <paramref name="most"/>.</summary>
    static void Pace(GroupRoutes.Group group, float most, Dictionary<int, float> caps)
    {
        var line = group.Line;
        float slowest = line.Min(m => m.Top), behind = 0;
        for (int i = 0; i < line.Count; i++)
        {
            var (along, slot, top, m) = line[i];
            float aim = top;
            if (i > 0)
            {
                float gap = along - line[i - 1].Along;
                if (gap > CatchUpMetres * Metre) m.Together = false;
                else if (gap < TogetherMetres * Metre) m.Together = true;

                aim = m.Together ? slowest : MathF.Min(top, Slowed(behind, slowest, gap / Metre));
            }

            caps[slot] = behind = MathF.Min(aim, most);
        }
    }

    /// <summary>
    /// The speed at a gap of <paramref name="metres"/>: from 1% under <paramref name="behind"/>, the speed of the one behind, evenly down to the
    /// lowest one at the gap of the most slowdown.
    /// </summary>
    static float Slowed(float behind, float slowest, float metres)
    {
        float most = MostSlowdown / 100f, lowest = slowest * (1 - most);
        if (behind <= lowest) return lowest;

        float first = most > 0.01f ? 0.01f / most : 1;
        float part = Math.Clamp(first + (1 - first) * metres / MostSlowdownMetres, 0, 1);
        return float.Lerp(behind, lowest, part);
    }
}
