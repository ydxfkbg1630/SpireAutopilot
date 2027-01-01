using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;

namespace SpireAutopilot;

// Exchange only the embedded solver's synchronous snapshot owner. Native
// LocalContext, room synchronization and detached searches keep their identities.
internal static class PartyCombatProjection
{
    [ThreadStatic] private static Player? actor;
    private static Type? installed;
    private static Func<Player?, Player?>? swap;
    internal static bool IsBot => actor != null;
    internal static Player? Owner(CombatState state) =>
        actor is { } p && ReferenceEquals(p.Creature.CombatState, state) ? p : GameAdapter.LocalCombatPlayer(state);

    internal static bool Poll(CoopSolver solver, ApiCombatFrame frame, int plays, out ApiCombatOption? move)
    {
        move = null;
        if (frame.Companion is not { } seat || !ReferenceEquals(seat.Creature.CombatState, frame.Battle)
            || OfficialSolver.EmbeddedController is not { } controller) return false;
        if (controller != installed)
        {
            installed = controller;
            swap = controller.Assembly.GetType("CombatSolver.CombatSeat")?
                .GetMethod("Swap", BindingFlags.Static | BindingFlags.NonPublic)?
                .CreateDelegate<Func<Player?, Player?>>();
        }
        if (swap is not { } bind) return false;
        var previous = actor;
        var captured = bind(seat);
        try
        {
            actor = seat;
            move = solver.Poll(frame, plays, out _);
            return true;
        }
        finally
        {
            actor = previous;
            bind(captured);
        }
    }
}
