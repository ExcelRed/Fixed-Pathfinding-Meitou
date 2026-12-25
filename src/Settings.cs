using Meitou.Modding;

namespace GroupPathfinding;

/// <summary>The mod's settings on the Settings screen's Mods page. They act at once.</summary>
public sealed class Settings
{
    [Setting("Keep groups on one route", Hint = "Characters who start a move order within 20 m of another member share one route for the whole trip, and "
        + "reroute together when one of them is blocked. Off: the game's own behaviour, from the next time a character looks for a path.")]
    public bool KeepTogether { get => GroupRoutes.Enabled; set => GroupRoutes.Enabled = value; }

    [Setting("Check the route ahead", Hint = "Tests the way a short distance ahead of the group's front for its largest member, and goes round spots "
        + "that would stop it.")]
    public bool LookAhead { get => GroupRoutes.ChecksAhead; set => GroupRoutes.ChecksAhead = value; }

    [Setting("Group speed waits for slow members", Hint = "In Group speed, the member at the back goes at full speed. Anyone over 5 m ahead of the member behind "
        + "them slows down, more the bigger the gap, until it is under 2 m; then they go at the slowest member's top speed. Needs \"Keep groups on one "
        + "route\". Off: the game's own Group speed.")]
    public bool PaceGroup { get => GroupPace.Enabled; set => GroupPace.Enabled = value; }

    [Setting("Same acceleration for everyone", Hint = "Everyone, animals too, speeds up and turns like a human. Off: each race's own acceleration.")]
    public bool SameAcceleration { get => Acceleration.SameForAll; set => Acceleration.SameForAll = value; }
}
