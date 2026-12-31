using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal static partial class HexNativeActions
{
    private static bool partyBarrierInstalled;

    // ApplyForSearch has already verified the arena's private game assembly.
    // Its offline service treats one ready seat as the whole team. In StartTurn
    // that also skips every living player's pre-play phase when an ally is dead
    // or sitting out an extra turn. Use the real multiplayer barrier here.
    private static TeammateScopes SelectForTeammates(CombatState state, Player me)
    {
        if (!partyBarrierInstalled)
        {
            var barrier = AccessTools.DeclaredMethod(typeof(CombatManager),
                nameof(CombatManager.AllPlayersReadyToEndTurn), [typeof(CombatTurnState)]);
            new Harmony("local.spire.autopilot.hexarena.party").Patch(barrier,
                prefix: new HarmonyMethod(typeof(HexNativeActions), nameof(RequireEverySeat)));
            partyBarrierInstalled = true;
        }

        var scopes = new TeammateScopes(state.Players.Count - 1);
        try
        {
            var stack = RunManager.Instance.CardSelectorStack;
            foreach (var peer in state.Players)
            {
                // Peer choices affect this forecast only. They must never be
                // appended to the local player's replay or consume its windows.
                if (peer != me) scopes.Add(stack.PushSelector(peer, new Selector(peer, null, [])));
            }
            return scopes;
        }
        catch
        {
            scopes.Dispose();
            throw;
        }
    }

    private static bool RequireEverySeat(CombatTurnState __0, ref bool __result)
    {
        if (__0.State.Players.Count <= 1) return true;
        using (__0.ReadyLock.EnterScope())
            __result = __0.State.CurrentSide == CombatSide.Player &&
                __0.PlayersReadyToEndTurn.Count == __0.State.Players.Count;
        return false;
    }

    private sealed class TeammateScopes(int seats) : IDisposable
    {
        private readonly IDisposable[] scopes = new IDisposable[seats];
        private int count;
        internal void Add(IDisposable scope) => scopes[count++] = scope;
        public void Dispose()
        {
            while (count > 0) scopes[--count].Dispose();
        }
    }
}
