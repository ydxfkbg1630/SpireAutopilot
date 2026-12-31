using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Rooms;

namespace CombatSolver;

internal static partial class SolverController
{
#if SPIRE_EMBEDDED
    // Called on the game thread by both live search engines. Only the opening
    // search can relax its target. Repairs never receive a fresh allowance.
    private static Task<int>? StartPilotHpFloor(CombatState state, SearchPolicySnapshot policy,
        CancellationToken token, bool firstSearch)
    {
        if (PilotHpFloor is not { } estimate || !firstSearch || token.IsCancellationRequested
            || policy.FixedBudget || !policy.CanStopAtHpTarget || policy.AcceptableBattleHpLoss != 0
            || policy.TheftPolicy != null || state.Players.Count != 1
            || state.Players[0].PlayerCombatState?.TurnNumber != 1
            || state.Encounter?.RoomType is not (RoomType.Monster or RoomType.Elite)
            || state.RunState.CurrentRoom?.RoomType is not (RoomType.Monster or RoomType.Elite))
            return null;
        try { return estimate(state, token); }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[CombatSolver] HP estimate skipped: {ex.GetType().Name}");
            return null;
        }
    }
#endif

    // The isolated assembly has a private type identity. Pass only framework
    // values and the pending prediction, never game objects or model delegates.
    internal static (int RemainingLoss, Task<int>? Floor) CaptureHexHpTarget(
        CombatState state, SolverSettingsSnapshot settings, CancellationToken liveSearch)
    {
        if (state.Players.Count != 1 || !liveSearch.CanBeCanceled || !settings.StopAtAcceptableBattleHpLoss
            || state.Encounter?.RoomType == RoomType.Boss || state.RunState.CurrentRoom?.RoomType == RoomType.Boss)
            return default;
        if (settings.AcceptableBattleHpLoss == 0)
        {
#if SPIRE_EMBEDDED
            if (PilotHpFloor == null || _combat.SearchesStarted != 0) return default;
#else
            return default;
#endif
        }
        try
        {
            var policy = CaptureSearchPolicy(settings, state, includeTurnSetup: false,
                theftPolicy: ResolveTheftPolicy(state));
            // The arena has no proof of permanent growth or relic counter goals.
            // Preserve the full search if a victory needs those guarantees.
            if (policy.FixedBudget || !policy.CanStopAtHpTarget || policy.EffectiveHasGrowthTargets
                || policy.RelicTargets.Count != 0 || policy.TheftPolicy != null)
                return default;
            if (policy.AcceptableBattleHpLoss > 0)
                return (Math.Max(0, policy.AcceptableBattleHpLoss - BattleDamageTracker.Observe(state).HpLostSoFar), null);
#if SPIRE_EMBEDDED
            return (0, StartPilotHpFloor(state, policy, liveSearch, _combat.SearchesStarted == 0));
#else
            return default;
#endif
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[CombatSolver/Hex] HP target skipped: {ex.GetType().Name}");
            return default;
        }
    }
}
