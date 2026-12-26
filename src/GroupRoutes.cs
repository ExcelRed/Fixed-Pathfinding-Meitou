using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;
using Meitou.Simulation.Player;

namespace GroupPathfinding;

/// <summary>
/// One move order's members who start near each other share one route for the whole trip. One of them (the leader) searches and extends it with
/// the game's own long-route rules; the others only search their way onto it and off its last turn. A member who finds no way onto the route gets
/// a new one searched from where it stands, and everybody moves onto that. All state here is read and changed on the serial steps of a tick.
/// </summary>
static class GroupRoutes
{
    /// <summary>As the game's own shared start (SquadRoute): starts within 20 m and goals within 8 m.</summary>
    const float StartReach = 200, GoalReach = 80;

    /// <summary>How far ahead the front's way is walked through in advance, in metres.</summary>
    static int CheckMetres => Options.CheckMetres;

    /// <summary>The steps a tick may spend on that, and their length in units.</summary>
    const int CheckSteps = 60;
    const float CheckStep = Ghost.StepLength;

    /// <summary>How many ghosts test the way of each group.</summary>
    static int GhostCount => Options.GhostCount;

    /// <summary>Whether another ghost goes once down each new route, and its speed against the group's fastest member.</summary>
    static bool SendsScout => Options.SendsScout;
    const float ScoutSpeed = 1.5f;

    /// <summary>Seconds between two requests for the next stretch because the farthest ghost waits for it.</summary>
    const float ExtendSeconds = 1;


    const int MaxSnags = 16;
    static int s_nextId;

    /// <summary>Seconds between looks at whether the water costs still hold, and how much they may change.</summary>
    const float WaterSeconds = 2, WaterChange = 0.1f;

    /// <summary>Seconds between two reroutes of the whole group for a blocked member.</summary>
    const float RerouteSeconds = 10;

    /// <summary>Seconds before a member on a way of its own looks for the way back again: twice as long after each failure, up to the most.</summary>
    const float RejoinSeconds = 5, MostRejoinSeconds = 20;

    /// <summary>Back on the shared route for less than this many seconds counts as another failure.</summary>
    const float BackForGood = 60;

    public static bool Enabled => Options.OneRoute && Parts.Routes.Works;
    static bool ChecksAhead => Options.ChecksAhead;
    static void Log(string line) => Parts.Log(line);

    /// <summary>The groups made of one order, by the shared start the game gives its entries.</summary>
    static readonly ConditionalWeakTable<SquadRoute, List<Group>> s_orders = [];
    static readonly ConditionalWeakTable<OrderEntry, Group> s_groups = [];
    static readonly ConditionalWeakTable<World, List<Group>> s_worlds = [];

    /// <summary>The plans of requests on their way, by the stand-in route that carries each to its path thread.</summary>
    static readonly ConditionalWeakTable<SquadRoute, Plan> s_plans = [];

    internal sealed class Member(CharacterId id, OrderEntry order, Vector3 start)
    {
        public readonly Vector3 Start = start;
        public readonly CharacterId Id = id;
        public readonly OrderEntry Order = order;
        public int Version;
        public int Asked;
        public bool Alone;
        public Plan? Plan;
        public long Request;
        public float LandSpeed;

        /// <summary>How far along the shared route of <see cref="AlongVersion"/> it was last tick.</summary>
        public float Along;
        public int AlongVersion = -1;

        /// <summary>Why the others do not wait for it; null: they do.</summary>
        public string? LeftOut;

        /// <summary>The pace: whether it keeps to the slowest member's speed, else it lets the one behind it catch up.</summary>
        public bool Together;

        /// <summary>On a way of its own for now, though still of the group: it goes back onto the shared route as soon as it can.</summary>
        public bool Astray;
        public long RejoinTick;

        /// <summary>Spots that stopped it, with what was there then: it takes no way through one until something there changes.</summary>
        public readonly List<(Vector3 At, Surroundings Then)> Stops = [];

        /// <summary>Tries to get back onto the shared route that failed in a row, where it was at the last and what was there, and when it got back last.</summary>
        public int Failed;
        public (Vector3 At, Surroundings Then, int Route) FailedAt;

        /// <summary>Whether the route led through a spot that stopped it when the last try failed.</summary>
        public bool Kept;
        public long LookTick, BackTick = long.MinValue / 2;
    }

    /// <summary>What a way may depend on at a place: the zone's map and the closed doors near.</summary>
    internal readonly record struct Surroundings(ZoneNavMesh? Mesh, int Doors)
    {
        public static Surroundings Of(NavmeshWalkability nav, Vector3 at)
        {
            const float near = 150;
            var world = nav.World;
            if (!world.TryFindPolygon(at, 100, out var face, out _)) return default;

            var mesh = world.Mesh(face.Zone);
            int doors = 0;
            if (mesh.DoorOf is { } of && mesh.DoorIds is { } ids)
                for (int d = 0; d < ids.Length; d++)
                    if (nav.Doors.IsClosed(ids[d]) && Enumerable.Range(0, of.Length).Any(p => of[p] == d && mesh.DistanceXz(p, at.X, at.Z) < near))
                        doors = HashCode.Combine(doors, d + 1);
            return new(mesh, doors);
        }
    }

    internal sealed class Group(Vector3 goal)
    {
        public readonly Vector3 Goal = goal;
        public readonly List<Member> Members = [];

        /// <summary>Every group of the same move order.</summary>
        public required List<Group> Squad;

        public readonly List<Snag> Snags = [];
        public required WayMemory Memory;

        /// <summary>Counts the routes: a new stretch of the same way is no new one.</summary>
        public int Route;
        public Trunk? Trunk;

        /// <summary>Whether the log says who is in it.</summary>
        public bool Told;
        public Member? Leader;
        public long LeadRequest;
        public int Version;

        /// <summary>Until this tick no blocked member turns the whole group again.</summary>
        public long RerouteTick;

        /// <summary>The leader's road, for another leader to go on along.</summary>
        public RoadWaypoint[]? Road;
        public int RoadIndex;

        public Vector3[]? Checked;
        public float[] CheckLengths = [];

        /// <summary>The point of <see cref="Checked"/> the front walked to last tick.</summary>
        public int CheckFront;

        /// <summary>The farthest first, then the others back to the front.</summary>
        public readonly List<Ghost> Ghosts = [];

        /// <summary>The one sent once down a new route, and whether a route still waits for one.</summary>
        public Ghost? Scout;
        public bool ScoutDue;

        /// <summary>Whether the way being looked for only goes on from the present one, not a new route.</summary>
        public bool Extends;

        /// <summary>Until this tick the next stretch is not asked for again because the ghost waits for it.</summary>
        public long ExtendTick;
        public float CheckRadius;
        public readonly int Id = Interlocked.Increment(ref s_nextId);
        public WaterCost Water;

        /// <summary>The pace: this tick's order, last first.</summary>
        public readonly List<(float Along, int Slot, float Top, Member Member)> Line = [];
        public long WaterTick;

        public Member? Of(CharacterId id) => Members.Find(m => m.Id == id);
    }

    internal static IReadOnlyList<Group> GroupsOf(World world) => s_worlds.TryGetValue(world, out var groups) ? groups : [];

    [HarmonyPatch(typeof(SquadRoute), nameof(SquadRoute.For))]
    public static class OrderPatch
    {
        static void Postfix(World world, SquadRoute? __result)
        {
            if (Enabled && __result is not null && world.Settings.Server is null) s_orders.Add(__result, []);
        }
    }

    [HarmonyPatch(typeof(SquadRoute), nameof(SquadRoute.PathFor))]
    public static class PathForPatch
    {
        static bool Prefix(SquadRoute __instance, PathRequest request, ref PathResult? __result)
        {
            if (!s_plans.TryGetValue(__instance, out var plan)) return true;

            try
            {
                __result = plan.Run(request);
                return false;
            }
            catch (Exception e)
            {
                // The game's own search answers.
                Parts.Routes.Stumble(e);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(MovementSystem), nameof(MovementSystem.SubmitPath))]
    public static class SubmitPatch
    {
        static bool Prefix(MovementSystem __instance, World world, int slot, ref CharacterHot next, CharacterCold cold)
        {
            try
            {
                if (GroupOf(world, slot, next, cold) is not { } group) return true;

                return !Ask(__instance, world, group, slot, ref next, cold);
            }
            catch (Exception e)
            {
                Parts.Routes.Stumble(e);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(MovementSystem), nameof(MovementSystem.ApplyAnswers))]
    public static class AnswersPatch
    {
        static void Postfix(World world)
        {
            try
            {
                if (s_worlds.TryGetValue(world, out var groups)) TakeAnswers(world, groups);
            }
            catch (Exception e)
            {
                Parts.Routes.Stumble(e);
            }
        }
    }

    [HarmonyPatch(typeof(MovementSystem), nameof(MovementSystem.Schedule))]
    public static class SchedulePatch
    {
        static void Postfix(MovementSystem __instance, World world)
        {
            try
            {
                Tick(__instance, world);
            }
            catch (Exception e)
            {
                Parts.Routes.Stumble(e);
            }
        }
    }

    static void Tick(MovementSystem movement, World world)
    {
        if (!Enabled || !s_worlds.TryGetValue(world, out var groups))
        {
            ZonesAhead.Look(world, [], []);
            if (Ghosts.Show) Ghosts.Publish(world.Tick, []);
            return;
        }

        foreach (var group in groups)
        {
            if (group.Trunk is null) Start(movement, world, group);
            if (ChecksAhead) LookAhead(movement, world, group);
            WatchWater(movement, world, group);
            WatchDeadEnds(movement, world, group);
            Rejoin(movement, world, group);
        }

        ZonesAhead.Look(world, ChecksAhead ? Fronts(world, groups) : [], groups.SelectMany(g => g.Memory.Waited));
        if (Ghosts.Show) Ghosts.Publish(world.Tick, GhostsOf(world, groups));
    }

    /// <summary>The way ahead of each group's front, and how far its ghosts go along it.</summary>
    static IEnumerable<(Vector3 At, Vector3[] Path, int Cursor, float Reach)> Fronts(World world, List<Group> groups)
    {
        if (NavmeshWalkability.Of(world.Walkability) is not { } nav) yield break;

        foreach (var group in groups)
        {
            if (Front(world, group) is not { } front) continue;

            int slot = front.Id.Slot;
            var hot = world.Characters.Next[slot];
            yield return (hot.Position, world.Characters.Cold(slot)!.Path, hot.PathCursor, Reach(hot.MaxSpeed, nav));
        }
    }

    /// <summary>The state of every group, for tests.</summary>
    internal static string Describe(World world)
    {
        if (!s_worlds.TryGetValue(world, out var groups)) return "none";

        return string.Join("; ", groups.Select(g => $"v{g.Version} lead {g.Leader?.Id.Slot} pending {LeadPending(world, g)} snags {g.Snags.Count} trunk {g.Trunk?.Points.Length}/{g.Trunk?.Exact}: "
            + string.Join(", ", g.Members.Select(m => $"{m.Id.Slot}:v{m.Version}{(m.Alone ? " alone" : "")}{(Active(world, m, out int s) ? $" {(MoveFlags)world.Characters.Next[s].Flags} {world.Characters.Next[s].PathCursor}/{world.Characters.Cold(s)!.PathExact}/{world.Characters.Cold(s)!.Path.Length} b{world.Characters.Cold(s)!.BlockedRepaths}" : " off")}"))));
    }

    // ---- Who belongs to a group

    /// <summary>Whether a member is still on the order's trip and has a way along the group's route.</summary>
    internal static bool Active(World world, Member m, out int slot) => OnTrip(world, m, out slot) && !m.Alone;

    static bool OnTrip(World world, Member m, out int slot)
    {
        slot = m.Id.Slot;
        var table = world.Characters;
        return table.TryResolveNext(m.Id, out slot) && table.Next[slot].Alive && table.Cold(slot) is { OrderMove: true } cold
            && ReferenceEquals(cold.OrderQueue.Front, m.Order);
    }

    static Group? GroupOf(World world, int slot, in CharacterHot next, CharacterCold cold)
    {
        if (!Enabled || !cold.IsPlayer || !cold.OrderMove || cold.OrderQueue.Front is not { } order) return null;
        if (s_groups.TryGetValue(order, out var known)) return known;
        if (order.SquadRoute is not { } shared || !s_orders.TryGetValue(shared, out var made)) return null;

        order.SquadRoute = null;
        var goal = new Vector3(next.Goal.X, 0, next.Goal.Y);
        var from = next.Position with { Y = 0 };
        if (Vector3.Distance(from, goal) < StartReach) return null;

        // Near any member counts, so a squad strung out along its way is one group; whoever stands between two groups that have not set off joins them.
        var near = made.FindAll(g => Vector3.Distance(g.Goal, goal) <= GoalReach && g.Members.Exists(m => Vector3.Distance(m.Start, from) <= StartReach));
        var group = near.FirstOrDefault();
        foreach (var other in near.Skip(1))
        {
            if (group!.Trunk is not null || other.Trunk is not null || LeadPending(world, group) || LeadPending(world, other)) continue;

            foreach (var m in other.Members) s_groups.AddOrUpdate(m.Order, group);
            group.Members.AddRange(other.Members);
            made.Remove(other);
            s_worlds.GetOrCreateValue(world).Remove(other);
        }

        if (group is null)
        {
            made.Add(group = new Group(goal) { Squad = made, Memory = new(DeadEnds.Of(world)) });
            s_worlds.GetOrCreateValue(world).Add(group);
        }

        // The game's own shared pace covers the first group only, as before.
        if (made[0] == group) order.RunGroup = shared.RunGroup;
        group.Members.Add(new Member(world.Characters.IdOf(slot), order, from));
        s_groups.Add(order, group);
        return group;
    }

    /// <summary>The active member with the least way left on its path.</summary>
    static Member? Front(World world, Group group)
    {
        Member? front = null;
        float least = float.MaxValue;
        foreach (var m in group.Members)
        {
            if (!Active(world, m, out int s) || (world.Characters.Next[s].Flags & (ushort)MoveFlags.HasPath) == 0) continue;

            float left = Left(world.Characters.Next[s], world.Characters.Cold(s)!);
            // Those on a way of their own lead nobody while another member can.
            if (m.Astray) left += 1e6f;
            if (left < least) (front, least) = (m, left);
        }

        return front;
    }

    static float Left(in CharacterHot n, CharacterCold cold)
    {
        float left = 0;
        var a = new Vector2(n.Position.X, n.Position.Z);
        for (int i = n.PathCursor; i < cold.Path.Length; i++)
        {
            var b = new Vector2(cold.Path[i].X, cold.Path[i].Z);
            left += Vector2.Distance(a, b);
            a = b;
        }

        return left;
    }

    // ---- Requests

    /// <summary>Handles a member's wish for a path. False: the game's own search is asked.</summary>
    static bool Ask(MovementSystem movement, World world, Group group, int slot, ref CharacterHot next, CharacterCold cold)
    {
        var me = group.Of(world.Characters.IdOf(slot))!;
        if (me.Alone || NavmeshWalkability.Of(world.Walkability) is not { } nav) return false;

        bool walking = (next.Flags & (ushort)MoveFlags.HasPath) != 0;
        int tries = Math.Max(cold.BlockedRepaths, cold.ProvisionalBlocked);

        if (LeadPending(world, group) && group.Leader != me)
        {
            Wait(ref next, walking);
            return true;
        }

        // Nobody leads yet: whoever is nearest the goal does, once every member of the order has asked (Schedule's end).
        if (group.Trunk is null) return true;

        if (group.Leader == me && tries < 2)
        {
            Lead(movement, world, nav, group, me, slot, ref next, cold);
            // Ground on the way was loaded, or the rough part comes near.
            group.Extends = tries == 0 && walking;
            return true;
        }

        if (tries >= 2)
        {
            // The way is there on the map and yet stops this member: mark the spot, and try to lead everybody round it.
            var spot = StoppedAt(next, cold);
            bool bumped = walking && Bumped(world, nav, slot, next, cold, spot);
            if (!bumped && !me.Stops.Exists(s => Vector3.Distance(s.At, spot) < 8)) me.Stops.Add((spot, Surroundings.Of(nav, spot)));
            if (!bumped && AddSnag(nav, group, spot, CombatSteering.Radius(cold)) && walking)
            {
                Lead(movement, world, nav, group, me, slot, ref next, cold, round: Rest(next, cold));
                return true;
            }
        }

        if (me.Version == group.Version && tries == 0 && walking && (next.PathCursor >= cold.PathExact || next.PathCursor >= cold.PathAskAhead)
            && Front(world, group) is { } front)
        {
            // The rough part comes near: the front asks for the next stretch, for everybody.
            int s = front.Id.Slot;
            ref var hot = ref world.Characters.Next[s];
            var frontCold = world.Characters.Cold(s)!;
            if ((hot.Flags & (ushort)MoveFlags.Pending) == 0)
            {
                if (front != me)
                {
                    next.Flags = (ushort)(next.Flags & ~(ushort)MoveFlags.NeedPath);
                    if ((hot.Flags & (ushort)MoveFlags.NeedPath) == 0) AskOn(ref hot, frontCold);
                }

                Lead(movement, world, nav, group, front, s, ref hot, frontCold);
                group.Extends = true;
                return true;
            }
        }

        if (group.Leader is { } leader && leader != me && Active(world, leader, out int l)
            && (world.Characters.Next[l].Flags & (ushort)MoveFlags.NeedPath) != 0 && tries == 0)
        {
            // The leader is about to ask this very tick.
            Wait(ref next, walking);
            return true;
        }

        var plan = new FollowPlan
        {
            Nav = nav, Needs = NeedsOf(world, group), Before = cold.Path, Trunk = group.Trunk, Skip = Math.Max(0, tries - 1),
            MayLead = world.Tick >= group.RerouteTick && (!me.Astray || tries > 0), Avoid = StopsOf(nav, me),
        };
        cold.SplicePath = null;
        cold.MoveRoute = null;
        me.Asked = group.Trunk.Version;
        Submit(movement, world, me, slot, ref next, cold, Goal(world, next, cold), plan, null, 0, 0);
        return true;
    }

    /// <summary>A group lasts until its trip ends: members on a way of their own look for the way back onto the shared route every few seconds.</summary>
    static void Rejoin(MovementSystem movement, World world, Group group)
    {
        if (group.Trunk is not { } trunk || LeadPending(world, group) || NavmeshWalkability.Of(world.Walkability) is not { } nav) return;

        foreach (var m in group.Members)
        {
            if (!m.Astray || m == group.Leader || world.Tick < Math.Min(m.RejoinTick, m.LookTick) || !OnTrip(world, m, out int s)) continue;

            ref var n = ref world.Characters.Next[s];
            m.LookTick = world.Tick + (long)(RejoinSeconds / world.TickSeconds);
            // Before its time only when something is different: the route, the map or doors where it failed, or what kept it off is not ahead any more.
            if (world.Tick < m.RejoinTick)
            {
                if (m.FailedAt.Route == group.Route && m.FailedAt.Then == Surroundings.Of(nav, m.FailedAt.At)
                    && !(m.Kept && !StopAhead(trunk, m, n.Position))) continue;

                m.Failed = 0;
            }

            if ((n.Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0 || (n.Flags & (ushort)MoveFlags.HasPath) == 0
                || n.Task != (byte)CharacterTask.GoTo) continue;

            var cold = world.Characters.Cold(s)!;
            m.RejoinTick = world.Tick + (long)(RejoinSeconds / world.TickSeconds);
            m.Asked = trunk.Version;
            cold.SplicePath = null;
            var plan = new FollowPlan { Nav = nav, Needs = NeedsOf(world, group), Before = cold.Path, Trunk = trunk, Otherwise = Rest(n, cold), Avoid = StopsOf(nav, m) };
            Submit(movement, world, m, s, ref n, cold, Goal(world, n, cold), plan, null, 0, 0);
        }
    }

    /// <summary>The spots that stopped a member and are still as they were then.</summary>
    static Vector3[] StopsOf(NavmeshWalkability nav, Member m)
    {
        m.Stops.RemoveAll(s => Surroundings.Of(nav, s.At) is { Mesh: not null } now && now != s.Then);
        return [.. m.Stops.Select(s => s.At)];
    }

    /// <summary>A member could not get onto the shared route, or not for long: it waits longer before the next try.</summary>
    static void NotBack(World world, Group group, Member m, Vector3 at, bool again)
    {
        m.Failed = again ? m.Failed + 1 : 0;
        float wait = MathF.Min(MostRejoinSeconds, RejoinSeconds * MathF.Pow(2, Math.Min(m.Failed, 10)));
        m.RejoinTick = world.Tick + (long)(wait / world.TickSeconds);
        var place = m.Stops.Count > 0 ? m.Stops[^1].At : at;
        m.FailedAt = (place, NavmeshWalkability.Of(world.Walkability) is { } nav ? Surroundings.Of(nav, place) : default, group.Route);
        m.Kept = group.Trunk is { } trunk && StopAhead(trunk, m, at);
    }

    /// <summary>Whether the shared route, from where it is nearest to a member on, goes through a spot that stopped that member.</summary>
    static bool StopAhead(Trunk trunk, Member m, Vector3 from)
    {
        if (m.Stops.Count == 0 || trunk.NearestLegs(from, 1) is not [var (leg, on, _), ..]) return false;

        Vector3[] ahead = [on, .. trunk.Points.AsSpan(leg)];
        return m.Stops.Exists(s => Needs.Passes(ahead, ahead.Length, s.At, 10));
    }

    /// <summary>
    /// Whether a walker was stopped at a spot only because another character is in the way: one stands right by it, and the walker's body fits through
    /// otherwise. That one moves on, so the spot is not remembered.
    /// </summary>
    internal static bool Bumped(World world, NavmeshWalkability nav, int slot, in CharacterHot n, CharacterCold cold, Vector3 spot)
    {
        const float close = 10;
        if (n.PathCursor >= cold.Path.Length) return false;

        float radius = CombatSteering.Radius(cold);
        bool near = false;
        for (int s = 0; s < world.Characters.HighWater && !near; s++)
        {
            if (s == slot || !world.Characters.IsAlive(world.Characters.IdOf(s)) || world.Characters.Cold(s) is not { } other) continue;

            var at = world.Characters.Next[s].Position;
            near = MathF.Abs(at.Y - n.Position.Y) < 40
                && Vector2.Distance(new(at.X, at.Z), new(spot.X, spot.Z)) < CombatSteering.Radius(other) + radius + close;
        }

        return near && !new Ghost(n.Position, n.PathCursor).StopsAt(nav, cold.Path, Math.Min(cold.PathExact, cold.Path.Length), radius, spot);
    }

    /// <summary>The first search of a group, from the member nearest the goal among those waiting for a path.</summary>
    static void Start(MovementSystem movement, World world, Group group)
    {
        if (LeadPending(world, group) || NavmeshWalkability.Of(world.Walkability) is not { } nav) return;
        if (!group.Told && group.Squad.Count > 1)
        {
            group.Told = true;
            Log($"a group of its own route: {string.Join(", ", group.Members.Select(m => Active(world, m, out int s) ? world.Characters.Cold(s)!.Name : null).OfType<string>())}");
        }

        Member? first = null;
        float least = float.MaxValue;
        foreach (var m in group.Members)
        {
            if (!Active(world, m, out int s)) continue;

            ref readonly var n = ref world.Characters.Next[s];
            if ((n.Flags & (ushort)MoveFlags.NeedPath) == 0) continue;

            float d = Vector2.Distance(new(n.Position.X, n.Position.Z), n.Goal);
            if (d < least) (first, least) = (m, d);
        }

        if (first is not null)
            Lead(movement, world, nav, group, first, first.Id.Slot, ref world.Characters.Next[first.Id.Slot], world.Characters.Cold(first.Id.Slot)!);
    }

    static void Wait(ref CharacterHot next, bool walking)
    {
        // One standing without a path keeps its wish and is looked at again next tick; one on its way walks on.
        if (walking) next.Flags = (ushort)(next.Flags & ~(ushort)MoveFlags.NeedPath);
    }

    static bool LeadPending(World world, Group group)
    {
        if (group.LeadRequest == 0) return false;
        if (group.Leader is { } leader && Active(world, leader, out int s) && world.Characters.Cold(s)!.PathRequest == group.LeadRequest
            && (world.Characters.Next[s].Flags & (ushort)MoveFlags.Pending) != 0)
            return true;

        group.LeadRequest = 0;
        return false;
    }

    static Vector3 Goal(World world, in CharacterHot next, CharacterCold cold)
    {
        bool onFloor = cold.GoalHeightAt == next.Goal && !float.IsNaN(cold.GoalHeight);
        float nearY = onFloor ? cold.GoalHeight : next.Position.Y;
        return new(next.Goal.X, MovementSystem.GoalHeight(world.Walkability, next.Goal, nearY, onFloor), next.Goal.Y);
    }

    /// <summary>The leader's request, as the game makes it: the next stretch of its path, the way on along its road, or the whole way.</summary>
    static void Lead(MovementSystem movement, World world, NavmeshWalkability nav, Group group, Member me, int slot, ref CharacterHot next,
        CharacterCold cold, PathResult? round = null)
    {
        Vector3? splice = null;
        RoadWaypoint[]? road = null;
        int roadIndex = 0;
        if (round is null)
        {
            if (group.Leader != me && group.Road is { } taken) TakeOverRoad(group, taken, next, cold, Goal(world, next, cold));

            splice = MovementSystem.SpliceTarget(next, cold);
            // Since 0.48.0 it can be a place on a leg of the rough part, at the terrain grid's height.
            if (splice is { } onLeg && onLeg != cold.Path[cold.SpliceEnd])
                splice = onLeg with { Y = world.Walkability.TerrainHeight(onLeg.X, onLeg.Z) };
            if (splice is null) road = MovementSystem.NextRoadWaypoints(next, cold, out roadIndex);
        }

        var to = splice ?? Goal(world, next, cold);
        cold.MoveRoute = null;
        var needs = NeedsOf(world, group);
        group.Water = needs.Water;
        var others = new List<Vector3>();
        foreach (var m in group.Members)
            if (m != me && Active(world, m, out int s)) others.Add(world.Characters.Next[s].Position);

        // The whole way is planned again though nothing stops the walker: it only turns for a real gain.
        bool onItsWay = round is null && splice is null && road is null && group.Trunk is not null && cold.PathGoal == next.Goal
            && (next.Flags & (ushort)MoveFlags.HasPath) != 0 && Math.Max(cold.BlockedRepaths, cold.ProvisionalBlocked) == 0
            && next.PathCursor < cold.Path.Length;
        var plan = new LeadPlan
        {
            Nav = nav, Needs = needs, Before = cold.Path, Round = round, Others = [.. others], Stretch = splice is not null,
            Current = onItsWay ? Rest(next, cold) : null,
            Rough = splice is not null && cold.PathExact < cold.Path.Length && !MovementSystem.HasRoadRoute(next, cold)
                ? cold.Path[Math.Max(0, Math.Max(next.PathCursor, cold.PathExact) - 1)..] : null,
        };
        Submit(movement, world, me, slot, ref next, cold, to, plan, road, roadIndex, cold.EffectiveRoadPreference);
        if (splice is null) cold.SplicePath = null;
        else cold.SpliceRequest = cold.LastSplice = cold.PathRequest;

        me.Asked = group.Version + 1;
        group.Extends = false;
        group.Leader = me;
        group.LeadRequest = cold.PathRequest;
    }

    static void Submit(MovementSystem movement, World world, Member me, int slot, ref CharacterHot next, CharacterCold cold, Vector3 to, Plan plan,
        RoadWaypoint[]? road, int roadIndex, float roadPreference)
    {
        var carrier = new SquadRoute(plan.Nav, NavAgent.Human, -1);
        s_plans.Add(carrier, plan);
        cold.PathRequest = movement.Paths.Submit(me.Id, MovementSystem.PathOwner(world, slot, cold), next.Position, to, CombatSteering.Radius(cold),
            WaterCost.Of(cold), roadPreference, null, road, roadIndex, road is not null ? cold.RoadExitChecked : default, carrier);
        me.Plan = plan;
        me.Request = cold.PathRequest;
        next.Flags = (ushort)((next.Flags & ~(ushort)MoveFlags.NeedPath) | (ushort)MoveFlags.Pending);
    }

    /// <summary>A new leader goes on along the old one's road from the stretch it is on.</summary>
    static void TakeOverRoad(Group group, RoadWaypoint[] road, in CharacterHot next, CharacterCold cold, Vector3 goal)
    {
        var at = new Vector2(next.Position.X, next.Position.Z);
        int index = Math.Min(group.RoadIndex, road.Length - 1);
        float best = float.MaxValue;
        for (int i = Math.Max(index, 1); i < road.Length; i++)
        {
            float d = Trunk.SegmentDistance(at, new(road[i - 1].Position.X, road[i - 1].Position.Z), new(road[i].Position.X, road[i].Position.Z), out _);
            if (d < best) (best, index) = (d, i);
        }

        var own = (RoadWaypoint[])road.Clone();
        own[^1] = new(goal, 0);
        cold.RoadRoute = own;
        cold.RoadIndex = index;
        cold.RoadStopCursors = null;
        cold.RoadGoal = next.Goal;
        cold.RoadExitChecked = default;
        cold.SplicePath = null;
    }

    // ---- Answers

    static void TakeAnswers(World world, List<Group> groups)
    {
        for (int g = groups.Count - 1; g >= 0; g--)
        {
            var group = groups[g];
            foreach (var m in group.Members)
            {
                if (m.Plan is not { } plan || !OnTrip(world, m, out int s)) continue;

                var cold = world.Characters.Cold(s)!;
                bool mine = cold.PathRequest == m.Request;
                if (mine && (world.Characters.Next[s].Flags & (ushort)MoveFlags.Pending) != 0) continue;

                m.Plan = null;
                bool taken = mine && !ReferenceEquals(cold.Path, plan.Before) && (world.Characters.Next[s].Flags & (ushort)MoveFlags.HasPath) != 0;
                if (plan.Alone)
                {
                    NotBack(world, group, m, world.Characters.Next[s].Position, again: m.Astray || Lately(m));
                    m.Alone = m.Astray = true;
                    Log($"{cold.Name} has no way along the group's route and goes as near as they can");
                }
                else if (taken && plan.Leads)
                {
                    Publish(world, group, m, s, cold, fresh: plan is FollowPlan);
                }
                else if (taken)
                {
                    m.Version = m.Asked;
                    bool own = plan is FollowPlan { Own: true };
                    if (own != m.Astray) Log(own ? $"{cold.Name} can't get onto the group's route yet and takes another way" : $"{cold.Name} is back on the group's route");
                    if (own) NotBack(world, group, m, world.Characters.Next[s].Position, again: m.Astray || Lately(m));
                    else
                    {
                        if (m.Astray) m.BackTick = world.Tick;
                        m.Alone = false;
                    }

                    m.Astray = own;
                }
            }

            // Those on an older route move onto the new one.
            bool any = false;
            foreach (var m in group.Members)
            {
                if (!Active(world, m, out int s)) continue;

                any = true;
                ref var n = ref world.Characters.Next[s];
                if (!Enabled || group.Trunk is null || m.Version == group.Version || m == group.Leader || m.Astray && m.FailedAt.Route == group.Route
                    || (n.Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0 || n.Task != (byte)CharacterTask.GoTo)
                    continue;

                world.Characters.Cold(s)!.SplicePath = null;
                n.Flags |= (ushort)MoveFlags.NeedPath;
            }

            if (!any) groups.RemoveAt(g);
        }

        bool Lately(Member m) => world.Tick - m.BackTick < BackForGood / world.TickSeconds;
    }

    static void Publish(World world, Group group, Member leader, int slot, CharacterCold cold, bool fresh)
    {
        Vector3[] head = [cold.PathStart, .. cold.Path];
        int exact = cold.PathExact == int.MaxValue ? int.MaxValue : cold.PathExact + 1;
        bool goesOn = group.Extends && !fresh && group.Trunk is { } was && Keeps(head.AsSpan(0, Math.Min(exact, head.Length)), was.Points, SameWay);
        group.ScoutDue |= !goesOn;
        if (!goesOn) group.Route++;
        group.Version++;
        group.Trunk = Trunk.After(fresh ? null : group.Trunk, head, exact, group.Version);
        group.Leader = leader;
        group.LeadRequest = 0;
        leader.Version = group.Version;
        group.Road = cold.RoadRoute;
        group.RoadIndex = cold.RoadRoute is null ? 0 : MovementSystem.CurrentRoadIndex(world.Characters.Next[slot], cold);
        if (!fresh) return;

        group.RerouteTick = world.Tick + (long)(RerouteSeconds / world.TickSeconds);
        Log($"the way of {cold.Name} is blocked: the whole group takes a new route");
    }

    /// <summary>How far the farthest ghost goes, for a front of this speed.</summary>
    static float Reach(float speed, NavmeshWalkability nav) => MathF.Max(CheckMetres * 10, speed * nav.GameSpeed * 0.5f);

    /// <summary>The detailed stretch of a road trip the ghosts need; 0: the game's own.</summary>
    internal static float RoadStretch(NavmeshWalkability nav) => ChecksAhead ? ZonesAhead.RoadFor(Reach(FastWalker, nav)) : 0;

    /// <summary>About the fastest a character gets (60 mph).</summary>
    const float FastWalker = 268;

    /// <summary>How far (units) a detailed stretch may lie from the rough guess it replaces and still be the same way.</summary>
    const float SameWay = 400;

    /// <summary>Whether every point lies within <paramref name="most"/> units of the path.</summary>
    static bool Keeps(ReadOnlySpan<Vector3> points, Vector3[] path, float most)
    {
        foreach (var p in points)
        {
            bool near = false;
            for (int i = 1; i < path.Length && !near; i++)
                near = Trunk.SegmentDistance(new(p.X, p.Z), new(path[i - 1].X, path[i - 1].Z), new(path[i].X, path[i].Z), out _) <= most;
            if (!near) return false;
        }

        return true;
    }

    /// <summary>
    /// Has a walker ask for the stretch past the detailed part of its way, <paramref name="end"/> points of which <paramref name="planned"/> units are
    /// ahead. False: the ground there is not loaded yet, or enough is planned.
    /// </summary>
    static bool AskPast(NavmeshWalkability nav, ref CharacterHot n, CharacterCold cold, int end, float planned)
    {
        var path = cold.Path;
        bool road = MovementSystem.HasRoadRoute(n, cold);
        float most = road ? RoadStretch(nav) : MathF.Max(MovementSystem.SpliceReach, planned + 1500);
        if (planned > (road ? most * 0.8f : LongestPlanned)) return false;

        // The farthest place on the rough part with loaded ground all the way to it.
        Vector3? place = null;
        int before = 0;
        float left = most - planned - 50;
        for (int i = end; i < path.Length && left > 0; i++)
        {
            var (a, b) = (path[i - 1], path[i]);
            float leg = Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
            for (float d = MathF.Min(NavmeshWalkability.HandoverStep, leg); d <= left; d = MathF.Min(d + NavmeshWalkability.HandoverStep, leg))
            {
                var p = Vector3.Lerp(a, b, d / MathF.Max(leg, 1e-3f));
                if (!NavmeshWalkability.WellInside(nav.World, p))
                {
                    left = 0;
                    break;
                }

                (place, before) = (p, i);
                if (d >= leg) break;
            }

            left -= leg;
        }

        if (place is not { } to) return false;
        if (road)
        {
            AskOn(ref n, cold);
            return true;
        }

        if (cold.PathGoal != n.Goal) return false;

        // The rough part's legs can be thousands of units long, and the game asks only as far as a point of the path: it gets one there.
        if (Vector2.Distance(new(to.X, to.Z), new(path[before].X, path[before].Z)) > 1)
            cold.Path = [.. path.AsSpan(0, before), to with { Y = nav.TerrainHeight(to.X, to.Z) }, .. path.AsSpan(before)];
        cold.SplicePath = cold.Path;
        cold.SpliceEnd = before;
        cold.SpliceGoal = n.Goal;
        s_spliceTo?.SetValue(cold, null);
        n.Flags |= (ushort)MoveFlags.NeedPath;
        return true;
    }

    /// <summary>No more than this (units) of a winding way over open ground is planned in detail.</summary>
    const float LongestPlanned = 8000;

    /// <summary>Since 0.48.0: a place on a leg to ask as far as, instead of a point of the path.</summary>
    static readonly System.Reflection.PropertyInfo? s_spliceTo = AccessTools.DeclaredProperty(typeof(CharacterCold), "SpliceTo");

    /// <summary>Has a walker ask for the next stretch of its way: along its road, or by a splice of its path.</summary>
    static void AskOn(ref CharacterHot n, CharacterCold cold)
    {
        if (!MovementSystem.HasRoadRoute(n, cold))
        {
            MovementSystem.AskSplice(ref n, cold);
            return;
        }

        cold.SplicePath = null;
        n.Flags |= (ushort)MoveFlags.NeedPath;
    }

    // ---- What the route must suit

    static Needs NeedsOf(World world, Group group)
    {
        var radii = new List<float>();
        var animals = new List<CharacterCold>();
        foreach (var m in group.Members)
        {
            if (!Active(world, m, out int s)) continue;

            var cold = world.Characters.Cold(s)!;
            radii.Add(CombatSteering.Radius(cold));
            if (SquadRegistry.IsAnimal(cold)) animals.Add(cold);
        }

        // As the game does for one wide walker, a route no wide member fits by the map's measure is asked for once more at the squeeze width.
        if (radii.Exists(r => r > NavAgent.SqueezeRadius)) radii.Add(NavAgent.SqueezeRadius);
        radii.Sort((a, b) => b.CompareTo(a));

        var barred = new HashSet<string>();
        if (animals.Count > 0)
            foreach (var building in world.Fixtures.DoorsByBuilding)
                if (building.FirstOrDefault() is { } door && animals.Exists(a => AnimalEntry.KeptOut(a, door)))
                    barred.Add(building.Key);

        return new Needs([.. radii.Distinct()], WaterOf(world, group), barred, [.. group.Snags], group.Memory);
    }

    /// <summary>What a unit of water costs the group at each depth: the slowest member's time there over the slowest member's time on land.</summary>
    static WaterCost WaterOf(World world, Group group)
    {
        float land = float.MaxValue, shallow = float.MaxValue, waist = float.MaxValue, deep = float.MaxValue;
        foreach (var m in group.Members)
        {
            if (!Active(world, m, out int s)) continue;

            var cold = world.Characters.Cold(s)!;
            if (cold.WaterState == 0 || m.LandSpeed <= 0) m.LandSpeed = world.Characters.Next[s].MaxSpeed;
            if (m.LandSpeed <= 0) continue;

            land = MathF.Min(land, m.LandSpeed);
            shallow = MathF.Min(shallow, m.LandSpeed / Time(cold.WaterTime.Shallow));
            waist = MathF.Min(waist, m.LandSpeed / Time(cold.WaterTime.Waist));
            deep = MathF.Min(deep, m.LandSpeed / Time(cold.WaterTime.Deep));
        }

        return land == float.MaxValue ? default : new WaterCost(MathF.Max(1, land / shallow), MathF.Max(1, land / waist), MathF.Max(1, land / deep));

        // Unknown (before the body's first step): the game's cost for a person.
        static float Time(float time) => time > 0 ? time : 7;
    }

    // ---- Looking ahead

    static PathResult Rest(in CharacterHot n, CharacterCold cold)
    {
        Vector3[] points = [n.Position, .. cold.Path.AsSpan(Math.Min(n.PathCursor, cold.Path.Length - 1))];
        int exact = cold.PathExact == int.MaxValue ? int.MaxValue : Math.Max(1, cold.PathExact - n.PathCursor + 1);
        return new PathResult(points) { Exact = exact };
    }

    static Vector3 StoppedAt(in CharacterHot n, CharacterCold cold)
    {
        if (n.PathCursor >= cold.Path.Length) return n.Position;

        var to = cold.Path[n.PathCursor] - n.Position;
        float length = to.Length();
        return length < 1 ? n.Position : n.Position + to / length * MathF.Min(length, CombatSteering.Radius(cold));
    }

    static bool AddSnag(NavmeshWalkability nav, Group group, Vector3 spot, float radius)
    {
        int known = group.Snags.FindIndex(s => Vector3.Distance(s.At, spot) < 8);
        if (known >= 0)
        {
            if (radius < group.Snags[known].Radius) group.Snags[known] = group.Snags[known] with { Radius = radius };
            return false;
        }

        if (group.Snags.Count >= MaxSnags) return false;

        group.Snags.Add(new(spot, radius, MeshAt(nav, spot)));
        return true;
    }

    static ZoneNavMesh? MeshAt(NavmeshWalkability nav, Vector3 at)
    {
        var world = nav.World;
        return world.TryFindPolygon(at, 100, out var face, out _) ? world.Mesh(face.Zone) : null;
    }

    /// <summary>
    /// Walks the largest member's body along the front's path a short way ahead with the game's own step rules: one ghost out to the set distance, the
    /// others evenly between it and the front along the path, so what changes behind the first is found too. Where one would be stopped, the group is
    /// led round the spot before anyone gets there, when there is a way round.
    /// </summary>
    static void LookAhead(MovementSystem movement, World world, Group group)
    {
        if (group.Trunk is null || LeadPending(world, group) || Front(world, group) is not { } front) return;
        if (NavmeshWalkability.Of(world.Walkability) is not { } nav) return;

        // Where the map was built anew since, the spot may be free.
        group.Snags.RemoveAll(s => MeshAt(nav, s.At) is { } now && !ReferenceEquals(now, s.Mesh));

        int slot = front.Id.Slot;
        ref var n = ref world.Characters.Next[slot];
        var cold = world.Characters.Cold(slot)!;
        if ((n.Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0 || n.PathCursor >= cold.Path.Length) return;

        if (!ReferenceEquals(group.Checked, cold.Path))
        {
            if (group.Checked is { } before && !group.ScoutDue) KeepGhosts(group, before, n.Position, cold.Path);
            else group.Ghosts.Clear();
            group.Checked = cold.Path;
            group.CheckLengths = Ghost.Lengths(cold.Path);
            // The scout goes on along the new path where it is the same way.
            if (group.Scout is { } old && !old.MoveOnto(n.Position, cold.Path)) group.Scout = null;
        }

        group.CheckFront = n.PathCursor;
        while (group.Ghosts.Count < GhostCount) group.Ghosts.Add(new Ghost(n.Position, n.PathCursor));
        if (group.Ghosts.Count > GhostCount) group.Ghosts.RemoveRange(GhostCount, group.Ghosts.Count - GhostCount);

        float radius = 0, fastest = 0;
        foreach (var m in group.Members)
        {
            if (!Active(world, m, out int s)) continue;

            radius = MathF.Max(radius, CombatSteering.Radius(world.Characters.Cold(s)!));
            fastest = MathF.Max(fastest, world.Characters.Next[s].MaxSpeed);
        }

        group.CheckRadius = radius;

        // Far enough for the new route to be there in time at any game speed.
        float reach = Reach(n.MaxSpeed, nav);
        var from = n.Position;
        var path = cold.Path;
        int end = Math.Min(cold.PathExact, path.Length);

        var far = group.Ghosts[0];
        for (int k = 0; k < CheckSteps && far.Cursor < end && !Beyond(far); k++)
            if (Stopped(far, CheckStep)) return;

        // The detailed part ends short of the set distance: the next stretch is asked for now if the ground there is loaded, not once the group is there.
        if (far.Cursor >= end && end > 0 && end < path.Length && !Beyond(far) && world.Tick >= group.ExtendTick)
        {
            group.ExtendTick = world.Tick + (long)(ExtendSeconds / world.TickSeconds);
            float planned = group.CheckLengths[end - 1] - Ghost.Way(path, group.CheckLengths, n.PathCursor, from);
            if (AskPast(nav, ref n, cold, end, planned))
            {
                Lead(movement, world, nav, group, front, slot, ref n, cold);
                group.Extends = true;
                return;
            }
        }

        float start = Ghost.Way(path, group.CheckLengths, n.PathCursor, from), length = far.Way(path, group.CheckLengths) - start;
        for (int i = 1; i < group.Ghosts.Count; i++)
        {
            var ghost = group.Ghosts[i];
            float to = start + length * (group.Ghosts.Count - i) / group.Ghosts.Count;
            for (int k = 0; k < CheckSteps && ghost.Cursor < end; k++)
            {
                float left = to - ghost.Way(path, group.CheckLengths);
                if (left < CheckStep) break;
                if (Stopped(ghost, CheckStep)) return;
            }
        }

        if (!SendsScout) (group.Scout, group.ScoutDue) = (null, false);
        else if (group.ScoutDue && front.Version == group.Version && !front.Astray)
        {
            group.Scout = new Ghost(from, n.PathCursor);
            group.ScoutDue = false;
        }

        if (group.Scout is not { } scout) return;

        for (scout.Budget += fastest * ScoutSpeed * world.TickSeconds; scout.Budget >= CheckStep; scout.Budget -= CheckStep)
        {
            if (scout.Cursor >= end || Beyond(scout))
            {
                group.Scout = null;
                return;
            }

            if (Stopped(scout, CheckStep)) return;
        }

        bool Beyond(Ghost ghost) => Vector3.DistanceSquared(ghost.At, from) > reach * reach;

        // One step; true: it found a new spot that stops the largest member, and a way round is being looked for.
        bool Stopped(Ghost ghost, float step)
        {
            var (at, cursor) = (ghost.At, ghost.Cursor);
            if (ghost.Step(nav, path, end, radius, step) is not { } spot) return false;

            float least = radius;
            foreach (var m in group.Members)
                if (Active(world, m, out int s) && CombatSteering.Radius(world.Characters.Cold(s)!) is var size && size < least
                    && new Ghost(at, cursor).StopsAt(nav, path, end, size, spot)) least = size;
            if (!AddSnag(nav, group, spot, least)) return false;

            ref var hot = ref world.Characters.Next[slot];
            Log($"the way ahead of {cold.Name} would stop the largest member at {spot.X:0}, {spot.Z:0}: looking for a way round");
            Lead(movement, world, nav, group, front, slot, ref hot, cold, Rest(hot, cold));
            return true;
        }
    }

    /// <summary>
    /// Takes the ghosts onto a new path: each goes on where it is as far as the way is the one already tested, and one past that goes back to where the
    /// new way begins.
    /// </summary>
    static void KeepGhosts(Group group, Vector3[] before, Vector3 from, Vector3[] path)
    {
        const float same = 15;
        Vector3[] way = [from, .. path];
        int good = Math.Min(group.CheckFront, before.Length);
        var fork = from;
        while (good < before.Length && Keeps(before.AsSpan(good, 1), way, same)) fork = before[good++];

        for (int i = group.Ghosts.Count - 1; i >= 0; i--)
        {
            var ghost = group.Ghosts[i];
            // The leg to a point off the new way is new too, unless the ghost still stands on both.
            if (ghost.Cursor > good || ghost.Cursor == good && !Keeps([ghost.At], way, same)) ghost.At = fork;
            if (!ghost.MoveOnto(from, path)) ghost.Restart(from);
        }
    }

    /// <summary>The ghosts of each group still walking, and the size they are tested for.</summary>
    internal static Ghosts.Ghost[] GhostsOf(World world, List<Group> groups)
    {
        var shown = new List<Ghosts.Ghost>();
        if (!ChecksAhead) return [];

        foreach (var group in groups)
        {
            if (group.Checked is null || Front(world, group) is null) continue;

            for (int i = 0; i < group.Ghosts.Count; i++) shown.Add(new($"ghost{group.Id}.{i}", group.Ghosts[i].At, group.CheckRadius));
            if (group.Scout is { } scout) shown.Add(new($"ghost{group.Id}.scout", scout.At, group.CheckRadius));
        }

        return [.. shown];
    }

    /// <summary>Asks for the way again when the group's speed in water, against its speed on land, has changed since the route was planned.</summary>
    static void WatchWater(MovementSystem movement, World world, Group group)
    {
        if (world.Tick < group.WaterTick) return;

        group.WaterTick = world.Tick + (long)(WaterSeconds / world.TickSeconds);
        if (group.Trunk is null || !group.Water.IsSet || LeadPending(world, group)) return;
        if (Front(world, group) is not { } front || NavmeshWalkability.Of(world.Walkability) is not { } nav) return;

        var now = WaterOf(world, group);
        if (!Changed(now.Shallow, group.Water.Shallow) && !Changed(now.Waist, group.Water.Waist) && !Changed(now.Deep, group.Water.Deep)) return;
        if (!TouchesWater(nav, group.Trunk))
        {
            group.Water = now;
            return;
        }

        PlanAgain(movement, world, nav, group, front);

        static bool Changed(float a, float b) => MathF.Abs(a - b) > WaterChange * b;
    }

    /// <summary>Has the front plan the whole way again; it is on a good one, so another has to be worth it.</summary>
    static bool PlanAgain(MovementSystem movement, World world, NavmeshWalkability nav, Group group, Member front)
    {
        int slot = front.Id.Slot;
        ref var n = ref world.Characters.Next[slot];
        if ((n.Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0) return false;

        var cold = world.Characters.Cold(slot)!;
        cold.SplicePath = null;
        Lead(movement, world, nav, group, front, slot, ref n, cold);
        return true;
    }

    /// <summary>Plans the way again once the map is loaded where saved dead ends were taken for shut unseen: one that is open now may be a shorter way.</summary>
    static void WatchDeadEnds(MovementSystem movement, World world, Group group)
    {
        if (group.Trunk is null || LeadPending(world, group) || Front(world, group) is not { } front) return;
        if (NavmeshWalkability.Of(world.Walkability) is not { } nav) return;
        if ((world.Characters.Next[front.Id.Slot].Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0) return;
        if (group.Memory.Arrived(nav.World)) PlanAgain(movement, world, nav, group, front);
    }

    static bool TouchesWater(NavmeshWalkability nav, Trunk trunk)
    {
        var world = nav.World;
        int end = Math.Min(trunk.Exact, trunk.Points.Length);
        for (int i = 1; i < end; i++)
        {
            float length = Vector3.Distance(trunk.Points[i - 1], trunk.Points[i]);
            for (float d = 0; d < length; d += 40)
                if (world.TryFindPolygon(Vector3.Lerp(trunk.Points[i - 1], trunk.Points[i], d / length), 5, out var face, out _)
                    && NavArea.WetState(world.Mesh(face.Zone).Areas[face.Polygon]) > 0)
                    return true;
        }

        return false;
    }
}
