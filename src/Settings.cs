using Meitou.Modding;

namespace GroupPathfinding;

/// <summary>The mod's settings on the Settings screen's Mods page. They act at once.</summary>
public sealed class Settings
{
    [Setting("Keep groups on one route", Hint = "Characters who start a move order within 20 m of another member share one route for the whole trip, and "
        + "reroute together when one of them is blocked. Off: the game's own behaviour, from the next time a character looks for a path.")]
    public bool KeepTogether { get => Options.OneRoute; set => Options.OneRoute = value; }

    const string Ahead = "Route check";

    [Setting("Check the route ahead", SubGroup = Ahead, Header = true, Hint = "Tests the way ahead of the group's front for its largest member, and goes "
        + "round spots that would stop it. Needs \"Keep groups on one route\".")]
    public bool LookAhead { get => Options.ChecksAhead; set => Options.ChecksAhead = value; }

    [Setting("Check this far ahead (metres)", SubGroup = Ahead, VisibleWhen = nameof(LookAhead), Min = 20, Max = 400, Step = 10, Hint = "Farther finds "
        + "trouble earlier, for a little more work. Fast groups at high game speeds check farther than this when they need to.")]
    public int LookAheadDistance { get => Options.CheckMetres; set => Options.CheckMetres = value; }

    [Setting("Number of ghosts", SubGroup = Ahead, VisibleWhen = nameof(LookAhead), Min = 1, Max = 20, Hint = "How many places on each group's route are "
        + "tested at once. 1: only the farthest. More: the others are spaced evenly along the path between the group and the farthest one.")]
    public int GhostCount { get => Options.GhostCount; set => Options.GhostCount = value; }

    [Setting("Send a scout down new routes", SubGroup = Ahead, VisibleWhen = nameof(LookAhead), Hint = "After a move order or a reroute, one more ghost "
        + "runs down the route from the front member, at 1.5 times the fastest member's speed. It disappears at the distance set above.")]
    public bool SendScout { get => Options.SendsScout; set => Options.SendsScout = value; }

    [Setting("Show ghosts", SubGroup = Ahead, VisibleWhen = nameof(LookAhead), Hint = "Shows a green sphere for every ghost and scout, as big around as the "
        + "group's largest member.")]
    public bool ShowGhosts { get => Ghosts.Show; set => Ghosts.Show = value; }

    [Setting("Remember dead ends", Hint = "Keeps the dead ends your groups find in your save, by the size of character they stop, so later trips avoid "
        + "them. One on the best route is looked at again first, in case the way is open now. Off: they are forgotten after each trip.")]
    public bool SaveDeadEnds { get => Options.SavesDeadEnds; set => Options.SavesDeadEnds = value; }

    const string Pace = "Group speed";

    [Setting("Group speed waits for slow members", SubGroup = Pace, Header = true, Hint = "In Group speed, members ahead slow down so those behind can "
        + "catch up. Needs \"Keep groups on one route\". Off: the game's own Group speed.")]
    public bool PaceGroup { get => Options.Pace; set => Options.Pace = value; }

    [Setting("Start slowing down at (metres)", SubGroup = Pace, VisibleWhen = nameof(PaceGroup), Min = 1, Max = 50, Hint = "A member slows down once "
        + "they are farther than this ahead of the next member behind them.")]
    public int CatchUpDistance { get => Options.CatchUpMetres; set => Options.CatchUpMetres = value; }

    [Setting("Stop slowing down at (metres)", SubGroup = Pace, VisibleWhen = nameof(PaceGroup), Min = 1, Max = 50, Hint = "Once the next member "
        + "behind is closer than this, they go at the slowest member's top speed again. Keep it below \"Start slowing down at\".")]
    public int TogetherDistance { get => Options.TogetherMetres; set => Options.TogetherMetres = value; }

    [Setting("Maximum slowdown (%)", SubGroup = Pace, VisibleWhen = nameof(PaceGroup), Min = 0, Max = 100, Step = 5, Hint = "The most a member slows down, "
        + "compared with the slowest member's top speed. 0%: that speed. 50%: half of it. 100%: a complete stop.")]
    public int MaximumSlowdown { get => Options.MostSlowdown; set => Options.MostSlowdown = value; }

    [Setting("Reach maximum slowdown at (metres)", SubGroup = Pace, VisibleWhen = nameof(PaceGroup), Min = 5, Max = 200, Step = 5, Hint = "How far "
        + "ahead of the next member behind they must be to slow down by the maximum. The slowdown grows evenly up to there.")]
    public int MaximumSlowdownDistance { get => Options.MostSlowdownMetres; set => Options.MostSlowdownMetres = value; }

    [Setting("Run at full speed", Hint = "In Run, everyone goes at their own top speed, so fast members can pull ahead of slow ones, as in the original "
        + "game. Off: MeitouClient holds members at the front to about the slowest one's speed.")]
    public bool FreeRun { get => Options.FreeRun; set => Options.FreeRun = value; }

    [Setting("Same acceleration for everyone", Hint = "Everyone, animals too, speeds up and turns like a human. Off: each race's own acceleration.")]
    public bool SameAcceleration { get => Acceleration.SameForAll; set => Acceleration.SameForAll = value; }
}
