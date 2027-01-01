using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CombatSolver;

// Only snapshot importers consult the temporary owner. Host input, networking
// and LocalContext remain bound to the actual local player throughout.
internal static class CombatSeat
{
    [ThreadStatic] private static Player? selected;
    // Snapshot-only, just like the owner. The game thread computes the real
    // risk for each seat. Workers receive only the permitted slot/recipient IDs.
    [ThreadStatic] internal static (int Slot, ulong Recipient)[]? BloodTargets;

    internal static (int, ulong)[]? SwapBloodTargets((int, ulong)[]? next)
    {
        var previous = BloodTargets;
        BloodTargets = next;
        return previous;
    }

    internal static Player? Get(CombatState state) => selected is { } actor &&
        ReferenceEquals(actor.Creature.CombatState, state) ? actor : LocalContext.GetMe(state);

    internal static Player? Swap(Player? seat)
    {
        var previous = selected;
        selected = seat;
        return previous;
    }
}
