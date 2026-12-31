using CombatSolver.HotKernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

// Observe native inputs while their cards and potions still exist. Await the action
// barrier and validate the final state before exposing the remainder of the plan.
internal sealed class AdvisoryRouteCursor
{
    private SolverResult? _source;
    private int _next;
    private int _choice;
    private IReadOnlyList<PlanCardChoice> _expected = [];
    private readonly List<GameAction> _actions = [];

    private void Reset(SolverResult? source = null)
    {
        _source = source;
        _next = 0;
        _expected = [];
        _choice = 0;
        _actions.Clear();
    }

    private void Invalidate()
    {
        Reset(_source);
        _next = -1;
    }

    internal PlanCardChoice? Pending(SolverResult? source, CombatState combat, GameAction? current)
    {
        if (source == null || !ReferenceEquals(_source, source) || _next <= 0 ||
            _choice >= _expected.Count || _actions.Count == 0)
            return null;
        var planned = _expected[_choice];
        // The native end-turn action hands its choices over to several hook actions.
        // Bind these by phase, since each hook receives a different native action ID.
        int? turn = LocalContext.GetMe(combat)?.PlayerCombatState?.TurnNumber;
        bool active = planned.Timing switch
        {
            PlanChoiceTiming.Action => ReferenceEquals(_actions[^1], current),
            PlanChoiceTiming.PlayerTurnEnd => combat.CurrentSide == CombatSide.Player && turn == source.StartTurnNumber,
            PlanChoiceTiming.EnemyTurn => combat.CurrentSide == CombatSide.Enemy,
            PlanChoiceTiming.PlayerTurnStart => combat.CurrentSide == CombatSide.Player && turn == source.StartTurnNumber + 1,
            _ => false
        };
        return active ? planned : null;
    }

    public void ObserveAction(SolverResult? source, GameAction action)
    {
        if (!ReferenceEquals(source, _source)) Reset(source);
        if (source == null || _next < 0) return;
        var steps = source.BestNode.Actions;
        while (_next < steps.Count && steps[_next].Turn < source.StartTurnNumber) _next++;
        if (_choice != _expected.Count || _next >= steps.Count || steps[_next].Turn != source.StartTurnNumber)
        {
            Invalidate();
            return;
        }
        try
        {
            var step = steps[_next];
            var player = LocalContext.GetMe(CombatManager.Instance.DebugOnlyGetState());
            if (player == null || action.OwnerId != player.NetId || !(action switch
                {
                    EndPlayerTurnAction when step.Kind == PlanActionKind.EndTurn =>
                        player.PlayerCombatState?.TurnNumber == step.Turn,
                    PlayCardAction play when step.Kind == PlanActionKind.PlayCard =>
                        play.Target?.CombatId == step.TargetCombatId &&
                        play.NetCombatCard.ToCardModelOrNull() is { } card && card.Id.Entry == step.CardId &&
                        HotImportSupport.FormatLiveChoiceCardKey(card) == step.CardStateKey,
                    UsePotionAction use when step.Kind == PlanActionKind.UsePotion =>
                        use.WasEnqueuedInCombat && use.PotionIndex == step.PotionSlot &&
                        use.Player.GetPotionAtSlotIndex(step.PotionSlot)?.Id.Entry == step.PotionId &&
                        (use.TargetId == step.TargetCombatId ||
                         step.TargetCombatId == null && use.TargetId == player.Creature.CombatId),
                    _ => false
                }))
            {
                Invalidate();
                return;
            }
            _expected = step.GetActionChoicesInExecutionOrder();
            if (step.TurnStartChoices is { Count: > 0 } transitions)
                _expected = [.. _expected, .. transitions];
            _choice = 0;
            _actions.Add(action);
            _next++;
        }
        catch (Exception ex)
        {
            Invalidate();
            Entry.Logger.Info($"[CombatSolver] ADVICE_INPUT_SKIPPED reason={ex.GetType().Name}");
        }
    }

    public void ObserveChoice(NetPlayerChoiceResult choice, RecordedChoiceContext? context, uint? actionId)
    {
        if (_source == null || _next < 0) return;
        try
        {
            if (_choice >= _expected.Count || _actions.Count == 0 ||
                (_expected[_choice].Timing == PlanChoiceTiming.Action && _actions[^1].Id != actionId) || context == null
                || !WorldlineAnchorTracker.TryReadChoice(choice, context, out var cards)
                || !_expected[_choice].Cards.Select(Key).SequenceEqual(cards.Select(Key)))
            {
                Invalidate();
                return;
            }
            _choice++;
        }
        catch (Exception ex)
        {
            Invalidate();
            Entry.Logger.Info($"[CombatSolver] ADVICE_CHOICE_SKIPPED reason={ex.GetType().Name}");
        }
        static (string, int, string) Key(PlanCardToken card) => (card.CardId, card.UpgradeLevel, card.StateKey);
    }

    public int Consume(SolverResult source, LiveCombatStamp actual)
    {
        try
        {
            if (!ReferenceEquals(source, _source) || _next <= 0 || _actions.Count == 0 ||
                _choice != _expected.Count || _next >= source.BestNode.Actions.Count ||
                source.BestNode.Actions[_next].Turn != source.StartTurnNumber ||
                _actions.Any(action => !action.CompletionTask.IsCompletedSuccessfully || action.Exception != null ||
                    action is not (PlayCardAction { PlayerChoiceContext: not null } or UsePotionAction { PlayerChoiceContext: not null })))
                return 0;
            var expected = source.BestNode.Actions[_next - 1].ExpectedAfterAction;
            if (expected == null) return 0;
            if (expected.StateText == actual.StateText) return _next;
            Entry.Logger.Info($"[CombatSolver] ADVICE_DRIFT {expected.DescribeFirstDifference(new(actual.StateText))}");
            return 0;
        }
        finally { Reset(); }
    }
}

internal static partial class SolverController
{
    public static PlanCardChoice? PendingAdviceChoice
        => _combat.FullAutoEnabled || _combat.ShowcaseMode || _deployment != null ||
           _combat.LatestResult == null || _combat.State == null || _search != null
            ? null : _combat.Advice.Pending(_combat.LatestResult, _combat.State, RunManager.Instance.ActionExecutor.CurrentlyRunningAction);

    public static bool TryAdvanceAdvice(CombatState state, LiveCombatStamp stamp)
    {
        AssertMainThread();
        if (_combat.FullAutoEnabled || _combat.ShowcaseMode || _combat.AutomaticSearchPaused ||
            _combat.HexStep != null || _search != null || _deployment != null ||
            !ReferenceEquals(_combat.State, state) ||
            !ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state) ||
            RunManager.Instance.NetService?.Type != NetGameType.Singleplayer ||
            !CanSolve(state, out _) ||
            RunManager.Instance.ActionExecutor.CurrentlyRunningAction != null ||
            !RunManager.Instance.ActionQueueSet.IsEmpty ||
            !RunManager.Instance.ActionExecutor.FinishedExecutingActions().IsCompletedSuccessfully)
            return false;
        var player = LocalContext.GetMe(state)!;
        int turn = player.PlayerCombatState!.TurnNumber;
        if ((_combat.LatestResult == null || _combat.LatestResult.StartTurnNumber < turn) &&
            _combat.ContinuationSource is { } root && turn > root.StartTurnNumber)
        {
            // Keep the original root so forecast offsets stay relative to its first
            // turn even after several intra-turn slices. The complete post-draw state
            // is authoritative, including RNG, enemies, piles and all phase choices.
            var actual = new ContinuationStamp(stamp.StateText);
            if (!root.TryCreateContinuation(actual, player.Creature.CurrentHp,
                BattleDamageTracker.Observe(state), out var next) || next?.StartTurnNumber != turn)
            {
                var checkpoint = root.Continuations.FirstOrDefault(c => c.StartTurnNumber == turn);
                string reason = checkpoint?.ExpectedState.DescribeFirstDifference(actual) ?? "route_exhausted";
                Entry.Logger.Info($"[CombatSolver] ADVICE_TURN_MISS turn={turn} reason={reason}");
                return false;
            }
            _combat.LatestResult = next;
            _combat.LatestStamp = stamp;
            _combat.RetainedRouteCheckedTurn = turn;
            _combat.Divergence.RecordValidatedRoute(_combat.Divergence.CurrentInputSequence);
            _combat.ContinuationsReused++;
            BattleDamageTracker.RegisterPlan(state, next);
            Entry.Logger.Info($"[CombatSolver] ADVICE_TURN_REUSED from_turn={root.StartTurnNumber} turn={turn} validation=exact_state_text remaining_turns={next.SearchedTurns}");
            return true;
        }
        if (_combat.LatestResult is not { } source || turn != source.StartTurnNumber) return false;
        int consumed = _combat.Advice.Consume(source, stamp);
        if (consumed == 0) return false;
        var remainder = source.AdvanceAdvice(consumed, new(stamp.StateText), player.Creature.CurrentHp,
            BattleDamageTracker.Observe(state));
        _combat.LatestResult = remainder;
        _combat.LatestStamp = stamp;
        _combat.Divergence.RecordValidatedRoute(_combat.Divergence.CurrentInputSequence);
        Entry.Logger.Info($"[CombatSolver] ADVICE_REUSED turn={source.StartTurnNumber} remaining={remainder.BestNode.ActionCount} validation=exact_state_text");
        return true;
    }
}
