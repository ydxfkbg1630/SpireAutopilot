using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed record ApiCombatOption(LegalAction Legal, string? CardId = null, string? CardType = null,
    int? Cost = null, bool IsEnemy = false, int? TargetHealth = null, bool Selected = false)
{
    [System.Text.Json.Serialization.JsonIgnore] internal CombatHint? Hint { get; init; }
}

internal sealed record ApiCombatFrame(CombatState Battle, int Turn, string? ChoiceKey, object? Choice,
    int Selected, int MinSelect, int MaxSelect, IReadOnlyList<ApiCombatOption> Options)
{
    [System.Text.Json.Serialization.JsonIgnore] internal Player? Companion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal Player? Actor => Companion ?? GameAdapter.LocalCombatPlayer(Battle);
    // A frame is captured anew on the game thread. Discard estimates with it.
    internal readonly Dictionary<Creature, int> IncomingByTarget = new();
    internal Dictionary<(Player, int), bool>? BloodDecisions;
    internal bool PartyFiltered { get; init; }
    internal string? PromptKey { get; init; }
    internal ForcedChoicePolicy.PotionEffect PotionChoice { get; init; }
    internal IReadOnlyCollection<CardModel> SelectedCards { get; init; } = [];
    internal int ChoiceStamp()
    {
        var hash = new HashCode();
        hash.Add(ChoiceKey);
        hash.Add(PromptKey);
        hash.Add(Selected);
        hash.Add(MinSelect);
        hash.Add(MaxSelect);
        foreach (var option in Options)
        {
            hash.Add(option.Legal.Id);
            hash.Add(option.Selected);
            hash.Add(option.Hint?.Card);
        }
        return hash.ToHashCode();
    }
}

public sealed partial class GameAdapter
{
    private readonly ConditionalWeakTable<CardModel, string> apiCombatCardIds = new();
    private readonly ConditionalWeakTable<PotionModel, string> apiCombatPotionIds = new();
    private readonly Dictionary<string, Action> apiCombatDispatch = new(StringComparer.Ordinal);
    private int nextApiCombatId;

    internal static Player? LocalCombatPlayer(CombatState? combat)
        => combat != null && CoopRun.Local(combat.RunState) is { } me && combat.Players.Contains(me) ? me : null;

    internal object? CaptureApiCombatState()
    {
        var combat = CombatManager.Instance.DebugOnlyGetState();
        var player = LocalCombatPlayer(combat);
        return combat != null && player?.PlayerCombatState != null ? ApiCombatSnapshot(combat, player) : null;
    }

    internal IEnumerable<string> ApiCombatHandIds(ApiCombatFrame frame) =>
        frame.Actor!.PlayerCombatState!.Hand.Cards.Select(ApiCombatId);

    // Native prompts can suspend the enemy move and turn setup just as they can suspend a played card.
    internal ApiCombatFrame? CaptureForcedChoice() => CaptureCombatFrame(null, choiceOnly: true);

    // The throw finishes on the sender's queue. Its choice lives on a separate
    // recipient hook, even while another player's move occupies the executor.
    // On a client the hook exists *before* the host echoes its enqueue request.
    internal static GenericHookGameAction? IncomingPotionChoice(Player player, uint firstTurnHook, IReadOnlySet<uint> potionHooks)
    {
        var run = RunManager.Instance;
        bool Mine(GenericHookGameAction hook) => hook.OwnerId == player.NetId &&
            hook.ChoiceContext is { Owner: { } owner } context && owner == player &&
            (context.Source is PotionModel || potionHooks.Contains(hook.HookId)) &&
            !hook.CompletionTask.IsCompleted && hook.State is not (GameActionState.Finished or GameActionState.Canceled);
        if (!run.ActionQueueSet.IsEmpty)
        {
            foreach (var queue in Items(Member(run.ActionQueueSet, "_actionQueues")))
            {
                if (Member(queue, "ownerId") is not ulong id || id != player.NetId ||
                    Member(queue, "actions") is not List<GameAction> { Count: > 0 } actions) continue;
                if (actions[0] is GenericHookGameAction hook && Mine(hook)) return hook;
                // An earlier card can still need its own local choice.
                if (actions[0].State == GameActionState.GatheringPlayerChoice) return null;
                break;
            }
        }
        if (run.ActionExecutor.CurrentlyRunningAction is GenericHookGameAction active && Mine(active)) return active;
        // A hook without a host echo can outlive a turn in the synchronizer.
        // Only apply the cutoff here, never to a live choice already in the queue.
        if (Member(run.ActionQueueSynchronizer, "_hookActions") is List<GenericHookGameAction> { Count: > 0 } pending)
            foreach (var hook in pending.ToArray())
                if (hook != null && hook.HookId >= firstTurnHook && Mine(hook) && !hook.ExecutionStartedTask.IsCompleted) return hook;
        return null;
    }

    internal ApiCombatFrame? CaptureApiCombatFrame(string? waitingKey = null) => CaptureCombatFrame(waitingKey, choiceOnly: false);

    // Snapshot immediately before submitting EndTurn: a gift may already have
    // arrived by the time the host echoes our request. Preserve card identity
    // even when the sender draws a second copy of a card already in hand.
    internal sealed record AutoEndResources(int Energy, int Stars, CardModel[] Hand)
    {
        internal static AutoEndResources Capture(PlayerCombatState state) =>
            new(state.Energy, state.Stars, state.Hand.Cards.ToArray());

        internal bool CanResume(CombatState combat, Player player)
        {
            var manager = CombatManager.Instance;
            var run = RunManager.Instance;
            if (player.PlayerCombatState is not { Phase: PlayerTurnPhase.Play } state ||
                combat.CurrentSide != CombatSide.Player || !manager.IsInProgress || manager.IsPaused ||
                run.IsPaused || run.IsChangingRooms || run.ActionQueueSet.WasReset ||
                manager.AllPlayersReadyToEndTurn() || !manager.CanUnEndTurn(player) ||
                manager.EndingPlayerTurnPhaseOne || manager.EndingPlayerTurnPhaseTwo ||
                run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase ||
                run.ActionQueueSet.ActionQueueIsPaused(player.NetId) ||
                !run.ActionExecutor.FinishedExecutingActions().IsCompleted ||
                run.ActionExecutor.CurrentlyRunningAction is { } action &&
                    (action.OwnerId == player.NetId || action.State != GameActionState.GatheringPlayerChoice) ||
                NPlayerHand.Instance is not { CurrentMode: NPlayerHand.Mode.Play, InCardPlay: false } hand ||
                hand.PeekButton?.IsPeeking == true ||
                ActiveScreenContext.Instance.GetCurrentScreen() is Node screen &&
                    screen is not NPlayerHand && screen.GetType().Name != "NCombatRoom") return false;

            // PlayerActionsDisabled is set locally on end-turn. Check card rules
            // directly while waiting, but never enqueue a play until undo settles.
            bool gained = state.Energy > Energy || state.Stars > Stars;
            foreach (var card in state.Hand.Cards)
            {
                if (card.Owner != player || !gained && Hand.Contains(card, ReferenceEqualityComparer.Instance)) continue;
                if (card.CanPlayTargeting(null) || combat.Creatures.Any(target =>
                    target.IsAlive && target.CombatId != null && target != player.Creature &&
                    (target.IsPlayer || target.IsEnemy && target.IsHittable) && card.CanPlayTargeting(target)))
                    return true;
            }
            return false;
        }
    }

    private ApiCombatFrame? CaptureCombatFrame(string? waitingKey, bool choiceOnly)
    {
        apiCombatDispatch.Clear();
        var manager = CombatManager.Instance;
        var combat = manager.DebugOnlyGetState();
        var run = RunManager.Instance;
        if (!manager.IsInProgress || combat == null || run.IsPaused || manager.IsPaused
            || run.IsChangingRooms || LocalCombatPlayer(combat) is not { PlayerCombatState: { } state } player
            || player.Creature.IsDead || run.ActionQueueSet.WasReset) return null;
        bool coop = CoopRun.IsMultiplayer(combat.RunState);

        var screen = ActiveScreenContext.Instance.GetCurrentScreen() as Node;
        string? screenType = screen?.GetType().Name;
        var nativeAction = run.ActionExecutor.CurrentlyRunningAction;
        // A choice can hold the current native action open. Read it before testing executor readiness.
        if (screen is ICardSelectionScreen or NCardGridSelectionScreen or NCardRewardSelectionScreen or NChooseABundleSelectionScreen)
            return LiveVisible(screen) ? CaptureApiCombatGrid(combat, state.TurnNumber, screen, waitingKey, choiceOnly) : null;
        if (screenType is null or "NCombatRoom" || screen is NPlayerHand)
        {
            if (NPlayerHand.Instance is { IsInCardSelection: true } hand && LiveVisible(hand))
                return CaptureApiCombatHand(combat, state.TurnNumber, hand, nativeAction, waitingKey, choiceOnly);
        }
        else return null;
        if (choiceOnly) return null;

        // In multiplayer the executor can be idle while a remote player's queue is
        // suspended for a choice. Only a local prompt or pending local action blocks us.
        if (combat.CurrentSide != CombatSide.Player || state.Phase != PlayerTurnPhase.Play || manager.PlayerActionsDisabled
            || manager.IsPlayerReadyToEndTurn(player) || !run.ActionExecutor.FinishedExecutingActions().IsCompleted
            || (coop ? run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase
                || run.ActionQueueSet.ActionQueueIsPaused(player.NetId)
                || nativeAction != null && (nativeAction.OwnerId == player.NetId || nativeAction.State != GameActionState.GatheringPlayerChoice)
                : nativeAction != null || !run.ActionQueueSet.IsEmpty)
            || NPlayerHand.Instance?.PeekButton?.IsPeeking == true) return null;

        var options = new List<ApiCombatOption>();
        var targets = new Creature?[] { null }.Concat(combat.Creatures.Where(c => c.IsAlive && c.CombatId != null
            && (!coop || c.IsPlayer || c.IsEnemy && c.IsHittable))).ToArray();
        foreach (var card in state.Hand.Cards)
        {
            if (card.Owner != player) continue;
            string cardId = ApiCombatId(card);
            var cost = card.EnergyCost.GetAmountToSpend();
            foreach (var target in targets)
            {
                if (coop && target == player.Creature && card.TargetType == TargetType.AnyAlly
                    || !card.CanPlayTargeting(target)) continue;
                string id = $"play:{cardId}:{ApiTargetId(target)}";
                options.Add(new(new(id, "打出「" + card.Title + "」" + ApiTargetLabel(target), "play_card",
                    new { cardId, targetId = ApiTargetId(target), cost, starCost = card.GetStarCostWithModifiers() }),
                    cardId, card.Type.ToString(), cost, target?.IsEnemy == true, target?.CurrentHp + target?.Block)
                    { Hint = new(target, card) });
                apiCombatDispatch.Add(id, () =>
                {
                    if (!card.TryManualPlay(target)) throw new InvalidOperationException("等待卡牌重新进入可用状态。");
                });
            }
        }

        if (CanManagePotions(player))
        {
            foreach (var potion in player.PotionSlots)
            {
                if (potion == null || potion.Owner != player || potion.IsQueued || potion.HasBeenRemovedFromState || !potion.PassesCustomUsabilityCheck
                    || potion.Usage is not (PotionUsage.CombatOnly or PotionUsage.AnyTime)) continue;
                string potionId = ApiCombatId(potion);
                int slot = Array.IndexOf(player.PotionSlots.ToArray(), potion);
                if (slot < 0) continue;
                foreach (var target in targets)
                {
                    if (!potion.IsValidTarget(target) || coop && target is { IsPlayer: true } && target != player.Creature
                        && potion.TargetType == TargetType.AnyPlayer && !potion.CanThrowAtAlly()) continue;
                    string id = $"potion:{potionId}:{ApiTargetId(target)}";
                    options.Add(new(new(id, "使用「" + ModelTitle(potion) + "」" + ApiTargetLabel(target), "use_potion",
                        new { potionId, targetId = ApiTargetId(target) }))
                        { Hint = new(target, PotionSlot: slot) });
                    apiCombatDispatch.Add(id, () =>
                    {
                        if (coop && (!CanManagePotions(player) || potion.Owner != player || potion.IsQueued || potion.HasBeenRemovedFromState
                            || !potion.PassesCustomUsabilityCheck || (uint)slot >= (uint)player.PotionSlots.Count
                            || !ReferenceEquals(player.PotionSlots[slot], potion)
                            || target != null && (!target.IsAlive || !combat.Creatures.Contains(target)
                                || target.IsEnemy && !target.IsHittable
                                || target.IsPlayer && target != player.Creature &&
                                    (target.Player == null || target.Player.Creature != target ||
                                     !combat.Players.Contains(target.Player) ||
                                     potion.TargetType == TargetType.AnyPlayer && !potion.CanThrowAtAlly()))
                            || !potion.IsValidTarget(target)))
                            throw new InvalidOperationException("药水或目标已变化，重新评估。");
                        potion.EnqueueManualUse(target);
                    });
                }
            }
        }

        options.Add(new(new("end_turn", "结束回合", "end_turn")));
        apiCombatDispatch.Add("end_turn", () =>
        {
            manager.OnEndedTurnLocally();
            run.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, state.TurnNumber));
        });
        return new(combat, state.TurnNumber, null, null, 0, 0, 0, options);
    }

    // An option belongs to the last main-thread capture and is consumed synchronously from that tick.
    internal void ExecuteApiCombatOption(string id)
    {
        if (!apiCombatDispatch.TryGetValue(id, out var execute))
            throw new InvalidOperationException("等待战斗动作进入可用列表。");
        apiCombatDispatch.Clear();
        execute();
    }

    internal DecisionFrame BuildApiCombatRequest(ApiCombatFrame frame, string? divergence)
    {
        var player = frame.Actor!;
        var snapshot = ApiCombatSnapshot(frame.Battle, player);
        var hand = player.PlayerCombatState!.Hand.Cards.ToDictionary(ApiCombatId, StringComparer.Ordinal);
        var state = new
        {
            runKey = snapshot.RunKey, frame.Battle.RunState.CurrentActIndex, snapshot, dread = DreadSnapshot(frame.Battle.RunState),
            choice = frame.Choice, options = frame.Options.Select(option =>
            {
                if (option.Legal.Kind != "play_card" || option.CardId == null || !hand.TryGetValue(option.CardId, out var card))
                    return option.Legal;
                string target = option.Legal.Id.Split(':')[2];
                var creature = uint.TryParse(target, out uint targetId) ? frame.Battle.GetCreature(targetId) : null;
                return option.Legal with { Details = new
                {
                    cardId = option.CardId, targetId = target, cost = option.Cost, starCost = card.GetStarCostWithModifiers(),
                    description = ApiCardDescription(card, PileType.Hand, creature)
                } };
            }).ToArray(), divergence
        };
        string token = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state)));
        return new(token, "ApiCombat", state, [new("plan_turn", "制定本回合剩余行动计划", "combat_plan")], IsCombatDecision: true,
            ResponseInstructions: ApiCombatPlan.Instructions + (CoopRun.IsMultiplayer(frame.Battle.RunState)
                ? ApiCombatPlan.CoopInstructions : ""), PlanProperty: "combatPlan");
    }

    // The grid reuses holders while scrolling. A combat choice must follow the filtered card
    // instance for the lifetime of this prompt, including cards without a visible holder.
    private readonly ConditionalWeakTable<object, Dictionary<CardModel, string>> selectionActionIds = new();

    private string SelectionActionId(object completion, CardModel card)
    {
        // The plan grammar uses numeric suffixes. Keep the same ID for a particular
        // card when its holder is recycled, and allocate a fresh ID on the next prompt.
        var ids = selectionActionIds.GetValue(completion, static _ => new(ReferenceEqualityComparer.Instance));
        if (!ids.TryGetValue(card, out var id)) ids[card] = id = "select_card:" + ++nextApiCombatId;
        return id;
    }

    private ApiCombatFrame? CaptureCombatPile(CombatState combat, int turn, NCombatPileCardSelectScreen screen,
        object completion, string? waitingKey, bool choiceOnly)
    {
        string session = ShopObjectKey(completion);
        string key = $"pile:{screen.GetInstanceId()}:{session}";
        if (key == waitingKey || Member(completion, "Task") is not Task { IsCompleted: false } task ||
            Member(screen, "_grid") is not NCardGrid grid || !LiveVisible(grid) ||
            Member(Member(screen, "_peekButton"), "IsPeeking") is true ||
            Member(screen, "_prefs") is not MegaCrit.Sts2.Core.CardSelection.CardSelectorPrefs prefs ||
            !grid.CurrentlyDisplayedCardHolders.Any(h => LiveVisible(h) && h.Hitbox.IsEnabled && Member(h, "_isClickable") is not false))
            return null;
        var pick = typeof(NCombatPileCardSelectScreen).GetMethod("OnCardClicked",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, [typeof(CardModel)])?
            .CreateDelegate<Action<CardModel>>(screen);
        if (pick == null) return null;
        var cards = grid.SortedCards;
        var selected = Items(Member(screen, "_selectedCards")).OfType<CardModel>().ToHashSet();
        int min = Math.Min(prefs.MinSelect, cards.Count), max = Math.Min(prefs.MaxSelect, cards.Count);
        var options = new List<ApiCombatOption>(cards.Count + 1);
        foreach (var card in cards)
        {
            bool chosen = selected.Contains(card);
            string id = SelectionActionId(completion, card);
            var details = new ShopCardChoice(choiceOnly ? card.Id.Entry : ApiCombatCard(card, card.Pile?.Type ?? PileType.Draw), chosen, ShopObjectKey(card));
            options.Add(new(new(id, (chosen ? "取消选择：" : "选择卡牌：") + card.Title, "select_card", details),
                ApiCombatId(card), card.Type.ToString(), Selected: chosen) { Hint = new(null, card) });
            apiCombatDispatch.Add(id, () =>
            {
                if (task.IsCompleted || !ReferenceEquals(screen, ActiveScreenContext.Instance.GetCurrentScreen()) ||
                    !LiveVisible(grid) || !grid.SortedCards.Contains(card) ||
                    Items(Member(screen, "_selectedCards")).Contains(card) != chosen)
                    throw new InvalidOperationException("牌堆选项已变化，重新评估。");
                // Native HolderPressed calls this exact method, including confirmation and synchronization.
                pick(card);
            });
        }
        if (Member(screen, "_confirmButton") is NClickableControl confirm && Enabled(confirm))
        {
            string id = "confirm:" + confirm.GetInstanceId();
            options.Add(new(new(id, "确认已选卡牌", "confirm")));
            apiCombatDispatch.Add(id, () => Click(confirm));
        }
        return new(combat, turn, key, choiceOnly ? null : new
        {
            selectionScreen = screen.GetType().Name, selectionInstance = screen.GetInstanceId(), selectionSession = session,
            prompt = Text(prefs.Prompt), minSelect = min, maxSelect = max, manualConfirmation = prefs.RequireManualConfirmation,
            selected = selected.Select(c => ApiCombatCard(c, c.Pile?.Type ?? PileType.Draw)).ToArray()
        }, selected.Count, min, max, options) { PromptKey = prefs.Prompt?.LocEntryKey, SelectedCards = selected };
    }

    private ApiCombatFrame? CaptureApiCombatGrid(CombatState combat, int turn, Node screen, string? waitingKey, bool choiceOnly)
    {
        object? completion = Member(screen, "_completionSource");
        if (screen is NCombatPileCardSelectScreen pile && completion != null)
            return CaptureCombatPile(combat, turn, pile, completion, waitingKey, choiceOnly);
        string key = "grid:" + screen.GetInstanceId() + ":" + (completion == null ? 0 : RuntimeHelpers.GetHashCode(completion));
        if (key == waitingKey || Member(Member(screen, "_peekButton"), "IsPeeking") is true) return null;
        dispatch.Clear();
        actions.Clear();
        selectionWaiting = false;
        object details = CaptureCards(screen, localCombatChoice: choiceOnly);
        if (selectionWaiting || actions.Count == 0 || Member(completion, "Task") is Task { IsCompleted: true }) return null;
        var selected = Items(Member(screen, "_selectedCards")).OfType<CardModel>().ToArray();
        var holders = Walk(screen).OfType<NCardHolder>().Where(LiveVisible).ToDictionary(h => h.GetInstanceId());
        var options = new List<ApiCombatOption>();
        foreach (var action in actions)
        {
            if (action.Kind == "select_card" && ulong.TryParse(action.Id.AsSpan("select_card:".Length), out var holderId)
                && holders.GetValueOrDefault(holderId)?.CardModel is { } card)
            {
                string cardId = ApiCombatId(card);
                bool isSelected = selected.Contains(card);
                options.Add(new(choiceOnly ? action : action with { Details = new { card = ApiCombatCard(card, card.Pile?.Type ?? PileType.Hand), selected = isSelected } },
                    cardId, card.Type.ToString(), Selected: isSelected) { Hint = new(null, card) });
            }
            else options.Add(new(action));
            var click = dispatch[action.Id];
            apiCombatDispatch.Add(action.Id, () =>
            {
                if (!LiveVisible(screen) || !ReferenceEquals(screen, ActiveScreenContext.Instance.GetCurrentScreen()) ||
                    !ReferenceEquals(completion, Member(screen, "_completionSource")) ||
                    Member(completion, "Task") is Task { IsCompleted: true } || Member(screen, "_screenComplete") is true ||
                    Member(Member(screen, "_peekButton"), "IsPeeking") is true)
                    throw new InvalidOperationException("战斗选牌已更新，重新评估。");
                click();
            });
        }
        object? prefs = Member(screen, "_prefs");
        int min = Member(prefs, "MinSelect") as int? ?? (Member(screen, "_canSkip") is true ? 0 : 1);
        return new(combat, turn, key, details, selected.Length, min, Member(prefs, "MaxSelect") as int? ?? 1, options)
        { PromptKey = (prefs as CardSelectorPrefs?)?.Prompt?.LocEntryKey, SelectedCards = selected };
    }

    private ApiCombatFrame? CaptureApiCombatHand(CombatState combat, int turn, NPlayerHand hand, GameAction? source, string? waitingKey, bool choiceOnly)
    {
        object? completion = Member(hand, "_selectionCompletionSource");
        if (completion == null || Member(completion, "Task") is Task { IsCompleted: true } || hand.PeekButton?.IsPeeking == true
            || NOverlayStack.Instance?.ScreenCount > 0)
            return null;
        string key = "hand:" + ShopObjectKey(completion);
        if (key == waitingKey) return null;
        object? prefs = Member(hand, "_prefs");
        var selectionFilter = Member(hand, "_currentSelectionFilter") as Func<CardModel, bool>;
        var selected = Items(Member(hand, "_selectedCards")).OfType<CardModel>().ToArray();
        int min = Member(prefs, "MinSelect") as int? ?? 1;
        int max = Member(prefs, "MaxSelect") as int? ?? 1;
        var options = new List<ApiCombatOption>();
        var liveHand = LocalCombatPlayer(combat)?.PlayerCombatState?.Hand;
        if (liveHand == null) return null;
        bool IsCurrent() => LiveVisible(hand) && hand.IsInCardSelection && hand.PeekButton?.IsPeeking != true &&
            !(NOverlayStack.Instance?.ScreenCount > 0) && ReferenceEquals(completion, Member(hand, "_selectionCompletionSource")) &&
            Member(completion, "Task") is Task { IsCompleted: false } &&
            Items(Member(hand, "_selectedCards")).OfType<CardModel>().SequenceEqual(selected);
        // Replay occurrences refer to pile order. The UI can sort, recycle or briefly hide
        // holders during drawing. Bind every eligible card before exposing any of them.
        var holders = hand.ActiveHolders.Where(LiveVisible).ToArray();
        foreach (var card in liveHand.Cards)
        {
            if (selected.Length >= max) break;
            if (selected.Contains(card) || selectionFilter?.Invoke(card) == false) continue;
            var holder = Array.Find(holders, h => ReferenceEquals(h.CardModel, card)
                && h.Hitbox.IsEnabled && Member(h, "_isClickable") is not false);
            if (holder == null) return null;
            string id = SelectionActionId(completion, card);
            object details = choiceOnly ? new ShopCardChoice(card.Id.Entry, false, ShopObjectKey(card)) : new { card = ApiCombatCard(card, PileType.Hand) };
            options.Add(new(new(id, "选择「" + card.Title + "」", "select_card", details),
                ApiCombatId(card), card.Type.ToString()) { Hint = new(null, card) });
            apiCombatDispatch.Add(id, () =>
            {
                if (!IsCurrent() || !LiveVisible(holder) || holder.CardNode == null || !ReferenceEquals(holder.CardModel, card) ||
                    !holder.Hitbox.IsEnabled || Member(holder, "_isClickable") is false ||
                    !liveHand.Cards.Contains(card) || selectionFilter?.Invoke(card) == false)
                    throw new InvalidOperationException("等待手牌选择就绪。");
                holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
                if (ReferenceEquals(completion, Member(hand, "_selectionCompletionSource")) &&
                    Member(completion, "Task") is Task { IsCompleted: false } &&
                    !Items(Member(hand, "_selectedCards")).Contains(card))
                    throw new InvalidOperationException("手牌选择已刷新，重新评估。");
            });
        }
        if (Member(hand, "_selectModeConfirmButton") is NClickableControl confirm && Enabled(confirm))
        {
            options.Add(new(new("confirm", "确认手牌选择", "confirm")));
            apiCombatDispatch.Add("confirm", () =>
            {
                if (!IsCurrent()) throw new InvalidOperationException("待确认的手牌已更新。");
                Click(confirm);
            });
        }
        if (options.Count == 0) return null;
        return new(combat, turn, key, choiceOnly ? null : new
        {
            screen = "HandCardSelect", source = source?.GetType().Name,
            sourceCard = source is PlayCardAction play && play.NetCombatCard.ToCardModelOrNull() is { } played
                ? ApiCombatCard(played, PileType.Play) : null,
            mode = hand.CurrentMode.ToString(), prompt = Text(Member(prefs, "Prompt")), minSelect = min, maxSelect = max,
            selected = selected.Select(card => ApiCombatCard(card, PileType.Hand)).ToArray()
        }, selected.Length, min, max, options) { PromptKey = (prefs as CardSelectorPrefs?)?.Prompt?.LocEntryKey, SelectedCards = selected };
    }

    private string ApiCombatId(CardModel card) => apiCombatCardIds.GetValue(card, _ => "c" + ++nextApiCombatId);
    private string ApiCombatId(PotionModel potion) => apiCombatPotionIds.GetValue(potion, _ => "p" + ++nextApiCombatId);
    private static string ApiTargetId(Creature? c) => c?.CombatId?.ToString(CultureInfo.InvariantCulture) ?? "none";
    private static string ApiTargetLabel(Creature? c) =>
        c?.Player is { } p && CoopRun.IsMultiplayer(p.RunState)
            ? CoopRun.Local(p.RunState) == p ? " → 自己" : $" → {CoopRun.Seat(p.RunState, p) + 1} 号队友（{c.CurrentHp} 血）"
            : c == null ? "" : " → " + c.Name;

    private static string ApiCardDescription(CardModel card, PileType pile, Creature? target = null)
    {
        try { return card.GetDescriptionForPile(pile, target); }
        catch { return Text(card.Description); }
    }

    private object ApiCombatCard(CardModel card, PileType pile) => new
    {
        cardId = ApiCombatId(card), modelId = card.Id.ToString(), name = card.Title, description = ApiCardDescription(card, pile),
        type = card.Type.ToString(), card.IsUpgraded, card.CurrentUpgradeLevel, targetType = card.TargetType.ToString(),
        cost = card.EnergyCost.GetResolved(), costsX = card.EnergyCost.CostsX,
        starCost = pile == PileType.Hand ? card.GetStarCostWithModifiers() : card.CurrentStarCost,
        costsStarX = card.HasStarCostX, keywords = card.Keywords.Select(value => value.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
        tags = card.Tags.Select(value => value.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
        dynamicVars = SnapshotDynamicVars(card.DynamicVars), relatedEffects = SnapshotRelatedEffects(card),
        enchantment = SnapshotModel(card.Enchantment), affliction = SnapshotModel(card.Affliction)
    };

    private sealed record ApiCombatObservation(string RunKey, int CurrentActIndex, int TotalFloor, int Turn, object Player,
        object[] Hand, object DrawPile, object[] DiscardPile, object[] ExhaustPile, object[] PlayPile, object[] Enemies, object[] Allies)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public object? Team { get; init; }
    }

    private ApiCombatObservation ApiCombatSnapshot(CombatState combat, Player player, bool opening = false)
    {
        var state = player.PlayerCombatState!;
        var nativeTargets = combat.PlayerCreatures;
        object SnapshotCreature(Creature creature) => new
        {
            id = ApiTargetId(creature), name = creature.Name, hp = creature.CurrentHp, maxHp = creature.MaxHp,
            creature.Block, creature.IsAlive, creature.IsHittable, creature.IsPet, side = creature.Side.ToString(),
            powers = creature.Powers.Select(SnapshotModel).ToArray()
        };
        object[] Cards(CardPile pile) => pile.Cards.Select(c => ApiCombatCard(c, pile.Type)).ToArray();
        return new(NativeRunIdentity(combat.RunState), combat.RunState.CurrentActIndex, combat.RunState.TotalFloor, state.TurnNumber,
            new
            {
                character = SnapshotModel(player.Character), creature = SnapshotCreature(player.Creature), player.Gold,
                state.Energy, state.MaxEnergy, state.Stars, round = combat.RoundNumber, side = combat.CurrentSide.ToString(), phase = state.Phase.ToString(),
                arrows = state.Arrows.Select((slot, index) => new { index, status = slot.Status.ToString(), slot.IsAvailable }).ToArray(),
                orbs = state.OrbQueue.Orbs.Select(orb => new { orb = SnapshotModel(orb), passive = Text(Member(orb, "PassiveVal")),
                    evoke = Text(Member(orb, "EvokeVal")) }).ToArray(), orbCapacity = state.OrbQueue.Capacity,
                relics = player.Relics.Select(SnapshotModel).ToArray(), potionUseLocked = !CanManagePotions(player),
                potions = player.PotionSlots.Select((potion, slot) => potion == null ? null : new
                {
                    slot, potionId = ApiCombatId(potion), potion = SnapshotModel(potion), usage = potion.Usage.ToString(),
                    targetType = potion.TargetType.ToString(), potion.PassesCustomUsabilityCheck, potion.IsQueued
                }).ToArray(),
                player.MaxPotionCount, pets = state.Pets.Select(SnapshotCreature).ToArray(),
                permanentDeck = opening ? null : player.Deck.Cards.Select(card => ApiCombatCard(card, PileType.Deck)).ToArray()
            },
            Cards(state.Hand),
            new
            {
                orderKnown = false,
                cards = state.DrawPile.Cards.OrderBy(card => card.Id.ToString(), StringComparer.Ordinal)
                    .ThenBy(card => card.Title, StringComparer.Ordinal).Select(card => ApiCombatCard(card, PileType.Draw)).ToArray()
            },
            Cards(state.DiscardPile), Cards(state.ExhaustPile), Cards(state.PlayPile),
            combat.Enemies.Select(enemy => (object)new
            {
                creature = SnapshotCreature(enemy), nextMove = Text(Member(enemy.Monster?.NextMove, "Id")),
                intents = enemy.Monster?.NextMove?.Intents.Select(intent => new
                {
                    type = intent.IntentType.ToString(), label = Text(intent.GetIntentLabel(nativeTargets, enemy)),
                    description = intent.HasIntentTip ? intent.GetHoverTip(nativeTargets, enemy).Description : null,
                    targetIds = intent is AttackIntent ? nativeTargets.Select(ApiTargetId).ToArray() : Array.Empty<string>(),
                    damagePerHit = intent is AttackIntent attack ? (int?)attack.GetSingleDamage(nativeTargets, enemy) : null,
                    totalDamage = intent is AttackIntent total ? (int?)total.GetTotalDamage(nativeTargets, enemy) : null,
                    repeats = intent is AttackIntent multiple ? (int?)multiple.Repeats : null
                }).ToArray()
            }).ToArray(), combat.Allies.Where(a => a != player.Creature).Select(SnapshotCreature).ToArray())
            { Team = CoopRun.IsMultiplayer(combat.RunState) ? CoopRun.Team(combat.RunState, player) : null };
    }
}
