using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed class HexRouteStep(SolverResult result, HexMove move, LiveCombatStamp stamp, Creature[] enemies)
{
    internal SolverResult Result { get; } = result;
    internal bool IsCurrent(CombatState state) =>
        !SolverController.IsMultiplayerSession && state.Players.Count == 1 &&
        CombatManager.Instance.IsInProgress && !CombatManager.Instance.IsOverOrEnding &&
        ReferenceEquals(state, CombatManager.Instance.DebugOnlyGetState()) &&
        !RunManager.Instance.IsPaused && RunManager.Instance.ActionQueueSet.IsEmpty &&
        RunManager.Instance.ActionExecutor.CurrentlyRunningAction == null &&
        !CombatManager.Instance.PlayerActionsDisabled && LiveCombatStamp.Capture(state) == stamp;

    internal static HexRouteStep Create(SolverSearchSession session, HexMove next, TimeSpan elapsed)
    {
        var state = session.State;
        if (state.Players.Count != 1 || SolverController.IsMultiplayerSession ||
            LocalContext.GetMe(state) is not { Creature.IsAlive: true, PlayerCombatState: { Phase: PlayerTurnPhase.Play } pcs } player ||
            pcs.TurnNumber != session.StartTurnNumber || state.CurrentSide != CombatSide.Player)
            throw new InvalidOperationException("海克斯战斗已切换操作阶段");
        int turn = session.StartTurnNumber;
        var enemies = state.Enemies.ToArray();
        Creature? target = next.TargetIndex switch
        {
            -1 => null,
            -2 => player.Creature,
            int i when (uint)i < enemies.Length => enemies[i],
            _ => throw new InvalidOperationException($"海克斯目标索引越界 {next.TargetIndex}")
        };
        if (target != null && (!target.IsAlive || target.CombatId == null ||
            next.TargetIndex >= 0 && !target.IsHittable || !ReferenceEquals(state.GetCreature(target.CombatId), target)))
            throw new InvalidOperationException("海克斯目标已离场");
        if (next.HandIndex < -1 || next.PotionSlot < -1 || next.HandIndex >= 0 && next.PotionSlot >= 0 ||
            next.HandIndex >= pcs.Hand.Cards.Count || next.PotionSlot >= player.PotionSlots.Count ||
            next is { HandIndex: -1, PotionSlot: -1, TargetIndex: not -1 })
            throw new InvalidOperationException($"海克斯动作已失效 hand={next.HandIndex} potion={next.PotionSlot} target={next.TargetIndex}");
        PlanAction action;
        if (next.HandIndex >= 0)
        {
            var hand = pcs.Hand.Cards;
            var card = hand[next.HandIndex];
            if (card.TargetType == TargetType.Self && target == player.Creature) target = null;
            if (!ReferenceEquals(card.Owner, player) || !card.CanPlayTargeting(target))
                throw new InvalidOperationException($"海克斯卡牌或目标已变化 {card.Id.Entry}");
            // Both the native deployer and SpireAutopilot's advisor index by ID occurrence.
            int occurrence = hand.Take(next.HandIndex).Count(c => c.Id.Entry == card.Id.Entry);
            action = new(PlanActionKind.PlayCard, turn, card.Id.Entry, occurrence, next.TargetIndex,
                target?.CombatId, card.Title, target?.Name ?? "", CardUpgradeLevel: card.CurrentUpgradeLevel,
                CardEnchantmentId: card.Enchantment?.Id.Entry ?? "");
        }
        else if (next.PotionSlot >= 0)
        {
            var potion = player.PotionSlots[next.PotionSlot];
            if (!player.CanUseOrRemovePotions || RunManager.Instance.IsPotionUseLocked ||
                potion == null || !ReferenceEquals(potion.Owner, player) || potion.IsQueued || potion.HasBeenRemovedFromState ||
                !potion.PassesCustomUsabilityCheck || potion.Usage is not (PotionUsage.CombatOnly or PotionUsage.AnyTime)
                || !potion.IsValidTarget(target))
                throw new InvalidOperationException($"海克斯药水或目标已变化 {next.PotionSlot}");
            action = new(PlanActionKind.UsePotion, turn, TargetIndex: next.TargetIndex, TargetCombatId: target?.CombatId,
                TargetName: target?.Name ?? "", PotionSlot: next.PotionSlot,
                PotionId: potion.Id.Entry, PotionTitle: potion.Title.GetFormattedText());
        }
        else
            action = new(PlanActionKind.EndTurn, turn);

        return new(HexRouteResult.Create(player, enemies, action, next, BattleDamageTracker.Observe(state), elapsed),
            next, session.Stamp, enemies);
    }

    internal IDisposable? BeginChoices(Player player, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (SolverController.IsMultiplayerSession || CombatManager.Instance.DebugOnlyGetState() is not { Players.Count: 1 } state ||
            !ReferenceEquals(player, LocalContext.GetMe(state)) || !ReferenceEquals(player.Creature.CombatState, state))
            throw new OperationCanceledException(token);
        var stack = RunManager.Instance.CardSelectorStack;
        if (stack.GetSelector(player) != null) return null;
        var action = Result.BestNode.Actions[0];
        string origin = action.Kind == PlanActionKind.UsePotion ? action.PotionId : action.CardId;
        return new HexRouteSelector(player, origin, move.Choices, token, move.ChoiceKeys);
    }

    internal async Task ObserveTurnTransition(NGame host, CombatState state, Player player, CancellationToken token)
    {
        var manager = CombatManager.Instance;
        while (manager.IsInProgress && !manager.IsOverOrEnding &&
            ReferenceEquals(state, manager.DebugOnlyGetState()) && player.PlayerCombatState is { } pcs &&
            (pcs.TurnNumber <= Result.StartTurnNumber || pcs.Phase != PlayerTurnPhase.Play ||
             state.CurrentSide != CombatSide.Player))
        {
            token.ThrowIfCancellationRequested();
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        token.ThrowIfCancellationRequested();
        ObserveResolution(state, player);
    }

    internal void ObserveResolution(CombatState state, Player player)
    {
        if (!ReferenceEquals(state, CombatManager.Instance.DebugOnlyGetState())) return;
        var actual = enemies.Select(e => state.Enemies.Contains(e) ? e.CurrentHp : 0).ToArray();
        var matched = player.Creature.CurrentHp == move.PredictedHp && actual.SequenceEqual(move.PredictedEnemyHp);
        var message = $"[CombatSolver/Hex] RESOLVE turn={Result.StartTurnNumber} match={matched} " +
            $"hp={player.Creature.CurrentHp}/{move.PredictedHp} enemies={string.Join(',', actual)} " +
            $"predicted={string.Join(',', move.PredictedEnemyHp)}";
        if (matched) Entry.Logger.Info(message);
        else
        {
            HexSimulation.Invalidate(state);
            Entry.Logger.Warn(message);
        }
    }
}
