namespace GroupPathfinding;

/// <summary>What the player has set. Apart from the code that uses it, so the Settings screen works on any version of the game.</summary>
static class Options
{
    public static bool OneRoute { get; set; } = true;

    public static bool ChecksAhead { get; set; } = true;
    public static int CheckMetres { get; set; } = 400;
    public static int GhostCount { get; set; } = 8;
    public static bool SendsScout { get; set; } = true;

    public static bool SavesDeadEnds { get; set; } = true;

    public static bool Pace { get; set; } = true;
    public static int CatchUpMetres { get; set; } = 10;
    public static int TogetherMetres { get; set; } = 5;
    public static int MostSlowdown { get; set; } = 50;
    public static int MostSlowdownMetres { get; set; } = 50;
    public static bool FreeRun { get; set; } = true;
}
