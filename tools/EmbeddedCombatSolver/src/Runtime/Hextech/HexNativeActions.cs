using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace CombatSolver;

// Called exclusively inside HexArena. The native wrappers own resource spending,
// plays, history, pile movement and hooks. Never enqueue a live player action here.
internal static partial class HexNativeActions
{
    // Nonnegative targets index the current enemy list. -1 is untargeted, -2 self.
    // Other players use a combat ID, never a seat number or a network account ID.
    internal static int AllyIndex(uint id) => checked(-3 - (int)id);

    internal static Creature ResolveAlly(CombatState state, Player me, int index)
    {
        if (index <= -3 && state.GetCreature((uint)(-3 - index)) is
            { IsPlayer: true, IsAlive: true, Player: { PlayerCombatState: not null } player } body &&
            player != me && player.Creature == body && player.NetId != me.NetId && body.CombatState == state)
            return body;
        throw new InvalidOperationException("海克斯联机支援目标已失效");
    }

    internal static void Apply(CombatState state, Player me, int handIndex, int potionSlot, int targetIndex,
        List<int[]> choices)
        => ApplyForSearch(state, me, handIndex, potionSlot, targetIndex, choices, CancellationToken.None);

    internal static void ApplyForSearch(CombatState state, Player me, int handIndex, int potionSlot, int targetIndex,
        List<int[]> choices, CancellationToken cancellation, HexChoiceSearch? branch = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var manager = CombatManager.Instance;
        var turn = manager._turnState;
        if (!TestMode.IsOn || turn == null || !ReferenceEquals(turn.State, state) ||
            !ReferenceEquals(me.Creature.CombatState, state) || !LocalContext.IsMe(me) ||
            state.CurrentSide != CombatSide.Player || me.PlayerCombatState is not { } pcs ||
            manager.IsPaused || manager.IsOverOrEnding)
            throw new InvalidOperationException("Hextech simulation needs an active isolated player turn.");
        if (handIndex < -1 || potionSlot < -1 || (handIndex >= 0 && potionSlot >= 0))
            throw new ArgumentException("Invalid Hextech action indices.");
        EnsureCombatBoundary();
        using var teammates = state.Players.Count > 1 ? SelectForTeammates(state, me) : null;
        Creature? target = targetIndex switch
        {
            <= -3 => ResolveAlly(state, me, targetIndex),
            -2 => me.Creature,
            -1 => null,
            _ => state.Enemies[targetIndex]
        };
        var card = handIndex < 0 ? null : pcs.Hand.Cards[handIndex];
        var potion = potionSlot < 0 ? null : me.PotionSlots[potionSlot]
            ?? throw new InvalidOperationException("Empty simulated potion slot.");
        var stack = RunManager.Instance.CardSelectorStack;
        using var selection = stack.PushSelector(me, new Selector(me, card?.Id.Entry ?? potion?.Id.Entry, choices, branch));
        var previous = SynchronizationContext.Current;
        var pump = new SimulationContext { Cancellation = cancellation };
        SynchronizationContext.SetSynchronizationContext(pump);
        TaskHelper.UnobservedFault += pump.RecordFault;
        try
        {
            pump.Run(Execute(manager, turn, me, card, potion, target, cancellation));
        }
        catch (SimulationVictory) when (manager.IsEnding && !manager.IsAboutToLose && ReferenceEquals(turn, manager._turnState))
        {
            // Keep IsEnding and the pre-reward combat state visible to the evaluator.
        }
        finally
        {
            TaskHelper.UnobservedFault -= pump.RecordFault;
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static async Task Execute(CombatManager manager, CombatTurnState turn, Player me,
        CardModel? card, PotionModel? potion, Creature? target, CancellationToken cancellation)
    {
        var run = RunManager.Instance;
        run.ActionQueueSynchronizer.SetCombatState(ActionSynchronizerCombatState.PlayPhase);
        if (run.ActionExecutor.IsPaused) run.ActionExecutor.Unpause();
        if (card != null)
        {
            // PlayCardAction passes null even for TargetType.Self.
            if (target == me.Creature && card.TargetType == TargetType.Self) target = null;
            if (card.Owner != me || card.TargetType == TargetType.AnyAlly && target == me.Creature && me.RunState.Players.Count > 1 ||
                !card.CanPlayTargeting(target))
                throw new InvalidOperationException($"Illegal simulated play {card.Id.Entry}.");
            var (energy, stars) = await card.SpendResources();
            var resources = new ResourceInfo
            {
                EnergySpent = energy, EnergyValue = energy,
                StarsSpent = stars, StarValue = stars
            };
            await card.OnPlayWrapper(new BlockingPlayerChoiceContext(), target, false, resources,
                skipCardPileVisuals: true);
        }
        else if (potion != null)
        {
            if (target == null && potion.IsValidTarget(me.Creature)) target = me.Creature;
            if (potion.Owner != me || !me.CanUseOrRemovePotions || run.IsPotionUseLocked ||
                potion.Usage is not (PotionUsage.AnyTime or PotionUsage.CombatOnly) ||
                target is { IsPlayer: true } && target != me.Creature &&
                potion.TargetType == TargetType.AnyPlayer && !potion.CanThrowAtAlly() ||
                potion.IsQueued || potion.HasBeenRemovedFromState ||
                !potion.PassesCustomUsabilityCheck || !potion.IsValidTarget(target))
                throw new InvalidOperationException($"Illegal simulated potion {potion.Id.Entry}.");
            potion.IsQueued = true;
            await potion.OnUseWrapper(new BlockingPlayerChoiceContext(), target);
        }
        else
        {
            PlayerCmd.EndTurn(me, canBackOut: true);
        }

        // A forced pass or an ally-only extra turn can traverse multiple barriers
        // before this seat is playable again. There is no live turn-loop task here.
        for (int i = 0; turn.IsLive && !manager.IsEnding && manager.IsPlayerReadyToEndTurn(me); i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (me.Creature.IsDead) return;
            if (i == 16)
                throw new InvalidOperationException("Too many forced Hextech turn transitions.");
            var before = me.PlayerCombatState!.TurnNumber;
            // Forecast the conservative outcome: teammates spend no more cards or
            // potions. Native hooks still run for each seat in their usual order.
            foreach (var peer in turn.State.Players)
                if (peer != me) PlayerCmd.EndTurn(peer, canBackOut: true);
            var queues = run.ActionQueueSynchronizer;
            queues.SetCombatState(ActionSynchronizerCombatState.PreEndTurnPhaseOne);
            queues.SetCombatState(ActionSynchronizerCombatState.EndTurnPhaseOne);
            turn.EndingPlayerTurnPhaseOne = true;
            try
            {
                await manager.EndPlayerTurnPhaseOneInternal(turn);
            }
            finally
            {
                turn.EndingPlayerTurnPhaseOne = false;
            }
            if (manager.IsOverOrEnding) return;
            cancellation.ThrowIfCancellationRequested();
            foreach (var seat in turn.State.Players) manager.SetReadyToBeginEnemyTurn(seat);
            await manager.AfterAllPlayersReadyToBeginEnemyTurn(turn);
            if (manager.IsOverOrEnding) return;
            // SwitchFromPlayerToEnemySide may instead grant an extra player turn.
            cancellation.ThrowIfCancellationRequested();
            if (turn.State.CurrentSide == CombatSide.Enemy) await manager.StartTurn(turn);
            if (manager.IsOverOrEnding || me.Creature.IsDead) return;
            bool allyTurn = turn.PlayersTakingExtraTurn.Count > 0 && !turn.PlayersTakingExtraTurn.Contains(me);
            if (turn.State.CurrentSide != CombatSide.Player || !allyTurn && me.PlayerCombatState!.TurnNumber <= before)
                throw new InvalidOperationException("Simulated enemy turn did not resolve.");
            cancellation.ThrowIfCancellationRequested();
            await manager.StartTurn(turn);
            if (manager.IsOverOrEnding || me.Creature.IsDead) return;
            if (allyTurn && !manager.IsPlayerReadyToEndTurn(me))
                throw new InvalidOperationException("An ally-only turn incorrectly activated the local seat.");
        }
        if (!manager.IsOverOrEnding && !me.Creature.IsDead && (turn.State.CurrentSide != CombatSide.Player ||
            me.PlayerCombatState?.Phase != PlayerTurnPhase.Play || manager.IsExecutingCardOrPotionEffect(me)))
            throw new InvalidOperationException("Simulated action stopped before the next player decision.");
    }

    // Task.Yield is part of the game's phase-two transition. Drain continuations
    // on the arena thread; an unresolved UI/network wait invalidates this branch.
    private sealed class SimulationContext : SynchronizationContext
    {
        internal CancellationToken Cancellation { get; init; }
        private readonly Queue<(SendOrPostCallback Callback, object? State)> pending = new();
        private Exception? fault;

        internal void RecordFault(Exception error) => fault ??= error;

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (pending)
            {
                pending.Enqueue((d, state));
                Monitor.Pulse(pending);
            }
        }

        internal void Run(Task operation)
        {
            long deadline = Environment.TickCount64 + 1000;
            for (int i = 0; ; i++)
            {
                Cancellation.ThrowIfCancellationRequested();
                (SendOrPostCallback Callback, object? State) next;
                lock (pending)
                {
                    if (operation.IsCompleted && pending.Count == 0) break;
                    if (i >= 8192 || Environment.TickCount64 > deadline)
                        throw new TimeoutException("Hextech action exceeded the continuation budget.");
                    if (pending.Count == 0)
                    {
                        if (!Monitor.Wait(pending, 50) && !operation.IsCompleted)
                        {
                            Cancellation.ThrowIfCancellationRequested();
                            throw new TimeoutException("Hextech action is waiting for an external response.");
                        }
                        continue;
                    }
                    next = pending.Dequeue();
                }
                next.Callback(next.State);
            }
            operation.GetAwaiter().GetResult();
            if (fault != null) throw new InvalidOperationException("A Hextech combat hook failed.", fault);
        }
    }
}
