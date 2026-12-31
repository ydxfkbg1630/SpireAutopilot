using System.Reflection;
using System.Runtime.Loader;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

internal static partial class HexNativeActions
{
    private sealed class SimulationVictory : Exception { }
    private static bool boundaryInstalled;

    // Native turn phases check victory internally, e.g. after a burn tick. Stop
    // exactly where the game has declared victory, before room exit, healing,
    // rewards, replay writing, achievements or any save operation can run.
    private static void EnsureCombatBoundary()
    {
        if (boundaryInstalled) return;
        var arena = AssemblyLoadContext.GetLoadContext(typeof(HexNativeActions).Assembly);
        if (arena?.Name != "SpireAutopilot.HexArena" ||
            arena != AssemblyLoadContext.GetLoadContext(typeof(CombatManager).Assembly))
            throw new InvalidOperationException("Combat termination must be isolated from the running game.");
        var end = typeof(CombatManager).GetMethod(nameof(CombatManager.EndCombatInternal),
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null, [typeof(CombatTurnState)], null)
            ?? throw new MissingMethodException(typeof(CombatManager).FullName, "EndCombatInternal(CombatTurnState)");
        var prefix = typeof(HexNativeActions).GetMethod(nameof(StopAtVictory), BindingFlags.NonPublic | BindingFlags.Static)!;
        new Harmony("local.spire.autopilot.hexarena.victory").Patch(end, prefix: new HarmonyMethod(prefix));
        boundaryInstalled = true;
    }

    private static bool StopAtVictory(ref Task __result)
    {
        __result = Task.FromException(new SimulationVictory());
        return false;
    }
}
