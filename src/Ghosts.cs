using System.Numerics;
using Meitou.Modding;

namespace GroupPathfinding;

/// <summary>
/// Shows where each group's route is being tested as green spheres of the size of its largest member. The simulation publishes the places once a
/// tick; the frame only draws them.
/// </summary>
static class Ghosts
{
    const string Mesh = "group_pathfinding_ghost.mesh";

    /// <summary>A farther jump in a tick (units) is a new start of the test, not a move to draw in between.</summary>
    const float Jump = 100;

    /// <summary>Ticks after which places nobody renewed are no longer shown: another world was loaded.</summary>
    const int Stale = 60;

    public readonly record struct Ghost(string Id, Vector3 At, float Radius);

    sealed record Shown(long Tick, Ghost[] Before, Ghost[] Now);

    static volatile Shown s_shown = new(0, [], []);

    public static bool Show { get; set; }

    public static void Publish(long tick, Ghost[] ghosts) => s_shown = new Shown(tick, s_shown.Now, ghosts);

    public static void Draw(ModContext context, ModFrame frame)
    {
        var shown = s_shown;
        if (!Show || frame.TitleOpen || Math.Abs(frame.Snapshot.Tick - shown.Tick) > Stale) return;

        foreach (var (key, at) in Places(shown.Before, shown.Now, frame.Paused ? 1 : frame.Alpha))
            context.Meshes.Draw(key, [new ModMesh(Mesh, at)]);
    }

    /// <summary>Each ghost's sphere, standing on the ground, <paramref name="alpha"/> of the way from its last place to its new one.</summary>
    public static IEnumerable<(string Key, Matrix4x4 At)> Places(Ghost[] before, Ghost[] now, float alpha)
    {
        foreach (var ghost in now)
        {
            var at = ghost.At;
            foreach (var old in before)
                if (old.Id == ghost.Id && Vector3.Distance(old.At, at) < Jump) at = Vector3.Lerp(old.At, at, Math.Clamp(alpha, 0, 1));

            yield return (ghost.Id, Matrix4x4.CreateScale(ghost.Radius) * Matrix4x4.CreateTranslation(at + new Vector3(0, ghost.Radius, 0)));
        }
    }
}
