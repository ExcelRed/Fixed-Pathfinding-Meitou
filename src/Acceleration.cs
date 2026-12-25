using HarmonyLib;
using Meitou.Simulation.Movement;

namespace GroupPathfinding;

/// <summary>How fast characters speed up, and with it how sharply they turn: each race's own, or a person's for everyone.</summary>
static class Acceleration
{
    /// <summary>A person's, in units per second squared (the race value of 24, times 10).</summary>
    const float Human = 240;

    /// <summary>Everyone speeds up and turns as a person does.</summary>
    public static bool SameForAll { get; set; } = true;

    [HarmonyPatch(typeof(MovementSystem), nameof(MovementSystem.PathAcceleration))]
    public static class Patch
    {
        static void Postfix(ref float __result)
        {
            if (SameForAll) __result = Human;
        }
    }
}
