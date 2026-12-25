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

    /// <summary>How far ahead (units) the front's way is walked through in advance, and the steps a tick may spend on it.</summary>
    const float CheckReach = 400;
    const int CheckSteps = 60;
    const float CheckStep = 3;

    const int MaxSnags = 8;

    /// <summary>Seconds between looks at whether the water costs still hold, and how much they may change.</summary>
    const float WaterSeconds = 2, WaterChange = 0.1f;

    /// <summary>Seconds between two reroutes of the whole group for a blocked member.</summary>
    const float RerouteSeconds = 10;
    const float RejoinSeconds = 5;

    public static bool Enabled { get; set; } = true;
    public static bool ChecksAhead { get; set; } = true;
    public static Action<string> Log { get; set; } = _ => { };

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
    }

    internal sealed class Group(Vector3 goal)
    {
        public readonly Vector3 Goal = goal;
        public readonly List<Member> Members = [];

        /// <summary>Every group of the same move order.</summary>
        public required List<Group> Squad;

        public readonly List<Vector3> Snags = [];
        public readonly WayMemory Memory = new();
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
        public int CheckCursor, CheckStuck, CheckTurned;
        public Vector3 CheckAt;
        public WaterCost Water;

        /// <summary>The pace: this tick's order, last first.</summary>
        public readonly List<(float Along, int Slot, float Top, Member Member)> Line = [];
        public long WaterTick;

        public Member? Of(CharacterId id) => Members.Find(m => m.Id == id);
    }

    internal static IReadOnlyList<Group> GroupsOf(World world) => s_worlds.TryGetValue(world, out var groups) ? groups : [];

    public static void Install(Harmony harmony)
    {
        harmony.CreateClassProcessor(typeof(SearchRules).GetNestedType("RelaxPatch", System.Reflection.BindingFlags.NonPublic)!).Patch();
        foreach (var patch in new[] { typeof(OrderPatch), typeof(SubmitPatch), typeof(AnswersPatch), typeof(SchedulePatch), typeof(PathForPatch),
            typeof(WayMemory.TowardPatch), typeof(WayMemory.GridPatch),
            typeof(Acceleration.Patch), typeof(GroupPace.GatherPatch), typeof(GroupPace.OfPatch) })
            harmony.CreateClassProcessor(patch).Patch();
    }

    [HarmonyPatch(typeof(SquadRoute), nameof(SquadRoute.For))]
    static class OrderPatch
    {
        static void Postfix(World world, SquadRoute? __result)
        {
            if (Enabled && __result is not null && world.Settings.Server is null) s_orders.Add(__result, []);
        }
    }

    [HarmonyPatch(typeof(SquadRoute), nameof(SquadRoute.PathFor))]
    static class PathForPatch
    {
        static bool Prefix(SquadRoute __instance, PathRequest request, ref PathResult? __result)
        {
            if (!s_plans.TryGetValue(__instance, out var plan)) return true;

            __result = plan.Run(request);
            return false;
        }
    }

    [HarmonyPatch(typeof(MovementSystem), nameof(MovementSystem.SubmitPath))]
    static class SubmitPatch
    {
        static bool Prefix(MovementSystem __instance, World world, int slot, ref CharacterHot next, CharacterCold cold)
        {
            if (GroupOf(world, slot, next, cold) is not { } group) return true;

            return !Ask(__instance, world, group, slot, ref next, cold);
        }
    }

    [HarmonyPatch(typeof(MovementSystem), nameof(MovementSystem.ApplyAnswers))]
    static class AnswersPatch
    {
        static void Postfix(World world)
        {
            if (s_worlds.TryGetValue(world, out var groups)) TakeAnswers(world, groups);
        }
    }

    [HarmonyPatch(typeof(MovementSystem), nameof(MovementSystem.Schedule))]
    static class SchedulePatch
    {
        static void Postfix(MovementSystem __instance, World world)
        {
            if (!Enabled || !s_worlds.TryGetValue(world, out var groups)) return;

            foreach (var group in groups)
            {
                if (group.Trunk is null) Start(__instance, world, group);
                if (ChecksAhead) LookAhead(__instance, world, group);
                WatchWater(__instance, world, group);
                Rejoin(__instance, world, group);
            }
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
            made.Add(group = new Group(goal) { Squad = made });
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
            return true;
        }

        if (tries >= 2)
        {
            // The way is there on the map and yet stops this member: mark the spot, and try to lead everybody round it.
            var spot = StoppedAt(next, cold);
            if (AddSnag(group, spot) && walking)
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
                    if ((hot.Flags & (ushort)MoveFlags.NeedPath) == 0) MovementSystem.AskSplice(ref hot, frontCold);
                }

                Lead(movement, world, nav, group, front, s, ref hot, frontCold);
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
            MayLead = world.Tick >= group.RerouteTick && (!me.Astray || tries > 0),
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
            if (!m.Astray || m == group.Leader || world.Tick < m.RejoinTick || !OnTrip(world, m, out int s)) continue;

            ref var n = ref world.Characters.Next[s];
            if ((n.Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0 || (n.Flags & (ushort)MoveFlags.HasPath) == 0
                || n.Task != (byte)CharacterTask.GoTo) continue;

            var cold = world.Characters.Cold(s)!;
            m.RejoinTick = world.Tick + (long)(RejoinSeconds / world.TickSeconds);
            m.Asked = trunk.Version;
            cold.SplicePath = null;
            var plan = new FollowPlan { Nav = nav, Needs = NeedsOf(world, group), Before = cold.Path, Trunk = trunk, Otherwise = Rest(n, cold) };
            Submit(movement, world, m, s, ref n, cold, Goal(world, n, cold), plan, null, 0, 0);
        }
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
            if (splice is null) road = MovementSystem.NextRoadWaypoints(next, cold, out roadIndex);
        }

        var to = splice ?? Goal(world, next, cold);
        cold.MoveRoute = null;
        var needs = NeedsOf(world, group);
        group.Water = needs.Water;
        var others = new List<Vector3>();
        foreach (var m in group.Members)
            if (m != me && Active(world, m, out int s)) others.Add(world.Characters.Next[s].Position);

        var plan = new LeadPlan { Nav = nav, Needs = needs, Before = cold.Path, Round = round, Others = [.. others], Stretch = splice is not null };
        Submit(movement, world, me, slot, ref next, cold, to, plan, road, roadIndex, cold.EffectiveRoadPreference);
        if (splice is null) cold.SplicePath = null;
        else cold.SpliceRequest = cold.LastSplice = cold.PathRequest;

        me.Asked = group.Version + 1;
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
                    m.Alone = m.Astray = true;
                    m.RejoinTick = world.Tick + (long)(RejoinSeconds / world.TickSeconds);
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
                    m.Astray = own;
                    if (own) m.RejoinTick = world.Tick + (long)(RejoinSeconds / world.TickSeconds);
                    else m.Alone = false;
                }
            }

            // Those on an older route move onto the new one.
            bool any = false;
            foreach (var m in group.Members)
            {
                if (!Active(world, m, out int s)) continue;

                any = true;
                ref var n = ref world.Characters.Next[s];
                if (!Enabled || group.Trunk is null || m.Version == group.Version || m == group.Leader
                    || (n.Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0 || n.Task != (byte)CharacterTask.GoTo)
                    continue;

                world.Characters.Cold(s)!.SplicePath = null;
                n.Flags |= (ushort)MoveFlags.NeedPath;
            }

            if (!any) groups.RemoveAt(g);
        }
    }

    static void Publish(World world, Group group, Member leader, int slot, CharacterCold cold, bool fresh)
    {
        Vector3[] head = [cold.PathStart, .. cold.Path];
        int exact = cold.PathExact == int.MaxValue ? int.MaxValue : cold.PathExact + 1;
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

    static bool AddSnag(Group group, Vector3 spot)
    {
        if (group.Snags.Count >= MaxSnags || group.Snags.Exists(s => Vector3.Distance(s, spot) < 8)) return false;

        group.Snags.Add(spot);
        return true;
    }

    /// <summary>
    /// Walks the largest member's body along the front's path a short way ahead with the game's own step rules. Where it would be stopped, the group
    /// is led round the spot before anyone gets there, when there is a way round.
    /// </summary>
    static void LookAhead(MovementSystem movement, World world, Group group)
    {
        if (group.Trunk is null || LeadPending(world, group) || Front(world, group) is not { } front) return;
        if (NavmeshWalkability.Of(world.Walkability) is not { } nav) return;

        int slot = front.Id.Slot;
        ref var n = ref world.Characters.Next[slot];
        var cold = world.Characters.Cold(slot)!;
        if ((n.Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0) return;

        if (!ReferenceEquals(group.Checked, cold.Path))
        {
            group.Checked = cold.Path;
            group.CheckCursor = n.PathCursor;
            group.CheckAt = n.Position;
            group.CheckStuck = 0;
            group.CheckTurned = -1;
        }

        float radius = 0;
        foreach (var m in group.Members)
            if (Active(world, m, out int s)) radius = MathF.Max(radius, CombatSteering.Radius(world.Characters.Cold(s)!));

        // Far enough for the new route to be there in time at any game speed.
        float reach = MathF.Max(CheckReach, n.MaxSpeed * nav.GameSpeed * 0.5f);
        int end = Math.Min(cold.PathExact, cold.Path.Length);
        for (int k = 0; k < CheckSteps && group.CheckCursor < end; k++)
        {
            if (Vector3.DistanceSquared(group.CheckAt, n.Position) > reach * reach) return;

            var target = cold.Path[group.CheckCursor];
            var way = new Vector2(target.X - group.CheckAt.X, target.Z - group.CheckAt.Z);
            float left = way.Length();
            if (left <= 1)
            {
                group.CheckCursor++;
                group.CheckStuck = 0;
                continue;
            }

            var step = way / left * MathF.Min(CheckStep, left);
            var slid = nav.Slide(group.CheckAt, step, radius);
            var at = group.CheckAt + new Vector3(slid.X, 0, slid.Y);
            bool stands = nav.TryStand(at.X, at.Z, group.CheckAt.Y, out float y);
            float gained = left - Vector2.Distance(new(target.X, target.Z), new(at.X, at.Z));
            if (stands) group.CheckAt = at with { Y = y };
            group.CheckStuck = stands && gained > 0.3f ? Math.Max(0, group.CheckStuck - 1) : group.CheckStuck + 1;
            if (group.CheckStuck < 6) continue;

            // Rubbing along the corner itself is no block: a walker turns for the next point there.
            if (left <= radius + 25 && group.CheckCursor + 1 < end && group.CheckTurned != group.CheckCursor)
            {
                group.CheckStuck = 0;
                group.CheckTurned = ++group.CheckCursor;
                continue;
            }

            // A body pushed against an edge slips past it to one side.
            if (Sidestep(nav, group.CheckAt, way / left, radius) is { } beside)
            {
                group.CheckAt = beside;
                group.CheckStuck = 0;
                continue;
            }

            var spot = group.CheckAt + new Vector3(way.X / left, 0, way.Y / left) * radius;
            group.CheckAt = target;
            group.CheckStuck = 0;
            group.CheckCursor++;
            if (!AddSnag(group, spot)) continue;

            Log($"the way ahead of {cold.Name} would stop the largest member at {spot.X:0}, {spot.Z:0}: looking for a way round");
            Lead(movement, world, nav, group, front, slot, ref n, cold, Rest(n, cold));
            return;
        }
    }

    /// <summary>A place up to about a body to the side of <paramref name="at"/> from which the way on is free; null: none.</summary>
    static Vector3? Sidestep(NavmeshWalkability nav, Vector3 at, Vector2 way, float radius)
    {
        for (float side = 3; side <= radius + 3; side += 3)
            foreach (int sign in (ReadOnlySpan<int>)[1, -1])
            {
                var across = new Vector2(-way.Y, way.X) * side * sign;
                if (!Step(ref at, across, side * 0.7f, out var beside)) continue;

                var on = beside;
                bool free = true;
                for (int k = 0; k < 4 && free; k++) free = Step(ref on, way * CheckStep, CheckStep * 0.7f, out on);
                if (free) return beside;
            }

        return null;

        bool Step(ref Vector3 from, Vector2 step, float least, out Vector3 to)
        {
            var slid = nav.Slide(from, step, radius);
            to = from + new Vector3(slid.X, 0, slid.Y);
            if (Vector2.Dot(slid, Vector2.Normalize(step)) < least || !nav.TryStand(to.X, to.Z, from.Y, out float y)) return false;

            to.Y = y;
            return true;
        }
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

        int slot = front.Id.Slot;
        ref var n = ref world.Characters.Next[slot];
        if ((n.Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0) return;

        var cold = world.Characters.Cold(slot)!;
        cold.SplicePath = null;
        Lead(movement, world, nav, group, front, slot, ref n, cold);

        static bool Changed(float a, float b) => MathF.Abs(a - b) > WaterChange * b;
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
