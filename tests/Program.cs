using System.Numerics;
using GroupPathfinding;
using HarmonyLib;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Navigation;
using Meitou.Simulation.Player;

Parts.Log = s => { if (args.Contains("-v") || s.Contains("turned off")) Console.WriteLine("    " + s); };
Parts.Install(new Harmony("tests"));
new Harmony("snag").CreateClassProcessor(typeof(Snag)).Patch();
int failed = 0;
if (args.Contains("-p")) { Scenarios.Probe(); return 0; }
foreach (var (name, run) in Scenarios.All)
{
    if (args.FirstOrDefault(a => a[0] != '-') is { } only && !name.Contains(only)) continue;
    foreach (bool on in args.Contains("-m") ? new[] { true } : [false, true])
    {
        Options.OneRoute = on;
        Rig.Milliseconds.Clear();
        string result;
        bool ok;
        try { (ok, result) = run(); ok &= Parts.AllWork; }
        catch (Exception e) { (ok, result) = (false, e.ToString()); }
        Console.WriteLine($"{(on ? "mod " : "game")} {(ok ? "ok  " : "FAIL")} {name}: {result}");
        if (args.Contains("-t"))
        {
            var ms = Rig.Milliseconds.Order().ToList();
            Console.WriteLine($"    tick ms: mean {ms.Average():0.000}, median {ms[ms.Count / 2]:0.000}, 99% {ms[ms.Count * 99 / 100]:0.000}, most {ms[^1]:0.0}");
        }
        if (on && !ok) failed++;
    }
}
return failed;

/// <summary>A spot that stops walkers wider than 5 though the navmesh lets them through, as a map's collision does in places.</summary>
[HarmonyPatch(typeof(NavmeshWalkability), nameof(NavmeshWalkability.Slide))]
static class Snag
{
    public static Vector3? At;

    static void Postfix(Vector3 from, float radius, ref Vector2 __result)
    {
        if (At is { } at && radius > 5 && MathF.Abs(from.Z + __result.Y - at.Z) < 20 && from.X < at.X && from.X + __result.X > at.X - radius) __result = Vector2.Zero;
    }
}

/// <summary>Made-up maps on the game's own navmesh builder, search and movement; no game files.</summary>
sealed class Map
{
    static readonly NavBuildSettings Settings = new() { Threads = 4 };
    public static readonly ZoneCoordinate Zone = new(32, 32);
    readonly List<(Vector3 Min, Vector3 Max)> _boxes = [];
    public const float Y = 200;
    public float X0, Z0;

    readonly ZoneCoordinate _zone;
    public Map(int dx = 0, int dz = 0) { _zone = new(Zone.X + dx, Zone.Y + dz); var (x, z) = WorldLayout.ZoneOrigin(_zone); (X0, Z0) = ((float)x, (float)z); }

    public readonly List<Vector3> Seeds = [];
    public Map Seed(float x, float z) { Seeds.Add(At(x, z)); return this; }
    public Vector3 At(float x, float z) => new(X0 + x, Y, Z0 + z);
    public Map Box(float x0, float z0, float x1, float z1) { _boxes.Add((new(X0 + x0, Y - 10, Z0 + z0), new(X0 + x1, Y + 70, Z0 + z1))); return this; }

    /// <summary>Built meshes are kept on disk between runs, by the zone's boxes and seeds.</summary>
    static readonly NavMeshCache s_cache = new(Path.Combine(Path.GetTempPath(), "group-pathfinding-meshes-" + NavMeshCache.BuilderVersion));

    public ZoneNavMesh Build()
    {
        uint hash = 2166136261;
        foreach (float v in _boxes.SelectMany(b => new[] { b.Min.X, b.Min.Z, b.Max.X, b.Max.Z }).Append(-1).Concat(Seeds.SelectMany(s => new[] { s.X, s.Z })))
            hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(v)) * 16777619;
        var own = new NavMeshCache(Path.Combine(s_cache.Directory, hash.ToString("x")));
        if (own.TryLoad(_zone.X, _zone.Y, hash, NavMeshCache.SettingsHash(Settings)) is { } kept) return kept;

        var mesh = Fresh();
        own.Save(mesh, hash, NavMeshCache.SettingsHash(Settings));
        return mesh;
    }

    ZoneNavMesh Fresh()
    {
        var g = new ZoneGeometry { Zone = _zone, ZoneMin = new(X0, Z0), ZoneMax = new(X0 + WorldLayout.ZoneSize, Z0 + WorldLayout.ZoneSize), Margin = 72 };
        Quad(g, new(X0 - 72, Y, Z0 - 72), new(g.ZoneMax.X + 72, Y, g.ZoneMax.Y + 72));
        foreach (var (min, max) in _boxes)
        {
            var v = new int[8];
            for (int i = 0; i < 8; i++) v[i] = g.AddVertex(new((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z));
            int[][] quads = [[0, 4, 6, 2], [1, 3, 7, 5], [0, 1, 5, 4], [2, 6, 7, 3], [0, 2, 3, 1], [4, 5, 7, 6]];
            foreach (var q in quads)
            {
                g.AddTriangle(v[q[0]], v[q[1]], v[q[2]], NavArea.Null);
                g.AddTriangle(v[q[0]], v[q[2]], v[q[3]], NavArea.Null);
            }
            g.Carvers.Add(new NavVolume([new(min.X, min.Z), new(max.X, min.Z), new(max.X, max.Z), new(min.X, max.Z)], min.Y, max.Y));
        }
        g.Seeds.Add(new(X0 + 100, Y, Z0 + 100));
        g.Seeds.AddRange(Seeds);
        return ZoneNavMeshBuilder.Build(g, Settings, out _).WithoutPruned();
    }

    static void Quad(ZoneGeometry g, Vector3 min, Vector3 max)
    {
        int a = g.AddVertex(new(min.X, min.Y, min.Z)), b = g.AddVertex(new(max.X, min.Y, min.Z));
        int c = g.AddVertex(new(max.X, min.Y, max.Z)), d = g.AddVertex(new(min.X, min.Y, max.Z));
        g.AddTriangle(a, d, c, NavArea.Ground);
        g.AddTriangle(a, c, b, NavArea.Ground);
    }
}

sealed class Rig : IDisposable
{
    public readonly NavmeshWalkability Nav = new((_, _) => Map.Y);
    public readonly World World;
    public readonly List<CharacterId> Ids = [];
    public readonly List<List<Vector3>> Trails = [];

    public Rig(ZoneNavMesh? mesh, IEnumerable<Vector3> starts, Func<int, float>? speed = null, Func<int, RaceData>? race = null, bool sync = true)
    {
        if (mesh is not null) Nav.SetWorld(NavWorld.Empty.With(mesh));
        var walk = new NavAdapter(Nav);
        World = new World(new WorldSettings { Seed = 5, Threads = 1, PublishSnapshots = false }, walk,
            [new PlayerSystem(), new MovementSystem(new PathService(walk, sync))]);
        var squad = new Squad { Id = 0, TemplateId = "t" };
        int i = 0;
        foreach (var at in starts)
        {
            var r = race?.Invoke(i) ?? Race("human");
            var cold = new CharacterCold { Name = $"m{i}", Race = r, Stats = new CharacterStats(), Medical = MedicalState.Create(r, 50), IsPlayer = true, RunSpeed = SpeedMode.Free };
            var id = World.Characters.Spawn(new CharacterHot { Position = at, MaxSpeed = speed?.Invoke(i) ?? 100, WalkSpeed = 15, Task = (byte)CharacterTask.Idle }, cold, 0);
            squad.Members.Add(id);
            Ids.Add(id);
            Trails.Add([]);
            i++;
        }
        World.Squads.Add(squad);
    }

    public static RaceData Race(string id, float footprint = 4) => new() { StringId = id, Name = id, PathfindFootprintRadius = footprint };

    public Vector3 Pos(int i) => World.Characters.Next[Ids[i].Slot].Position;
    public CharacterCold Cold(int i) => World.Characters.Cold(Ids[i].Slot)!;
    public void Order(Vector3 to) => World.Commands.Enqueue(new MoveOrder([.. Ids], to) { Tick = World.Tick });

    public static readonly List<double> Milliseconds = [];

    public void Run(int ticks)
    {
        for (int t = 0; t < ticks; t++)
        {
            long at = System.Diagnostics.Stopwatch.GetTimestamp();
            World.RunTicks(1);
            Milliseconds.Add(System.Diagnostics.Stopwatch.GetElapsedTime(at).TotalMilliseconds);
            for (int i = 0; i < Ids.Count; i++) Trails[i].Add(Pos(i));
        }
    }

    public void Change(ZoneNavMesh mesh, bool named = true)
    {
        Nav.SetWorld(NavWorld.Empty.With(mesh));
        World.Commands.Enqueue(new RepathCommand { Zones = named ? new HashSet<ZoneCoordinate> { Map.Zone } : null, Tick = World.Tick });
    }

    /// <summary>The largest distance between any two members' trails: how far off the others' line one of them walks.</summary>
    public float Spread(float step = 100)
    {
        float most = 0;
        foreach (var t in Trails)
            foreach (var u in Trails)
                for (int k = 0; k < t.Count; k += 15)
                {
                    float d = float.MaxValue;
                    foreach (var p in u) d = MathF.Min(d, Vector3.Distance(p, t[k]));
                    most = MathF.Max(most, d);
                }
        return most;
    }

    /// <summary>For each member, whether it crossed x on the low-z side.</summary>
    public string Sides(float x, float z) => string.Concat(Trails.Select(t =>
    {
        for (int k = 1; k < t.Count; k++) if (t[k - 1].X < x && t[k].X >= x) return t[k].Z < z ? "a" : "b";
        return "-";
    }));

    public bool Arrived(Vector3 goal, float within = 80) => Ids.Select((_, i) => Vector3.Distance(Pos(i), goal)).All(d => d < within);
    public void Dispose() => World.Dispose();
}

/// <summary>A hand-made mesh of rectangles between grid lines, each open, water or inside a building.</summary>
static class Cells
{
    public static ZoneNavMesh Mesh(Map m, float[] xs, float[] zs, Func<int, int, (bool Open, byte Area, string? Building)> cell)
    {
        var cells = (from i in Enumerable.Range(0, xs.Length - 1) from j in Enumerable.Range(0, zs.Length - 1) let c = cell(i, j) where c.Open orderby c.Building is null ? 0 : 1 select (i, j, c.Area, c.Building)).ToList();
        int Of(int i, int j) => cells.FindIndex(c => c.i == i && c.j == j);
        var names = cells.Select(c => c.Building).OfType<string>().Distinct().ToArray();
        return new ZoneNavMesh
        {
            ZoneX = Map.Zone.X, ZoneZ = Map.Zone.Y,
            Vertices = [.. cells.SelectMany(c => new[] { m.At(xs[c.i], zs[c.j]), m.At(xs[c.i + 1], zs[c.j]), m.At(xs[c.i + 1], zs[c.j + 1]), m.At(xs[c.i], zs[c.j + 1]) })],
            Polygons = [.. cells.Select((_, k) => new[] { 4 * k, 4 * k + 1, 4 * k + 2, 4 * k + 3 })],
            Neighbours = [.. cells.Select(c => new[] { Of(c.i, c.j - 1), Of(c.i + 1, c.j), Of(c.i, c.j + 1), Of(c.i - 1, c.j) })],
            Areas = [.. cells.Select(c => c.Area)],
            Kept = [.. cells.Select(_ => true)],
            BuildingIds = names.Length > 0 ? names : null,
            BuildingOf = names.Length > 0 ? [.. cells.Select(c => Array.IndexOf(names, c.Building))] : null,
            InteriorStart = cells.Count(c => c.Building is null),
            BoundsMin = new(m.X0, m.Z0), BoundsMax = new(m.X0 + WorldLayout.ZoneSize, m.Z0 + WorldLayout.ZoneSize),
        };
    }
}

static class Scenarios
{
    static IEnumerable<Vector3> Pack(Map m, float x, float z, int n = 8) => Enumerable.Range(0, n).Select(i => m.At(x + i % 2 * 12, z + (i - (n - 1) / 2f) * 15));
    static bool Same(string sides) => sides.Distinct().Count() == 1 && sides[0] != '-';

    public static readonly (string, Func<(bool, string)>)[] All =
    [
        ("map reloads on the way to a wall", () =>
        {
            var m = new Map().Box(1900, 1500, 1960, 2500);
            var mesh = m.Build();
            using var rig = new Rig(mesh, Pack(m, 800, 2000));
            rig.Order(m.At(3000, 2000));
            rig.Run(8);
            rig.Change(mesh);
            rig.Run(900);
            string s = rig.Sides(m.X0 + 1930, m.Z0 + 2000);
            return (Same(s) && rig.Arrived(m.At(3000, 2000)), $"sides {s}, arrived {rig.Arrived(m.At(3000, 2000))}");
        }),
        ("the shorter way closes midway", () =>
        {
            var open = new Map().Box(1900, 1200, 1960, 1950).Box(1900, 2050, 1960, 2800);
            var shut = new Map().Box(1900, 1200, 1960, 2800);
            using var rig = new Rig(open.Build(), Pack(open, 800, 2000));
            rig.Order(open.At(3000, 2000));
            rig.Run(240);
            rig.Change(shut.Build());
            rig.Run(1500);
            string s = rig.Sides(open.X0 + 1930, open.Z0 + 2000);
            return (Same(s) && rig.Arrived(open.At(3000, 2000)), $"sides {s}, arrived {rig.Arrived(open.At(3000, 2000))}");
        }),
        ("a narrow gap the large one cannot fit", () =>
        {
            var m = new Map().Box(1900, 1200, 1960, 1992).Box(1900, 2006, 1960, 3400);
            using var rig = new Rig(m.Build(), Pack(m, 800, 2000), race: i => i == 7 ? Rig.Race("garru", 12) : Rig.Race("human"));
            rig.Order(m.At(3000, 2000));
            rig.Run(2200);
            string s = rig.Sides(m.X0 + 1930, m.Z0 + 1900);
            return (s == "aaaaaaaa" && rig.Arrived(m.At(3000, 2000)), $"sides {s}, arrived {rig.Arrived(m.At(3000, 2000))}");
        }),
        ("far apart members keep their own ways", () =>
        {
            var m = new Map().Box(1900, 1500, 1960, 2500);
            using var rig = new Rig(m.Build(), Pack(m, 800, 1400, 4).Concat(Pack(m, 800, 2600, 4)));
            rig.Order(m.At(3000, 2000));
            rig.Run(1200);
            string s = rig.Sides(m.X0 + 1930, m.Z0 + 2000);
            return (s == "aaaabbbb" && rig.Arrived(m.At(3000, 2000)), $"sides {s}");
        }),
        ("the route is only changed for a real gain", () =>
        {
            // The present route bends round nothing, by 4% and by 12% of the straight way; then something stands on it.
            (bool Kept, string Text) Try(float aside, bool blocked)
            {
                var m = new Map();
                float half = 1800;
                if (blocked) m.Box(1900, 2000 + aside - 200, 2100, 2000 + aside + 200);
                using var rig = new Rig(m.Build(), Pack(m, 400, 400));
                Vector3 from = m.At(2000 - half, 2000), bend = m.At(2000, 2000 + aside), to = m.At(2000 + half, 2000);
                var needs = new Needs([4], default, new HashSet<string>(), [], new WayMemory(DeadEnds.Of(rig.World)));
                PathResult current = new([from, bend, to]), found = new([from, to]);
                bool kept = !ReferenceEquals(Loyalty.Choose(rig.Nav, needs, current, found, 4), found);
                return (kept, $"{Trunk.Length(current.Points) / Trunk.Length(found.Points) - 1:P0} longer{(blocked ? ", blocked" : "")}: {(kept ? "kept" : "changed")}");
            }

            float Aside(float extra) => 1800 * MathF.Sqrt((1 + extra) * (1 + extra) - 1);
            var (small, large, shut) = (Try(Aside(0.04f), false), Try(Aside(0.12f), false), Try(Aside(0.04f), true));
            return (small.Kept && !large.Kept && !shut.Kept, $"{small.Text}; {large.Text}; {shut.Text}");
        }),
        ("open ground, nothing in the way", () =>
        {
            var m = new Map();
            using var rig = new Rig(m.Build(), Pack(m, 800, 2000));
            rig.Order(m.At(3000, 2300));
            rig.Run(900);
            float longest = rig.Trails.Max(t => { float l = 0; for (int k = 1; k < t.Count; k++) l += Vector3.Distance(t[k - 1], t[k]); return l; });
            return (rig.Arrived(m.At(3000, 2300)) && longest < 2400, $"longest walk {longest:0}, arrived {rig.Arrived(m.At(3000, 2300))}");
        }),
        ("a slow swimmer decides for all where a river is crossed", () =>
        {
            var m = new Map();
            // A river across the way, dry at a ford 700 to the side.
            float[] xs = [0, 1900, 2100, 4608], zs = [0, 2700, 2900, 4608];
            var mesh = Cells.Mesh(m, xs, zs, (i, j) => (true, i == 1 && j != 1 ? NavArea.WaterDeep : NavArea.Ground, null));
            using var rig = new Rig(mesh, Pack(m, 800, 2000));
            for (int i = 0; i < 8; i++) rig.Cold(i).WaterTime = i == 5 ? new(1, 2, 12) : new(1, 1, 1.2f);
            rig.Order(m.At(3200, 2000));
            rig.Run(1500);
            string s = rig.Sides(m.X0 + 2000, m.Z0 + 2690);
            return (s == "bbbbbbbb" && rig.Arrived(m.At(3200, 2000)), $"sides {s}, arrived {rig.Arrived(m.At(3200, 2000))}");
        }),
        ("good swimmers swim", () =>
        {
            var m = new Map();
            float[] xs = [0, 1900, 2100, 4608], zs = [0, 2700, 2900, 4608];
            var mesh = Cells.Mesh(m, xs, zs, (i, j) => (true, i == 1 && j != 1 ? NavArea.WaterDeep : NavArea.Ground, null));
            using var rig = new Rig(mesh, Pack(m, 800, 2000));
            for (int i = 0; i < 8; i++) rig.Cold(i).WaterTime = new(1, 1, 1.2f);
            rig.Order(m.At(3200, 2000));
            rig.Run(1500);
            string s = rig.Sides(m.X0 + 2000, m.Z0 + 2690);
            return (s == "aaaaaaaa", $"sides {s}");
        }),
        ("a swimmer is hurt on the way", () =>
        {
            var m = new Map();
            float[] xs = [0, 1900, 2100, 4608], zs = [0, 2700, 2900, 4608];
            var mesh = Cells.Mesh(m, xs, zs, (i, j) => (true, i == 1 && j != 1 ? NavArea.WaterDeep : NavArea.Ground, null));
            using var rig = new Rig(mesh, Pack(m, 800, 2000));
            for (int i = 0; i < 8; i++) rig.Cold(i).WaterTime = new(1, 1, 1.2f);
            rig.Order(m.At(3200, 2000));
            rig.Run(100);
            rig.Cold(3).WaterTime = new(1, 2, 12);
            rig.Run(1500);
            string s = rig.Sides(m.X0 + 2000, m.Z0 + 2690);
            return (s == "bbbbbbbb", $"sides {s}");
        }),
        ("a house on the way keeps the pack animal out", () => House(animal: true, wayRound: true, "bbbbbbbb")),
        ("a house is fine for people", () => House(animal: false, wayRound: true, "aaaaaaaa")),
        ("a house is the only way", () => House(animal: true, wayRound: false, "aaaaaaaa")),
        ("a bump is not remembered, a tight gap is", () =>
        {
            // A large walker in front of a gap 60 or 24 wide, with someone in it or not.
            string Try(float gap, bool other, float radius)
            {
                var m = new Map().Box(1900, 1200, 1960, 2000 - gap / 2).Box(1900, 2000 + gap / 2, 1960, 2800);
                Vector3 at = m.At(1880, 2000), to = m.At(2100, 2000);
                using var rig = new Rig(m.Build(), [at, other ? m.At(1905, 2000) : m.At(1000, 1000)], race: i => Rig.Race("r", i == 0 ? radius : 4));
                rig.Order(to);
                rig.Run(1);
                ref var n = ref rig.World.Characters.Next[rig.Ids[0].Slot];
                var cold = rig.World.Characters.Cold(rig.Ids[0].Slot)!;
                n.Position = at;
                n.PathCursor = 0;
                (cold.Path, cold.PathExact) = ([to], int.MaxValue);
                return GroupRoutes.Bumped(rig.World, rig.Nav, rig.Ids[0].Slot, n, cold, m.At(1895, 2000)) ? "bumped" : "stopped";
            }

            string seen = $"{Try(60, true, 12)}, {Try(60, false, 12)}, {Try(24, true, 20)}, {Try(24, false, 20)}";
            return (seen == "bumped, stopped, stopped, stopped", seen);
        }),
        ("one member is boxed in", () =>
        {
            var m = new Map().Box(700, 2300, 900, 2310).Box(700, 2390, 900, 2400).Box(700, 2300, 710, 2400).Box(890, 2300, 900, 2400).Seed(800, 2350);
            using var rig = new Rig(m.Build(), Pack(m, 800, 2220, 7).Append(m.At(800, 2350)));
            rig.Order(m.At(3000, 2000));
            rig.Run(1200);
            int there = Enumerable.Range(0, 7).Count(i => Vector3.Distance(rig.Pos(i), m.At(3000, 2000)) < 120);
            float left = Vector3.Distance(rig.Pos(7), m.At(800, 2350));
            return (there == 7 && left < 120, $"{there} of 7 arrived, the boxed one moved {left:0}");
        }),
        ("a door shuts behind the first half", () =>
        {
            var open = new Map().Box(1900, 1200, 1960, 1950).Box(1900, 2050, 1960, 2800);
            var shut = new Map().Box(1900, 1200, 1960, 2800);
            using var rig = new Rig(open.Build(), Enumerable.Range(0, 8).Select(i => open.At(700 + i * 25, 2000)));
            rig.Order(open.At(3000, 2000));
            for (int t = 0; t < 900 && rig.Ids.Select((_, i) => rig.Pos(i).X).Count(x => x > open.X0 + 1975) < 4; t++) rig.Run(1);
            rig.Change(shut.Build());
            rig.Run(1600);
            return (rig.Arrived(open.At(3000, 2000)), $"arrived {rig.Arrived(open.At(3000, 2000))}, sides {rig.Sides(open.X0 + 1930, open.Z0 + 1900)}");
        }),
        ("walls come up between the halves and ahead", () =>
        {
            var open = new Map();
            var shut = new Map().Box(1300, 1500, 1340, 2900).Box(1900, 1100, 1960, 2500);
            using var rig = new Rig(open.Build(), Enumerable.Range(0, 8).Select(i => open.At(700 + i * 25, 2000)));
            rig.Order(open.At(3600, 2000));
            for (int t = 0; t < 900 && rig.Ids.Select((_, i) => rig.Pos(i).X).Count(x => x > open.X0 + 1360) < 4; t++) rig.Run(1);
            rig.Change(shut.Build());
            rig.Run(1700);
            string s = rig.Sides(open.X0 + 1930, open.Z0 + 1800);
            return (Same(s) && rig.Arrived(open.At(3600, 2000)), $"arrived {rig.Arrived(open.At(3600, 2000))}, sides {s}");
        }),
        ("a spot on the way snags the large one", () => Snagged(40)),
        ("a snag, checked 20 m ahead", () => Snagged(20)),
        ("a snag, checked 100 m ahead", () => Snagged(100)),
        ("a snag, checked 400 m ahead", () => Snagged(400)),
        ("a long trip over ground that loads on the way", () => Long(sync: true)),
        ("the same with searches on their own threads", () => Long(sync: false)),
        ("a long trip by road", () => Long(sync: true, road: true)),
        ("at twenty times the speed", () => Long(sync: true, fast: true)),
        ("a pocket on the way", () => Region([(7000, 3500, 7060, 11000), (3000, 3500, 7060, 3560), (3000, 10940, 7060, 11000)], (800, 7000), (16000, 7000), 23500)),
        ("a long wall with one way round", () => Region([(7000, 2000, 7060, 18000)], (3000, 9000), (15000, 9000), 21500)),
        ("two pockets in a row", () => Region([(5500, 5000, 5560, 11000), (3000, 5000, 5560, 5060), (3000, 10940, 5560, 11000),
            (11500, 1500, 11560, 9000), (8000, 8940, 11560, 9000)], (800, 7500), (16500, 7000), 24000)),
        ("a pocket, searches on their own threads", () => Region([(7000, 3500, 7060, 11000), (3000, 3500, 7060, 3560), (3000, 10940, 7060, 11000)], (800, 7000), (16000, 7000), 24500, sync: false)),
        ("saved: a pocket that is gone later", () => Again([(7000, 3500, 7060, 11000), (3000, 3500, 7060, 3560), (3000, 10940, 7060, 11000)], (800, 7000), (16000, 7000), [])),
        ("saved: a long wall with a gap later", () => Again([(7000, 2000, 7060, 18000)], (3000, 9000), (15000, 9000), [(7000, 2000, 7060, 8800), (7000, 8900, 7060, 18000)])),
        ("saved: a gap only people fit through", () => Again([(7000, 2000, 7060, 8960), (7000, 8984, 7060, 18000)], (3000, 9000), (15000, 9000), [(7000, 2000, 7060, 8960), (7000, 8984, 7060, 18000)], first: 20)),
        ("group speed: a slow one starts at the back", () => Paced(i => i == 0 ? 180 : 268, i => i == 0 ? 0 : 100 + i * 12)),
        ("group speed: the fast one starts at the back", () => Paced(i => i == 0 ? 268 : 180, i => i == 0 ? 0 : 100 + i * 12)),
        ("group speed: human pace, mixed", () => Paced(i => 70 + i * 8, i => (i * 5 % 8) * 24)),
        ("group speed: one is held up for 4 s", () => Paced(i => 200 + i * 5, i => i * 12, held: true)),
        ("pack garru: beside the squad", () => Garru(0, 20)),
        ("pack garru: beside the squad, slow to speed up", () => Garru(0, 4)),
        ("ghosts: one for each group", () =>
        {
            Ghosts.Show = true;
            (Options.GhostCount, Options.SendsScout, Options.CheckMetres) = (1, false, 100);
            var m = new Map();
            using var rig = new Rig(m.Build(), Pack(m, 800, 1000, 4).Concat(Pack(m, 800, 3000, 4)), race: i => i == 7 ? Rig.Race("garru", 7) : Rig.Race("human"));
            rig.Order(m.At(3800, 2000));
            rig.Run(120);
            var seen = GroupRoutes.GhostsOf(rig.World, [.. GroupRoutes.GroupsOf(rig.World)]);
            float front = Enumerable.Range(0, 8).Max(i => rig.Pos(i).X);
            var places = Ghosts.Places([], seen, 1).ToList();
            rig.Run(1500);
            int after = GroupRoutes.GhostsOf(rig.World, [.. GroupRoutes.GroupsOf(rig.World)]).Length;
            return (seen.Length == 2 && seen.Max(g => g.Radius) == 7 && seen.All(g => g.At.X > front + 300) && places.Count == 2 && after == 0,
                $"{seen.Length} shown, {string.Join(" and ", seen.Select(g => $"{(g.At.X - front) / 10:0} m ahead with radius {g.Radius}"))}; {after} after arriving");
        }),
        ("ghosts: five on a winding path, and a scout", Spaced),
        ("ghosts: along a road, 100 m", () => OnRoad(100)),
        ("ghosts: along a road, 300 m", () => OnRoad(300)),
        ("zones: those the ghosts need", () => Zones(false)),
        ("zones: those the ghosts need, by road", () => Zones(true)),
        ("ghosts: the way is cut behind the farthest, 1 ghost", () => Cut(1)),
        ("ghosts: the way is cut behind the farthest, 5 ghosts", () => Cut(5)),
        ("run: fast members pull ahead", () => Running(true)),
        ("run: held back with the setting off", () => Running(false)),
        ("pack garru: same acceleration", () => Garru(0, 4, same: true)),
        ("pack garru: very slow to speed up", () => Garru(0, 2)),
        ("pack garru: beside the squad, most slowdown 100% at 20 m", () => Tuned(100, 20)),
        ("pack garru: beside the squad, no slowdown", () => Tuned(0, 40)),
        ("pack garru: 40 m behind when ordered", () => Garru(400, 20)),
        ("group speed: the slowest is held up for 4 s", () => Paced(i => i == 3 ? 180 : 268, i => i * 12, held: true)),
        ("group speed: one is boxed in", () =>
        {
            var m = new Map().Box(700, 2300, 900, 2310).Box(700, 2390, 900, 2400).Box(700, 2300, 710, 2400).Box(890, 2300, 900, 2400).Seed(800, 2350);
            using var rig = new Rig(m.Build(), Pack(m, 800, 2220, 7).Append(m.At(800, 2350)));
            for (int i = 0; i < 8; i++) (rig.Cold(i).RunSpeed, rig.Cold(i).SpeedGroup) = (SpeedMode.Group, 1);
            rig.Order(m.At(3000, 2000));
            int t = 0;
            for (; t < 1500 && Enumerable.Range(0, 7).Any(i => Vector3.Distance(rig.Pos(i), m.At(3000, 2000)) > 120); t++) rig.Run(1);
            return (t < 850, $"the other seven arrived after {t} ticks (at full speed about 670)");
        }),
        ("orders changed on the way", () =>
        {
            var m = new Map().Box(1900, 1500, 1960, 2500);
            using var rig = new Rig(m.Build(), Pack(m, 800, 2000), sync: false);
            for (int k = 0; k < 12; k++) { rig.Order(m.At(3000 - k * 60, 1500 + k * 90)); rig.Run(k * 7 % 30); Thread.Sleep(2); }
            rig.Order(m.At(3000, 2000));
            for (int k = 0; k < 1100; k++) { rig.Run(1); if (k % 10 == 0) Thread.Sleep(1); }
            return (rig.Arrived(m.At(3000, 2000)), $"arrived {rig.Arrived(m.At(3000, 2000))}");
        }),
    ];

    public static void Probe()
    {
        var m = new Map();
        float[] xs = [0, 1900, 2100, 4608], zs = [0, 2700, 2900, 4608];
        var mesh = Cells.Mesh(m, xs, zs, (i, j) => (true, i == 1 && j != 1 ? NavArea.WaterDeep : NavArea.Ground, null));
        using var rig = new Rig(mesh, Pack(m, 800, 2000));
        for (int i = 0; i < 8; i++) rig.Cold(i).WaterTime = new(1, 1, 1.2f);
        rig.Order(m.At(3200, 2000));
        for (int k = 0; k < 6; k++)
        {
            rig.Run(k == 0 ? 3 : 60);
            for (int i = 0; i < 8; i += 5)
            {
                var n = rig.World.Characters.Next[rig.Ids[i].Slot]; var c = rig.Cold(i);
                Console.WriteLine($"t{rig.World.Tick} m{i} at {n.Position.X - m.X0:0},{n.Position.Z - m.Z0:0} max {n.MaxSpeed} v {n.Velocity.Length():0.0} water {c.WaterState} {c.WaterTime} f {c.WaterFactor} path {string.Join(" ", c.Path.Select(p => $"{p.X - m.X0:0},{p.Z - m.Z0:0}"))}");
            }
        }
    }

    /// <summary>A trip in Group speed round a corner; how far the last is behind the first over its middle and last thirds.</summary>
    static (bool, string) Paced(Func<int, float> speed, Func<int, float> ahead, bool held = false)
    {
        var m = new Map().Box(2000, 0, 2060, 2600);
        using var rig = new Rig(m.Build(), Enumerable.Range(0, 8).Select(i => m.At(500 + ahead(i), 2000 + i % 3 * 12)), speed: speed);
        for (int i = 0; i < 8; i++) (rig.Cold(i).RunSpeed, rig.Cold(i).SpeedGroup) = (SpeedMode.Group, 1);
        var goal = m.At(4300, 1000);
        rig.Order(goal);
        var spreads = new List<float>();
        int t = 0;
        for (; t < 3000 && !rig.Arrived(goal, 120); t++)
        {
            // Nearly stopped for four seconds, as by a crowd in a doorway.
            if (held && t == 60) rig.Cold(3).SpeedCaps.Set("test.held", 5);
            if (held && t == 180) rig.Cold(3).SpeedCaps.Remove("test.held");
            rig.Run(1);
            var left = Enumerable.Range(0, 8).Select(i => WayLeft(rig.Pos(i))).ToList();
            spreads.Add(left.Max() - left.Min());
        }

        float WayLeft(Vector3 p)
        {
            var corner = m.At(2030, 2620);
            return p.X < corner.X ? Vector3.Distance(p, corner) + Vector3.Distance(corner, goal) : Vector3.Distance(p, goal);
        }

        float start = spreads[0], middle = spreads.Skip(t / 3).Take(t / 3).Average(), end = spreads.Skip(t * 2 / 3).Take(t / 4).Average();
        if (held) Console.WriteLine("    first to last each 2 s from then, m: " + string.Join(" ", spreads.Skip(181).Where((_, k) => k % 60 == 0).Select(d => $"{d / 10:0}")));
        return (rig.Arrived(goal, 120) && (held ? spreads.Skip(t - 90).Min() < spreads.Max() / 2 : end < 130), $"first to last {start / 10:0} m at the start, {middle / 10:0} m midway, {end / 10:0} m late, {t} ticks");
    }

    /// <summary>Two walls to wind round: the ghosts' spacing along the way, and the scout's trip on the order.</summary>
    static (bool, string) Spaced()
    {
        (Options.GhostCount, Options.SendsScout, Options.CheckMetres) = (5, true, 150);
        try
        {
            var m = new Map().Box(1300, 1000, 1360, 2600).Box(1800, 1500, 1860, 4600);
            using var rig = new Rig(m.Build(), Pack(m, 800, 2000));
            rig.Order(m.At(3800, 2000));
            int sent = 0, gone = 0;
            float scouted = 0, uneven = 0;
            Vector3? last = null;
            for (int t = 1; t <= 1100; t++)
            {
                rig.Run(1);
                if (GroupRoutes.GroupsOf(rig.World).FirstOrDefault() is not { Ghosts.Count: 5 } g) continue;

                if (g.Scout is { } scout)
                {
                    if (sent == 0) sent = t;
                    if (last is { } l) scouted += Vector3.Distance(l, scout.At);
                    last = scout.At;
                }
                else if (sent > 0 && gone == 0) gone = t;

                if (t < sent + 60 || sent == 0 || g.Checked is null) continue;

                var ways = g.Ghosts.Select(x => x.Way(g.Checked!, g.CheckLengths)).ToList();
                float gap = (ways[0] - ways[4]) / 4;
                for (int i = 1; i < 5; i++) uneven = MathF.Max(uneven, MathF.Abs(ways[i - 1] - ways[i] - gap));
            }

            float speed = scouted / Math.Max(1, gone - sent) * 30, top = Enumerable.Range(0, 8).Max(i => rig.World.Characters.Next[rig.Ids[i].Slot].MaxSpeed);
            return (sent > 0 && gone > sent && uneven < 15 && MathF.Abs(speed / top - 1.5f) < 0.15f,
                $"spacing off by at most {uneven / 10:0.0} m; scout sent at tick {sent}, gone at {gone}, {speed / top:0.00} times the top speed over {scouted / 10:0} m");
        }
        finally { (Options.GhostCount, Options.SendsScout, Options.CheckMetres) = (8, true, 400); }
    }

    /// <summary>A long trip where only the zones asked for load, each some seconds later: how far the farthest ghost keeps ahead at 400 m.</summary>
    static (bool, string) Zones(bool road)
    {
        Options.CheckMetres = 400;
        try
        {
            var m = new Map();
            using var rig = new Rig(s_strip[0], Pack(m, 800, 2000), speed: _ => 268);
            if (road)
            {
                var points = Enumerable.Range(0, 27).Select(k => m.At(600 + k * 600, 2000 + 1200 * MathF.Sin(k * MathF.PI / 26))).ToList();
                rig.Nav.Roads = new Meitou.Simulation.Towns.RoadNetwork([new("road", 80, 1, 2, 16500, points)]);
                for (int i = 0; i < 8; i++) rig.Cold(i).RoadPreference = 0.3f;
            }
            var goal = m.At(4608 * 3 + 2000, 2000);
            rig.Order(goal);
            var asked = new Dictionary<int, int>();
            var ahead = new List<float>();
            for (int t = 0; t < 3000 && !rig.Arrived(goal, 30); t++)
            {
                rig.Run(1);
                foreach (var z in rig.Nav.RouteZones(TimeSpan.FromSeconds(30)).Distinct().Where(z => z.Y == Map.Zone.Y)) asked.TryAdd(z.X - Map.Zone.X, t);
                for (int k = 1; k < 4; k++)
                {
                    if (!asked.TryGetValue(k, out int at) || t != at + 90) continue;

                    rig.Nav.SetWorld(rig.Nav.World.With(s_strip[k]));
                    rig.World.Commands.Enqueue(new RepathCommand { Zones = new HashSet<ZoneCoordinate> { new(Map.Zone.X + k, Map.Zone.Y) }, Tick = rig.World.Tick });
                }

                float front = Enumerable.Range(0, 8).Max(i => rig.Pos(i).X);
                if (t > 150 && goal.X - front > 4200 && GroupRoutes.GroupsOf(rig.World).FirstOrDefault() is { Ghosts.Count: > 0 } g)
                    ahead.Add(Vector3.Distance(g.Ghosts[0].At, rig.Pos(Enumerable.Range(0, 8).MaxBy(i => rig.Pos(i).X))));
            }

            ahead.Sort();
            return (rig.Arrived(goal, 30) && ahead.Count > 0 && ahead[ahead.Count / 20] > 2000, $"arrived {rig.Arrived(goal, 30)}; zones asked for at ticks {string.Join(", ", asked.OrderBy(a => a.Key).Select(a => $"{a.Key}: {a.Value}"))}; "
                + $"farthest ghost {ahead[0] / 10:0} m ahead at least, {ahead[ahead.Count / 20] / 10:0} m in 95% of the time, {ahead[ahead.Count / 2] / 10:0} m mostly");
        }
        finally { Options.CheckMetres = 400; }
    }

    /// <summary>A road trip over loaded ground: how far ahead of the front the farthest ghost is, along the way.</summary>
    static (bool, string) OnRoad(int metres)
    {
        (Options.CheckMetres, Options.SendsScout) = (metres, true);
        try
        {
            var m = new Map();
            using var rig = new Rig(null, Pack(m, 800, 2000), speed: _ => 268);
            rig.Nav.SetWorld(s_strip.Aggregate(NavWorld.Empty, (w, z) => w.With(z)));
            var points = Enumerable.Range(0, 27).Select(k => m.At(600 + k * 600, 2000 + 1200 * MathF.Sin(k * MathF.PI / 26))).ToList();
            rig.Nav.Roads = new Meitou.Simulation.Towns.RoadNetwork([new("road", 80, 1, 2, 16500, points)]);
            for (int i = 0; i < 8; i++) rig.Cold(i).RoadPreference = 0.3f;
            rig.Order(m.At(4608 * 3 + 2000, 2000));
            var ahead = new List<float>();
            int scouts = 0;
            Ghost? last = null;
            for (int t = 0; t < 1200; t++)
            {
                rig.Run(1);
                if (GroupRoutes.GroupsOf(rig.World).FirstOrDefault() is not { Ghosts.Count: > 0 } g) continue;
                if (g.Scout is { } s && s != last) (last, scouts) = (s, scouts + 1);
                if (t > 60) ahead.Add(Vector3.Distance(g.Ghosts[0].At, rig.Pos(Enumerable.Range(0, 8).MaxBy(i => rig.Pos(i).X))));
            }

            ahead.Sort();
            return (ahead[ahead.Count / 20] > metres * 7, $"farthest ghost {ahead[0] / 10:0} m ahead at least, {ahead[ahead.Count / 20] / 10:0} m in 95% of the time, {ahead[ahead.Count / 2] / 10:0} m mostly; {scouts} scouts");
        }
        finally { (Options.CheckMetres, Options.SendsScout) = (400, true); }
    }

    /// <summary>A spot starts to stop the large one after the farthest ghost has passed it: how far off the front is when the group turns away.</summary>
    static (bool, string) Cut(int ghosts)
    {
        (Options.GhostCount, Options.SendsScout) = (ghosts, true);
        var m = new Map().Box(1900, 1200, 1960, 1985).Box(1900, 2015, 1960, 2600).Box(1900, 2630, 1960, 4600);
        using var rig = new Rig(m.Build(), Pack(m, 800, 2000), race: i => i == 7 ? Rig.Race("garru", 7) : Rig.Race("human"));
        try
        {
            rig.Order(m.At(3000, 2000));
            float front = 0, found = -1;
            int scouts = 0;
            Ghost? last = null;
            for (int t = 0; t < 1500; t++)
            {
                rig.Run(1);
                front = Enumerable.Range(0, 8).Max(i => rig.Pos(i).X) - m.X0;
                var g = GroupRoutes.GroupsOf(rig.World).FirstOrDefault();
                if (g?.Scout is { } s && s != last) (last, scouts) = (s, scouts + 1);
                if (Snag.At is null && g is not null && found < 0 && front > 1100) Snag.At = m.At(1930, 2000);
                if (found < 0 && g?.Snags.Count > 0) found = 1930 - front;
            }

            return (rig.Arrived(m.At(3000, 2000)) && (ghosts == 1 || found > 200), $"found {found / 10:0} m before it, {scouts} scouts sent, arrived {rig.Arrived(m.At(3000, 2000))}");
        }
        finally
        {
            Snag.At = null;
            (Options.GhostCount, Options.SendsScout) = (8, true);
        }
    }

    static (bool, string) Snagged(int metres)
    {
        Options.CheckMetres = metres;
        var m = new Map().Box(1900, 1200, 1960, 1985).Box(1900, 2015, 1960, 2600).Box(1900, 2630, 1960, 4600);
        using var rig = new Rig(m.Build(), Pack(m, 800, 2000), race: i => i == 7 ? Rig.Race("garru", 7) : Rig.Race("human"));
        Snag.At = m.At(1930, 2000);
        try
        {
            rig.Order(m.At(3000, 2000));
            rig.Run(1500);
        }
        finally { Snag.At = null; }
        string s = rig.Sides(m.X0 + 1930, m.Z0 + 2300);
        return (rig.Trails.All(t => t.First(p => p.X > m.X0 + 1930).Z > m.Z0 + 2500) && rig.Arrived(m.At(3000, 2000)), $"arrived {rig.Arrived(m.At(3000, 2000))}, gap taken {string.Join(",", rig.Trails.Select(t => (t.First(p => p.X > m.X0 + 1930).Z - m.Z0).ToString("0")))}");
    }

    /// <summary>Four fast and four slow members on one order in Run: how far each kind gets in 10 s.</summary>
    static (bool, string) Running(bool free)
    {
        Options.FreeRun = free;
        var m = new Map().Box(2000, 0, 2060, 1500);
        using var rig = new Rig(m.Build(), Pack(m, 500, 2000), speed: i => i < 4 ? 220 : 130);
        for (int i = 0; i < 8; i++) (rig.Cold(i).RunSpeed, rig.Cold(i).SpeedGroup) = (SpeedMode.Free, -1);
        rig.Order(m.At(4300, 2000));
        rig.Run(300);
        float fast = Enumerable.Range(0, 4).Average(i => rig.Pos(i).X - m.X0 - 506), slow = Enumerable.Range(4, 4).Average(i => rig.Pos(i).X - m.X0 - 506);
        return (free == fast > 2000, $"in 10 s the fast went {fast / 10:0} m, the slow {slow / 10:0} m (at top speed 220 and 130)");
    }

    static (bool, string) Tuned(int most, int at)
    {
        (Options.MostSlowdown, Options.MostSlowdownMetres) = (most, at);
        return Garru(0, 4);
    }

    /// <summary>Six people and two slow Garru that start <paramref name="behind"/> units behind them, round a few corners.</summary>
    static (bool, string) Garru(float behind, float acceleration, bool same = false)
    {
        var m = new Map().Box(1500, 0, 1560, 2300).Box(2300, 1700, 2360, 4608).Box(3100, 0, 3160, 2300);
        Acceleration.SameForAll = same;
        using var rig = new Rig(m.Build(), Enumerable.Range(0, 8).Select(i => i < 6 ? m.At(700 + i * 15, 2000 + i % 3 * 12) : m.At(690 - behind, 2000 + (i - 6) * 30)),
            speed: i => i < 6 ? 220 : 130, race: i => i < 6 ? Rig.Race("human") with { PathfindAcceleration = 24 } : Rig.Race("garru", 7) with { PathfindAcceleration = acceleration });
        for (int i = 0; i < 8; i++) (rig.Cold(i).RunSpeed, rig.Cold(i).SpeedGroup) = (SpeedMode.Group, 1);
        var goal = m.At(4300, 2000);
        rig.Order(goal);
        var gaps = new List<float>();
        while (gaps.Count < 3000 && !Enumerable.Range(0, 6).Any(i => Vector3.Distance(rig.Pos(i), goal) < 150))
        {
            rig.Run(1);
            gaps.Add(Enumerable.Range(0, 6).Average(i => rig.Pos(i).X) - Math.Min(rig.Pos(6).X, rig.Pos(7).X));
        }

        // Nobody runs off either: the people arrive within 30 m of each other.
        float first = Enumerable.Range(0, 6).Max(i => rig.Pos(i).X), last = Enumerable.Range(0, 6).Min(i => rig.Pos(i).X);
        return (gaps[^1] < 150 && first - last < 300, $"people within {(first - last) / 10:0} m; Garru behind by, m each 3 s: {string.Join(" ", gaps.Where((_, k) => k % 90 == 0).Select(g => $"{g / 10:0}"))}; at the end {gaps[^1] / 10:0}, {gaps.Count} ticks");
    }

    static (bool, string) House(bool animal, bool wayRound, string expected)
    {
        var m = new Map();
        float[] xs = [0, 1900, 2100, 4608], zs = wayRound ? [0, 1960, 2040, 2700, 2900] : [0, 1960, 2040, 2700];
        var mesh = Cells.Mesh(m, xs, zs, (i, j) => (i != 1 || j is 1 or 3, NavArea.Ground, i == 1 && j == 1 ? "house" : null));
        using var rig = new Rig(mesh, Pack(m, 800, 2000), race: i => animal && i == 6 ? Rig.Race("garru", 7) : Rig.Race("human"));
        if (animal)
        {
            var looks = (Meitou.Data.Characters.CharacterAppearance)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Meitou.Data.Characters.CharacterAppearance));
            typeof(Meitou.Data.Characters.CharacterAppearance).GetProperty("Animal")!.SetValue(looks, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Meitou.Data.GameRecord)));
            rig.Cold(6).Appearance = looks;
        }
        rig.World.Fixtures._all.Add(new Fixture { Id = "house/door", Building = "house", Kind = FixtureKind.Door });
        rig.Order(m.At(3200, 2000));
        rig.Run(1500);
        string s = rig.Sides(m.X0 + 2000, m.Z0 + 2690);
        if (Environment.GetEnvironmentVariable("DBG") is not null)
        {
            var c = rig.Cold(6);
            Console.WriteLine($"  animal {SquadRegistry.IsAnimal(c)} out {rig.World.Fixtures.DoorsByBuilding.Select(b => AnimalEntry.KeptOut(c, b.First())).FirstOrDefault()} in {rig.Nav.InteriorNear(m.At(2000, 2000), 5)}");
            var agent = NavAdapter.AgentFor(7, default, 0);
            var rules = new SearchRules(); rules.Buildings.Add("house");
            var r = rules.Run(() => rig.Nav.Exact(new NavQuery(rig.Nav.World, rig.Nav.Doors), m.At(800, 2000), m.At(3200, 2000), agent));
            Console.WriteLine($"  banned: {r.Found} {string.Join(" ", r.Points.Select(p => $"{p.X - m.X0:0},{p.Z - m.Z0:0}"))}");
        }
        return (s == expected && rig.Arrived(m.At(3200, 2000)), $"sides {s}, arrived {rig.Arrived(m.At(3200, 2000))}");
    }

    static readonly ZoneNavMesh[] s_strip = [.. Enumerable.Range(0, 4).Select(k =>
        k == 1 ? new Map(1).Box(1500, 1000, 1560, 3000).Build() : k == 2 ? new Map(2).Box(2000, 1500, 2060, 2600).Build() : new Map(k).Build())];

    /// <summary>Ticks a millisecond in the threaded trips: more is slower searches, in game time.</summary>
    static readonly int s_pace = int.Parse(Environment.GetEnvironmentVariable("PACE") ?? "5");

    static (bool, string) Long(bool sync, bool road = false, bool fast = false)
    {
        var m = new Map();
        using var rig = new Rig(s_strip[0], Pack(m, 800, 2000), speed: _ => 268, sync: sync);
        if (road)
        {
            // A road that swings wide to one side of the straight way.
            var points = Enumerable.Range(0, 27).Select(k => m.At(600 + k * 600, 2000 + 1200 * MathF.Sin(k * MathF.PI / 26))).ToList();
            rig.Nav.Roads = new Meitou.Simulation.Towns.RoadNetwork([new("road", 80, 1, 2, 16500, points)]);
            for (int i = 0; i < 8; i++) rig.Cold(i).RoadPreference = 0.3f;
        }
        if (fast) (rig.World.PhysicsSpeed, rig.Nav.GameSpeed) = (20, 20);
        var goal = m.At(4608 * 3 + 2000, 2000);
        rig.Order(goal);
        int next = 1;
        for (int t = 0; t < 14000 && !(next == 4 && rig.Arrived(goal, 30)); t++)
        {
            rig.Run(1);
            if (!sync && t % s_pace == 0) Thread.Sleep(1);
            if (next < 4 && t >= next * 120)
            {
                rig.Nav.SetWorld(rig.Nav.World.With(s_strip[next]));
                rig.World.Commands.Enqueue(new RepathCommand { Zones = new HashSet<ZoneCoordinate> { new(Map.Zone.X + next, Map.Zone.Y) }, Tick = rig.World.Tick });
                next++;
            }
        }
        if (Environment.GetEnvironmentVariable("DBG") is not null)
        {
            Console.WriteLine("  " + GroupRoutes.Describe(rig.World));
            for (int i = 0; i < 8; i++)
            {
                var c = rig.Cold(i); var n = rig.World.Characters.Next[rig.Ids[i].Slot];
                Console.WriteLine($"  m{i} {(CharacterTask)n.Task} {n.Position.X - m.X0:0},{n.Position.Z - m.Z0:0} v {n.Velocity.Length():0} path {string.Join(" ", c.Path.Skip(n.PathCursor).Take(6).Select(p => $"{p.X - m.X0:0},{p.Z - m.Z0:0}"))}");
            }
        }
        string a = rig.Sides(m.X0 + 4608 + 1530, m.Z0 + 2000), b = rig.Sides(m.X0 + 2 * 4608 + 2030, m.Z0 + 2000);
        return (Same(a) && Same(b) && rig.Arrived(goal), $"sides {a} {b}, highest {rig.Trails.Max(t => t.Max(p => p.Z)) - m.Z0:0}, widest apart {rig.Spread():0}, farthest left {rig.Ids.Select((_, i) => Vector3.Distance(rig.Pos(i), goal)).Max():0}");
    }

    /// <summary>What a trip starts with saved, and what it leaves.</summary>
    static byte[]? s_saved, s_after;
    static int s_count;
    static float s_walked;

    /// <summary>The same trip again with what the first one saved; then with the walls changed.</summary>
    static (bool, string) Again((float X0, float Z0, float X1, float Z1)[] walls, (float X, float Z) from, (float X, float Z) to,
        (float X0, float Z0, float X1, float Z1)[] changed, float first = 4, float second = 4)
    {
        try
        {
            var (a, one) = Region(walls, from, to, 99999, widest: first);
            (s_saved, int found, float walked) = (s_after, s_count, s_walked);
            float least = walked;

            // The second trip may try the other way round, of which the first saw nothing. The third knows both.
            var (b, two) = Region(walls, from, to, 99999, widest: first);
            (s_saved, float again) = (s_after, s_walked);
            least = MathF.Min(least, again);
            var (d, last) = Region(walls, from, to, 99999, widest: first);
            int kept = s_count;
            float third = s_walked;
            var (c, three) = Region(changed, from, to, 99999, widest: second);
            return (a && b && c && d && third <= least + 50, $"first {walked:0}, {found} saved | again {again:0} | third {third:0}, {kept} | changed {s_walked:0}, {s_count}\n      {one}\n      {two}\n      {last}\n      {three}");
        }
        finally { s_saved = null; }
    }

    /// <summary>
    /// A trip over 4 x 4 zones whose meshes load as in the game: round the walkers and along the routes asked for, one at a time, and go again
    /// behind them. The walls are unknown to the terrain grid. Fine: arrived within <paramref name="limit"/> units walked, which leaves no room for going back into a dead end.
    /// </summary>
    static (bool, string) Region((float X0, float Z0, float X1, float Z1)[] walls, (float X, float Z) from, (float X, float Z) to, float limit, bool sync = true, float? widest = null)
    {
        const int side = 4;
        const float size = WorldLayout.ZoneSize;
        var origin = new Map();
        var meshes = new Dictionary<ZoneCoordinate, ZoneNavMesh>();
        Parallel.For(0, side * side, k =>
        {
            int dx = k % side, dz = k / side;
            var map = new Map(dx, dz);
            foreach (var w in walls)
            {
                float x0 = MathF.Max(w.X0 - dx * size, -300), z0 = MathF.Max(w.Z0 - dz * size, -300), x1 = MathF.Min(w.X1 - dx * size, size + 300), z1 = MathF.Min(w.Z1 - dz * size, size + 300);
                if (x0 < x1 && z0 < z1) map.Box(x0, z0, x1, z1);
            }
            map.Seed(size - 100, size - 100).Seed(100, size - 100).Seed(size - 100, 100);
            var mesh = map.Build();
            lock (meshes) meshes[new(Map.Zone.X + dx, Map.Zone.Y + dz)] = mesh;
        });

        using var rig = new Rig(null, Pack(origin, from.X, from.Z, 4), speed: _ => 268, race: widest is { } wide ? i => Rig.Race("r", i == 0 ? wide : 4) : null, sync: sync);
        if (s_saved is { } bytes && Options.OneRoute) DeadEnds.Of(rig.World).Read(new MemoryStream(bytes));
        var goal = origin.At(to.X, to.Z);
        var loaded = NavWorld.Empty;
        void Load(bool one)
        {
            var near = new HashSet<ZoneCoordinate>();
            for (int i = 0; i < rig.Ids.Count; i++)
            {
                var p = rig.Pos(i);
                foreach (var z in meshes.Keys)
                    if (MathF.Abs((z.X - Map.Zone.X + 0.5f) * size - (p.X - origin.X0)) < size && MathF.Abs((z.Y - Map.Zone.Y + 0.5f) * size - (p.Z - origin.Z0)) < size) near.Add(z);
            }
            var wanted = near.Concat(rig.Nav._routeZones.Keys.Where(meshes.ContainsKey)).ToHashSet();
            foreach (var z in wanted)
            {
                if (loaded.Contains(z)) continue;
                loaded = loaded.With(meshes[z]);
                Changed(z);
                if (one) return;
            }
            foreach (var z in meshes.Keys)
                if (loaded.Contains(z) && !wanted.Contains(z) && rig.Ids.Select((_, i) => rig.Pos(i)).All(p =>
                    MathF.Max(MathF.Abs((z.X - Map.Zone.X + 0.5f) * size - (p.X - origin.X0)), MathF.Abs((z.Y - Map.Zone.Y + 0.5f) * size - (p.Z - origin.Z0))) > size * 1.6f))
                {
                    loaded = loaded.Without(z);
                    Changed(z);
                    if (one) return;
                }
        }
        void Changed(ZoneCoordinate z)
        {
            rig.Nav.SetWorld(loaded);
            rig.World.Commands.Enqueue(new RepathCommand { Zones = new HashSet<ZoneCoordinate> { z }, Tick = rig.World.Tick });
        }

        Load(one: false);
        rig.Order(goal);
        int t = 0;
        for (; t < 4500 && !rig.Arrived(goal, 40); t++)
        {
            rig.Run(1);
            if (!sync && t % s_pace == 0) Thread.Sleep(1);
            if (t % 20 == 19) Load(one: true);
            if (t % 300 == 0) rig.Nav._routeZones.Clear();
        }

        // Visits to each 400-unit square, a new one each time the walker comes back to it after leaving it well behind.
        int most = 0;
        float longest = 0;
        foreach (var trail in rig.Trails)
        {
            var visits = new Dictionary<(int, int), (int N, float Last)>();
            float along = 0;
            for (int k = 1; k < trail.Count; k++)
            {
                along += Vector3.Distance(trail[k - 1], trail[k]);
                var cell = ((int)((trail[k].X - origin.X0) / 400), (int)((trail[k].Z - origin.Z0) / 400));
                var (n, last) = visits.GetValueOrDefault(cell, (0, -9999));
                visits[cell] = (along - last > 1200 ? n + 1 : n, along);
                most = Math.Max(most, visits[cell].N);
            }
            longest = MathF.Max(longest, along);
        }
        if (Environment.GetEnvironmentVariable("DBG") is not null)
            Console.WriteLine("  " + string.Join(" ", rig.Trails[0].Where((_, k) => k % 90 == 0).Select(p => $"{p.X - origin.X0:0},{p.Z - origin.Z0:0}")));
        bool there = rig.Arrived(goal, 40);
        var after = new MemoryStream();
        DeadEnds.Of(rig.World).Write(after);
        s_after = after.ToArray();
        s_count = DeadEnds.Of(rig.World).Count;
        s_walked = longest;
        return (there && longest <= limit, $"arrived {there} after {t} ticks, walked {longest:0}, one place passed {most} times, widest apart {rig.Spread():0}");
    }
}
