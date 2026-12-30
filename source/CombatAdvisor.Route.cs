using System.Collections;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;

namespace SpireAutopilot;

// Standalone CombatSolver and restored plans can lack per-step state snapshots.
// Track the player's actual inputs separately from the native deployment result.
// Never stamp an unsliced native result as current: auto mode could replay it.
internal sealed partial class CombatAdvisor
{
    private readonly CombatState battle;
    private object[] route = [];
    private int offset;
    private readonly List<GameAction> observed = [];
    private readonly Queue<object> expectedChoices = new();
    private CardModel[] choiceOptions = [];
    private bool deviated;
    private bool loggedRouteError;

    // Index receipts refer to the original list, not the order in which the UI
    // happens to lay out its holders. A fast click can precede the first UI tick.
    private static void InstallChoiceObservers(Harmony patcher)
    {
        var observer = new HarmonyMethod(typeof(CombatAdvisor), nameof(ObserveCandidates));
        foreach (var method in typeof(CardSelectCmd).GetMethods(BindingFlags.Public | BindingFlags.Static))
            if (method.Name is nameof(CardSelectCmd.FromChooseACardScreen) or nameof(CardSelectCmd.FromSimpleGrid)
                or nameof(CardSelectCmd.FromSimpleGridForRewards) && method.GetParameters() is [_, _, { ParameterType: var type }, ..]
                && type == typeof(Player))
                patcher.Patch(method, prefix: observer);
    }

    private static void ObserveCandidates(object __1, Player __2)
    {
        if (owner is not { deviated: false } current || current.expectedChoices.Count == 0 ||
            __2 != GameAdapter.LocalCombatPlayer(current.battle)) return;
        current.choiceOptions = __1 switch
        {
            IReadOnlyList<CardModel> cards => cards.ToArray(),
            IReadOnlyList<CardCreationResult> rewards => rewards.Select(r => r.Card).ToArray(),
            _ => []
        };
    }

    // A missing field in a third-party solver must not interrupt a game action.
    private void InvalidateOnError(Exception ex)
    {
        deviated = stateDirty = true;
        if (loggedRouteError) return;
        loggedRouteError = true;
        Godot.GD.Print($"[SpireAutopilot] ADVICE_INPUT_SKIPPED reason={ex.GetBaseException().GetType().Name}");
    }

    private static object? Optional(object step, string name) =>
        step.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(step);

    private void ClearRoute()
    {
        route = [];
        offset = 0;
        observed.Clear();
        expectedChoices.Clear();
        choiceOptions = [];
        deviated = false;
    }

    private void RememberRoute(object result)
    {
        ClearRoute();
        var actions = (IEnumerable)Property(Property(result, "BestNode")!, "Actions")!;
        route = actions.Cast<object>().Where(step => (int)Property(step, "Turn")! >= turn &&
            (Property(step, "IsExecutable") is true || Property(step, "Kind")?.ToString() == "EndTurn")).ToArray();
    }

    private bool MatchesCard(CardModel card, object step) =>
        card.Id.Entry == (string?)Property(step, "CardId") &&
        (Optional(step, "CardStateKey") is string { Length: > 0 } key && choiceKey != null
            ? ReadCardKey(card) == key : Optional(step, "CardUpgradeLevel") is not int level || level == card.CurrentUpgradeLevel);

    private void ObserveStep(GameAction action)
    {
        if (action is DiscardPotionGameAction { WasEnqueuedInCombat: true }) { deviated = true; return; }
        if (shownResult == null || deviated || action is not (PlayCardAction or UsePotionAction or EndPlayerTurnAction)
            || observed.Contains(action)) return;
        int index = offset + observed.Count;
        observed.Add(action);
        if (index >= route.Length || expectedChoices.Count > 0) { deviated = true; return; }
        object step = route[index];
        string? kind = Property(step, "Kind")?.ToString();
        uint? target = (uint?)Property(step, "TargetCombatId");
        var player = GameAdapter.LocalCombatPlayer(battle);
        deviated = player == null || player.PlayerCombatState?.TurnNumber != (int)Property(step, "Turn")! ||
            !(action switch
            {
                PlayCardAction play when kind == "PlayCard" => play.TargetId == target &&
                    play.NetCombatCard.ToCardModelOrNull() is { } card && MatchesCard(card, step),
                UsePotionAction use when kind == "UsePotion" => use.WasEnqueuedInCombat &&
                    use.PotionIndex == (int)Property(step, "PotionSlot")! &&
                    player.GetPotionAtSlotIndex((int)use.PotionIndex)?.Id.Entry == (string?)Property(step, "PotionId") &&
                    (use.TargetId == target || target == null && use.TargetId == player.Creature.CombatId),
                EndPlayerTurnAction => kind == "EndTurn",
                _ => false
            });
        if (deviated) return;
        if (step.GetType().GetMethod("GetActionChoicesInExecutionOrder")?.Invoke(step, null) is IEnumerable nested)
            foreach (var choice in nested) expectedChoices.Enqueue(choice);
        if (Optional(step, "TurnStartChoices") is IEnumerable transitions)
            foreach (var choice in transitions) expectedChoices.Enqueue(choice);
    }

    private object? FallbackChoice(ApiCombatFrame frame)
    {
        if (deviated || !ReferenceEquals(frame.Battle, battle) || !expectedChoices.TryPeek(out var choice)) return null;
        return Optional(choice, "Timing")?.ToString() switch
        {
            "PlayerTurnEnd" => battle.CurrentSide == CombatSide.Player && frame.Turn == turn ? choice : null,
            "EnemyTurn" => battle.CurrentSide == CombatSide.Enemy ? choice : null,
            "PlayerTurnStart" => battle.CurrentSide == CombatSide.Player && frame.Turn == turn + 1 ? choice : null,
            _ => observed.Count > 0 && ReferenceEquals(observed[^1], executor.CurrentlyRunningAction) ? choice : null
        };
    }

    private void ObservePick(Player player, uint _, NetPlayerChoiceResult result)
    {
        if (deviated || observed.Count == 0 || player != GameAdapter.LocalCombatPlayer(battle)) return;
        if (!expectedChoices.TryDequeue(out var expected)) { deviated = true; return; }
        try { deviated = !MatchesPick(result, expected); }
        catch (Exception ex) { InvalidateOnError(ex); }
        choiceOptions = [];
    }

    private bool MatchesPick(NetPlayerChoiceResult result, object expected)
    {
        var tokens = ((IEnumerable)Property(expected, "Cards")!).Cast<object>().ToArray();
        bool Matches(CardModel? card, int index) => card != null &&
            card.Id.Entry == (string?)Property(tokens[index], "CardId") &&
            card.CurrentUpgradeLevel == (int)Property(tokens[index], "UpgradeLevel")! &&
            (Property(tokens[index], "StateKey") is not string { Length: > 0 } key || ReadCardKey(card) == key);
        return result.type switch
        {
            PlayerChoiceType.CombatCard when result.combatCards is { } cards =>
                cards.Count == tokens.Length && cards.Select((card, i) => Matches(card.ToCardModelOrNull(), i)).All(v => v),
            PlayerChoiceType.Index when result.indexes is [-1] => tokens.Length == 0,
            PlayerChoiceType.Index when result.indexes is { } indices =>
                indices.Count == tokens.Length && indices.Select((index, i) => Matches(choiceOptions.ElementAtOrDefault(index), i)).All(v => v),
            PlayerChoiceType.CanonicalCard when result.canonicalCards is { } canon =>
                canon.Select(c => c.Id.Entry).SequenceEqual(tokens.Select(t => (string?)Property(t, "CardId"))),
            _ => false
        };
    }

    private bool TryContinueAdvice(int currentTurn, object stamp)
    {
        int next = offset + observed.Count;
        if (deviated || observed.Count == 0 || next >= route.Length ||
            (int)Property(route[next], "Turn")! != currentTurn ||
            observed.Any(a => !a.CompletionTask.IsCompletedSuccessfully || a.Exception != null ||
                a is not (PlayCardAction { PlayerChoiceContext: not null } or
                    UsePotionAction { PlayerChoiceContext: not null } or EndPlayerTurnAction))) return false;

        object previous = route[next - 1];
        if (turn != currentTurn)
        {
            // Validate the complete post-draw state, including RNG, enemy moves and piles.
            if (currentTurn != turn + 1 || Optional(shownResult!, "Continuations") is not IEnumerable continuations ||
                !continuations.Cast<object>().Any(c => (int)Property(c, "StartTurnNumber")! == currentTurn &&
                    Equals(Property(Property(c, "ExpectedState")!, "StateText"), Property(stamp, "StateText")))) return false;
        }
        else
        {
            if (expectedChoices.Count > 0 || observed[^1] is EndPlayerTurnAction) return false;
            if (Optional(previous, "ExpectedAfterAction") is { } expected &&
                !Equals(Property(expected, "StateText"), Property(stamp, "StateText"))) return false;
        }
        try { if (!CanRecommend(route[next])) return false; }
        catch (Exception ex) { InvalidateOnError(ex); return false; }
        offset = next;
        observed.Clear();
        expectedChoices.Clear();
        choiceOptions = [];
        return true;
    }

    private bool CanRecommend(object step)
    {
        var player = GameAdapter.LocalCombatPlayer(battle);
        if (player?.PlayerCombatState == null || !player.Creature.IsAlive) return false;
        var targetId = (uint?)Property(step, "TargetCombatId");
        var target = targetId is uint id ? battle.GetCreature(id) : null;
        if (targetId != null && (target == null || !target.IsAlive || target.IsEnemy && !target.IsHittable)) return false;
        return Property(step, "Kind")?.ToString() switch
        {
            "PlayCard" => FindCard(step, battle) is { } card && MatchesCard(card, step) && card.CanPlayTargeting(target),
            "UsePotion" => player.GetPotionAtSlotIndex((int)Property(step, "PotionSlot")!) is
                { IsQueued: false, HasBeenRemovedFromState: false, PassesCustomUsabilityCheck: true } potion &&
                potion.Id.Entry == (string?)Property(step, "PotionId") &&
                (potion.IsValidTarget(target) || target == null && potion.IsValidTarget(player.Creature)),
            "EndTurn" => true,
            _ => false
        };
    }

    private CardModel? FindCard(object step, CombatState state)
    {
        var copies = GameAdapter.LocalCombatPlayer(state)?.PlayerCombatState?.Hand.Cards
            .Where(c => c.Id.Entry == (string?)Property(step, "CardId"));
        return choiceKey != null && Property(step, "CardStateKey") is string { Length: > 0 } key
            ? copies?.Where(c => ReadCardKey(c) == key).ElementAtOrDefault((int)Property(step, "CardStateOccurrence")!)
            : copies?.ElementAtOrDefault((int)Property(step, "CardOccurrence")!);
    }
}
