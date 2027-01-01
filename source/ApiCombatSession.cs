using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

/// <summary>The model proposes the full turn. Only the main thread validates and dispatches each native step.</summary>
internal sealed class ApiCombatSession(GameAdapter game, ProviderClient provider) : IDisposable
{
    private const int RequestsPerTurn = 2;
    private CombatState? battle;
    private int turn = -1;
    private ActionQueueSet? actionQueue;
    private ActionExecutor? executor;
    private PlayerChoiceSynchronizer? choiceSync;
    private CancellationTokenSource? cancellation;
    private Task<ModelDecision>? pending;
    private Stopwatch? timer;
    private DecisionFrame? requestFrame;
    private ApiCombatPlan? plan;
    private int requests;
    private int cursor;
    private int drawUses;
    private bool validated;
    private bool blocked;
    private bool endSubmitted;
    private GenericHookGameAction? incomingPotion;
    private uint firstTurnHook;
    private (UsePotionAction Action, uint FirstHook)? incomingThrow;
    private readonly HashSet<uint> potionHooks = [];
    private GameAdapter.AutoEndResources? autoEnd;
    private bool dispatching;
    private bool coop;
    private readonly CoopSolver partySolver = new();
    private readonly CoSpiralSession coSpiral = new();
    private readonly CoopCombatPacing partyPacing = new();
    private bool localRemainder;
    private ulong ownerId;
    private (bool LocalPlan, bool Advisor, CombatMethod Engine, CoopStrategy Strategy)? activeMode;
    private sealed record CombatSubmission(string Kind, string Label, uint? TargetId, uint? CardIndex, int? PotionSlot)
    {
        internal static CombatSubmission From(ApiCombatOption option) => new(option.Legal.Kind, option.Legal.Label,
            option.Hint?.Target?.CombatId, option.Hint?.Card is { } card ? NetCombatCard.FromModel(card).CombatCardIndex : null,
            option.Hint?.PotionSlot);

        // Clients receive a reconstructed action. The original card/target can
        // already be gone by then, so match the IDs captured at submission.
        internal bool Matches(GameAction action) => action switch
        {
            PlayCardAction play => Kind == "play_card" && play.TargetId == TargetId && play.NetCombatCard.CombatCardIndex == CardIndex,
            UsePotionAction potion => Kind == "use_potion" && potion.PotionIndex == PotionSlot && potion.TargetId == TargetId,
            EndPlayerTurnAction => Kind == "end_turn",
            UndoEndPlayerTurnAction => Kind == "undo_end_turn",
            _ => false
        };
    }
    private CombatSubmission? awaitingEcho;
    private CombatSubmission? advisedPlay;
    private (ApiCombatOption Move, CombatSubmission Receipt)? solverMove;
    private (ApiCombatOption Move, string Key, IReadOnlyCollection<CardModel> Selected)? solverPick;
    private (string Key, int Selected, string? CardId)? advisedPick;
    private string? promptMarker;
    private (string Key, int Selection, string Id, long SentAt)? choiceSubmitted;
    private ApiCombatFrame? requestCombat;
    private int localPlays;
    private bool manualInput;
    private string? divergence;
    private string? choiceKey;
    private ApiCombatChoice? currentChoice;
    private readonly Queue<ApiCombatChoice> choices = new();
    private readonly HashSet<string> startingHand = new(StringComparer.Ordinal);
    private readonly HashSet<GameAction> submittedActions = new(ReferenceEqualityComparer.Instance);

    internal CombatHint? Hint { get; private set; }
    internal Func<ApiCombatFrame, ApiCombatOption?>? LocalPreference { get; set; }
    internal bool WaitForPreference { get; set; }
    public SolverProgressView Progress { get; private set; } = new("waiting", "等待出牌阶段");
    public event Action<ProviderUsage?>? Usage;
    public event Action<DecisionFrame, string, string, string?>? Planned;
    public event Action<string>? Executed;
    public event Action<Exception>? Failed;

    internal CoSpiralSession CoSpiral => coSpiral;
    internal void PreloadCoSpiral() => coSpiral.Preload();

    public void Tick(AutopilotConfig config, bool localPlan = false)
    {
        var liveBattle = CombatManager.Instance.DebugOnlyGetState();
        if (!game.InCombat || liveBattle == null || GameAdapter.LocalCombatPlayer(liveBattle) is not { } local
            || !CoopRun.CanAct(liveBattle.RunState))
        {
            Reset();
            return;
        }
        int liveTurn = local.PlayerCombatState?.TurnNumber ?? -1;
        var mode = (localPlan, config.AdvisorMode, config.BattleMethod, config.EffectivePartyStrategy);
        if (!ReferenceEquals(battle, liveBattle) || turn != liveTurn || ownerId != local.NetId
            || !ReferenceEquals(actionQueue, RunManager.Instance.ActionQueueSet)
            || !ReferenceEquals(executor, RunManager.Instance.ActionExecutor))
        {
            if (!ReferenceEquals(battle, liveBattle)) provider.ResetSession();
            ResetTurn();
            battle = liveBattle;
            turn = liveTurn;
            ownerId = local.NetId;
            coop = CoopRun.IsMultiplayer(liveBattle.RunState);
            if (coop) firstTurnHook = RunManager.Instance.ActionQueueSynchronizer.NextHookId;
        }
        else if (coop && activeMode is { } previous && previous != mode)
            Pause();

        activeMode = mode;
        AttachQueue();
        if (coop && (local.Creature.IsDead || local.PlayerCombatState == null))
        {
            autoEnd = null;
            partyPacing.Reset();
            AbandonPlan();
            Progress = new("waiting", "等待队友完成战斗");
            return;
        }
        if (coop && submittedActions.Count > 0)
        {
            // The host echoes an action before checking whether it can still run.
            // A canceled action can disappear without an AfterActionExecuted callback.
            if (submittedActions.RemoveWhere(a => a.State == GameActionState.Canceled ||
                a.CompletionTask.IsCanceled || a.CompletionTask.IsFaulted || a.Exception != null) > 0)
            {
                choiceSubmitted = null;
                endSubmitted = false;
                autoEnd = null;
                ClearSolverAdvice();
                partySolver.Reset();
                if (!localPlan) Replan("同步队列已更新，按当前局面重新规划。");
            }
            submittedActions.RemoveWhere(a => a.CompletionTask.IsCompletedSuccessfully);
        }
        if (coop && TickIncomingPotion(local, config.AdvisorMode)) return;
        if (coop && awaitingEcho != null)
        {
            Progress = new("waiting", "等待房主确认", CurrentAction: awaitingEcho.Label);
            return;
        }
        if (!localPlan && string.IsNullOrWhiteSpace(config.Model))
        {
            Progress = new("waiting", "在 F8 配置战斗模型");
            return;
        }
        if (manualInput)
        {
            coSpiral.ClearPosition();
            autoEnd = null;
            manualInput = false;
            partyPacing.Reset();
            partySolver.Reset();
            if (config.AdvisorMode)
            {
                AbandonPlan();
                localRemainder = true;
            }
            else if (!localPlan) Replan("玩家已改变本回合局面。");
        }
        if (blocked || endSubmitted && !coop) return;
        bool waitingForPeers = coop && CombatManager.Instance.IsPlayerReadyToEndTurn(local);
        // A player can undo readiness manually while F9 is paused. Once the
        // native action has settled, the game owns the authoritative status.
        if (coop && endSubmitted && !waitingForPeers && !CombatManager.Instance.PlayerActionsDisabled
            && !submittedActions.Any(a => a is EndPlayerTurnAction or UndoEndPlayerTurnAction && !a.CompletionTask.IsCompleted))
        {
            endSubmitted = false;
            autoEnd = null;
            partySolver.Reset();
            if (!localPlan && requests >= RequestsPerTurn) localRemainder = true;
        }
        if (waitingForPeers || endSubmitted || coop && liveBattle.CurrentSide != CombatSide.Player)
        {
            if (pending != null || plan != null) AbandonPlan();
            if (game.CaptureApiCombatFrame() is { ChoiceKey: not null } forced)
            {
                if (coop && localPlan && (config.EffectivePartyStrategy != CoopStrategy.Follow || config.BattleMethod == CombatMethod.CombatSolver))
                {
                    if (!WaitingForChoice(forced)) TickSolver(forced, config.AdvisorMode);
                }
                else TickLocal(forced, config.AdvisorMode, coop && localPlan);
            }
            else if (waitingForPeers && endSubmitted && !config.AdvisorMode &&
                submittedActions.Count == 0 && autoEnd?.CanResume(liveBattle, local) == true)
            {
                // Only undo our own automatic end. As with a play, wait for the
                // host's echo and the game to unlock the local hand before acting.
                autoEnd = null;
                awaitingEcho = new("undo_end_turn", "取消结束回合", null, null, null);
                try
                {
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new UndoEndPlayerTurnAction(local, liveTurn));
                    partyPacing.Reset(afterGift: true);
                    Progress = new("waiting", "收到支援，继续出牌");
                }
                catch
                {
                    awaitingEcho = null;
                    throw;
                }
            }
            else
            {
                Hint = null;
                Progress = new("waiting", liveBattle.CurrentSide != CombatSide.Player ? "敌方行动" :
                    CombatManager.Instance.AllPlayersReadyToEndTurn() ? "回合结算" : "已结束回合，等待队友");
            }
            return;
        }
        // API advice needs the same stale-position checks as automatic play,
        // even though the player controls the actual timing.
        bool monitorTeam = coop && (!config.AdvisorMode || !localPlan && !localRemainder);
        if (!monitorTeam && pending is { IsCompleted: false })
        {
            Progress = new("search", "模型规划本回合", timer?.Elapsed.TotalSeconds);
            return;
        }

        var frame = game.CaptureApiCombatFrame();
        if (frame == null)
        {
            if (coop || config.AdvisorMode) Hint = null;
            if (coop || config.AdvisorMode || pending == null && plan == null) Progress = new("waiting", "等待出牌或选牌阶段");
            return;
        }
        if (coop && frame.ChoiceKey == null && submittedActions.Count > 0) return;
        if (coop && frame.ChoiceKey == null) frame = CoopPotionSupport.Filter(frame);
        if (coop && WaitingForChoice(frame)) return;
        if (monitorTeam)
        {
            if (frame.ChoiceKey == null && WaitForTeam(frame, config))
            {
                // Prepare during the user's cooldown. Any peer action invalidates this snapshot.
                if (localPlan && config.EffectivePartyStrategy != CoopStrategy.Follow &&
                    localPlays < 64 && !CoopHexRoute.Active(frame.Battle))
                    coSpiral.Poll(frame, config, out _, out _);
                return;
            }
            if (pending is { IsCompleted: false })
            {
                Progress = new("search", "模型规划本回合", timer?.Elapsed.TotalSeconds);
                return;
            }
        }
        if (localPlan || localRemainder)
        {
            if (coop && localPlan && config.EffectivePartyStrategy != CoopStrategy.Follow && frame.ChoiceKey == null &&
                localPlays < 64 && !CoopHexRoute.Active(frame.Battle) && TickCoSpiral(frame, config)) return;
            if (coop && localPlan && (config.EffectivePartyStrategy != CoopStrategy.Follow || config.BattleMethod == CombatMethod.CombatSolver))
                TickSolver(frame, config.AdvisorMode);
            else
                TickLocal(frame, config.AdvisorMode, localPlan);
            return;
        }

        if (pending != null)
        {
            ReadPlan(frame);
            if (plan == null) return;
        }
        if (plan == null)
        {
            if (!config.AdvisorMode && config.LocalMechanicalActions && MechanicalAction(frame) is { } mechanical)
            {
                if (!WaitForPlay(frame)) Dispatch(mechanical, frame);
                return;
            }
            StartRequest(config, frame);
            return;
        }
        if (config.AdvisorMode)
        {
            Advance(frame, advisor: true);
            return;
        }
        if (WaitForPlay(frame)) return;
        if (!validated)
        {
            if (!coop && game.BuildApiCombatRequest(frame, divergence).Token != requestFrame!.Token)
            {
                Replan("战斗局面已更新，请按当前快照继续。");
                return;
            }
            validated = true;
        }

        Advance(frame);
    }

    private bool TickIncomingPotion(Player player, bool advisor)
    {
        var hook = GameAdapter.IncomingPotionChoice(player, firstTurnHook, potionHooks);
        if (incomingPotion != hook)
        {
            incomingPotion = hook;
            choiceSubmitted = null;
            if (hook == null)
            {
                Hint = null;
                MarkPrompt(null, null);
                return false;
            }
            // The previous hand and any queued choices in its plan are stale.
            // Keep submitted actions and their network receipts intact.
            AbandonPlan();
            partySolver.Reset();
            if (requests >= RequestsPerTurn) localRemainder = true;
        }
        if (hook == null) return false;
        if (hook.State == GameActionState.GatheringPlayerChoice &&
            game.CaptureForcedChoice() is { ChoiceKey: not null } frame)
        {
            if (hook.ChoiceContext?.Source is PotionModel potion)
                frame = frame with { PotionChoice = ForcedChoicePolicy.PotionPrompt(
                    potion.Id.Entry, frame.ChoiceKey, frame.PromptKey) };
            TickLocal(frame, advisor, usePreference: false);
        }
        else
        {
            Hint = null;
            MarkPrompt(null, null);
            Progress = new("waiting", "等待队友药水结算");
        }
        return true;
    }

    private bool WaitForTeam(ApiCombatFrame frame, AutopilotConfig config)
    {
        long now = Environment.TickCount64;
        if (partyPacing.Observe(now, CoopTeam.Stamp(frame)))
        {
            coSpiral.ClearPosition();
            // An external change can leave a cached defense legal but pointless.
            // Our own plays open fresh windows and keep their expected follow-ups.
            partySolver.Invalidate();
            if (plan != null || pending != null) Replan("队伍局面已变化，重新评估出牌。");
        }
        if (config.AdvisorMode) return false;
        if (MechanicalAction(frame) is { Legal.Kind: "end_turn" })
        {
            // With no legal card or potion the end-turn receipt can go out
            // immediately. A later gift still uses the native undo path.
            partyPacing.BeforeSearch(now, config, peersActive: false, urgent: true);
            return false;
        }
        bool active = false, urgent = false;
        foreach (var player in frame.Battle.Players)
        {
            var body = player.Creature;
            if (!body.IsAlive) continue;
            if (player.NetId != ownerId && !CombatManager.Instance.IsPlayerReadyToEndTurn(player)) active = true;
            if (CoopTeam.Incoming(frame, body) >= (long)body.CurrentHp + body.Block ||
                CoopTactics.Sandpit(frame, body) is { Amount: 1 }) urgent = true;
        }
        long remaining = partyPacing.BeforeSearch(now, config, active, urgent);
        if (remaining == 0) return false;
        Hint = null;
        Progress = new("waiting", $"等待队友出牌 · {remaining / 1000d:F1} 秒");
        return true;
    }

    // Hold no card, target, pointer or callback across ticks. Each engine matches
    // its next step against a freshly captured option list before committing it.
    private bool WaitForPlay(ApiCombatFrame frame)
    {
        if (!coop || frame.ChoiceKey != null) return false;
        long remaining = partyPacing.BeforePlay(Environment.TickCount64);
        if (remaining == 0) return false;
        Hint = null;
        Progress = new("waiting", $"准备出牌 · {remaining / 1000d:F1} 秒");
        return true;
    }

    private void StartRequest(AutopilotConfig config, ApiCombatFrame frame)
    {
        if (requests >= RequestsPerTurn)
        {
            Hold(divergence ?? "由你操作本回合");
            return;
        }
        requests++;
        requestCombat = frame;
        requestFrame = game.BuildApiCombatRequest(frame, divergence);
        startingHand.Clear();
        foreach (string id in game.ApiCombatHandIds(frame)) startingHand.Add(id);
        cancellation = new CancellationTokenSource();
        pending = provider.DecideAsync(config, DecisionContext.CombatTurn(requestFrame), cancellation.Token);
        timer = Stopwatch.StartNew();
        Progress = new("search", "模型规划本回合", 0);
    }

    private void ReadPlan(ApiCombatFrame frame)
    {
        var result = pending!;
        pending = null;
        cancellation?.Dispose();
        cancellation = null;
        try
        {
            var decision = result.GetAwaiter().GetResult();
            Usage?.Invoke(decision.Usage);
            // Other players' HP, intents and relics can change continuously during
            // inference. Match this player's legal steps live, never replay a stale prompt.
            if (coop && (requestCombat?.ChoiceKey != frame.ChoiceKey || requestCombat?.Selected != frame.Selected))
            {
                Replan("选牌状态已更新。");
                return;
            }
            plan = ApiCombatPlan.Read(decision);
            var first = plan.Steps[0];
            if (!first.Optional && first.ActionIds.Length > 0 && MatchStep(frame, first) == null)
                throw new ModelProtocolException("首个战斗动作需要来自当前可用动作。");
            var firstAction = MatchStep(frame, first);
            Hint = firstAction?.Hint;
            int cardSteps = plan.Steps.Count(step => step.DrawRule != null || step.ActionIds.Any(id => id.StartsWith("play:", StringComparison.Ordinal)));
            int potionSteps = plan.Steps.Count(step => step.ActionIds.Any(id => id.StartsWith("potion:", StringComparison.Ordinal)));
            string title = "本回合安排 " + cardSteps + " 步出牌" + (potionSteps > 0 ? "、使用药水" : "") +
                (firstAction != null ? " · " + firstAction.Legal.Label : "");
            Progress = new("advice", "本回合计划就绪", TotalActions: plan.Steps.Count, CurrentAction: firstAction?.Legal.Label ?? title, Detail: plan.Reason);
            Planned?.Invoke(requestFrame!, title, plan.Reason, plan.Summary);
        }
        catch (ModelProtocolException ex)
        {
            provider.DiscardLastDecision();
            Replan(ex.Message);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ProviderConfigurationException or ProviderTransientException
            or TimeoutException or InvalidOperationException)
        {
            // A provider/configuration failure should not spend another request for every frame.
            AbandonPlan();
            if (coop)
            {
                localRemainder = true;
                Progress = new("waiting", "本回合转为联机本地策略");
            }
            else Hold(ex.Message);
            Failed?.Invoke(ex);
        }
    }

    private void Advance(ApiCombatFrame frame, bool advisor = false)
    {
        // A card-picker click does not enqueue a PlayCardAction. Advance an explicit
        // pick only after its prompt closes or the native selection acknowledges it.
        if (advisor && advisedPick is { } pick && (pick.Key != frame.ChoiceKey ||
            frame.Selected > pick.Selected && pick.CardId != null &&
            !frame.Options.Any(o => o.CardId == pick.CardId && !o.Selected)))
        {
            advisedPick = null;
            cursor++;
        }
        if (!StringComparer.Ordinal.Equals(choiceKey, frame.ChoiceKey))
        {
            choiceKey = frame.ChoiceKey;
            currentChoice = choiceKey != null && choices.TryDequeue(out var expected) ? expected : null;
        }
        while (cursor < plan!.Steps.Count)
        {
            var step = plan.Steps[cursor];
            if (frame.ChoiceKey != null)
            {
                if (currentChoice == null && step.Choices.Length > 0 && step.ActionIds.Length == 0 && step.DrawRule == null)
                {
                    InstallChoices(step.Choices);
                    choices.TryDequeue(out currentChoice);
                    cursor++;
                }

                if (currentChoice != null)
                {
                    var choiceOption = MatchChoice(frame, currentChoice);
                    if (choiceOption != null) Offer(choiceOption);
                    else Changed("战斗选牌的候选或数量已变化。");
                    return;
                }
            }

            var option = MatchStep(frame, step);
            if (option == null)
            {
                var forced = frame.ChoiceKey == null ? null : ForcedChoice(frame);
                if (forced != null) { Offer(forced); return; }
                if (step.Optional || (step.DrawRule != null && drawUses > 0))
                {
                    cursor++;
                    drawUses = 0;
                    continue;
                }
                Changed(frame.ChoiceKey != null ? "当前出牌触发了计划以外的选牌。" :
                    "局面变化使当前战斗计划的下一步失效。");
                return;
            }
            if (!advisor) AcceptStep(step, frame.ChoiceKey == null);
            else if (frame.ChoiceKey is { } key) advisedPick = (key, frame.Selected, option.CardId);
            Offer(option);
            return;
        }

        void Offer(ApiCombatOption option)
        {
            if (!advisor) { Dispatch(option, frame); return; }
            advisedPlay = frame.ChoiceKey == null ? CombatSubmission.From(option) : null;
            MarkPrompt(frame, option);
            Hint = option.Hint;
            string title = frame.ChoiceKey != null ? "战斗选牌建议" : coop ? "联机回合建议" : "本回合建议";
            Progress = new("advice", title, CompletedActions: cursor, TotalActions: plan!.Steps.Count,
                CurrentAction: option.Legal.Label, Detail: plan.Reason);
        }

        void Changed(string reason)
        {
            if (!advisor) { Replan(reason); return; }
            // A manual detour should never start a new API request for every card.
            AbandonPlan();
            localRemainder = true;
            TickLocal(frame, true, false);
        }
    }

    private void MarkPrompt(ApiCombatFrame? frame, ApiCombatOption? option)
    {
        // Card and enemy arrows are owned by the combat overlay. Confirm/skip
        // buttons have no card hint and need the native selector marker instead.
        string? key = frame?.ChoiceKey != null && option is { Hint: null }
            ? frame.ChoiceKey + "/" + option.Legal.Id : null;
        if (promptMarker == key) return;
        promptMarker = key;
        if (key == null) game.ClearAdviceHighlight();
        else game.ShowAdviceHighlight(option!.Legal);
    }

    private void AcceptStep(ApiCombatStep step, bool play)
    {
        if (play) InstallChoices(step.Choices);
        if (step.DrawRule == null || ++drawUses >= step.DrawRule.Count)
        {
            cursor++;
            drawUses = 0;
        }
    }

    private void InstallChoices(IEnumerable<ApiCombatChoice> expected)
    {
        choices.Clear();
        foreach (var choice in expected) choices.Enqueue(choice);
    }

    private ApiCombatOption? MatchStep(ApiCombatFrame frame, ApiCombatStep step) =>
        MatchPlanStep(frame, step, startingHand, requestCombat, coop);

    internal static ApiCombatOption? MatchPlanStep(ApiCombatFrame frame, ApiCombatStep step, IReadOnlySet<string> startingHand,
        ApiCombatFrame? requestCombat, bool coop)
    {
        if (step.DrawRule is { } rule)
        {
            if (frame.ChoiceKey != null) return null;
            return frame.Options.Where(option => option.Legal.Kind == "play_card" && option.CardId != null
                && !startingHand.Contains(option.CardId) && option.Cost <= rule.MaxCost
                && string.Equals(option.CardType, rule.CardType, StringComparison.OrdinalIgnoreCase)
                && (rule.Target == "lowest_hp_enemy" ? option.IsEnemy
                    : rule.Target == "self" ? option.Hint?.Target != null && option.Hint.Target == frame.Actor?.Creature
                    : option.TargetHealth == null))
                .OrderBy(option => rule.Target == "lowest_hp_enemy" ? option.TargetHealth : option.Cost)
                .ThenBy(option => option.Cost).FirstOrDefault();
        }
        foreach (var id in step.ActionIds)
        {
            // The UI may reassign a holder while the model is thinking. Follow the card
            // originally shown in the request, within the same selection only.
            if (id.StartsWith("select_card:", StringComparison.Ordinal))
            {
                if (frame.ChoiceKey == null || requestCombat?.ChoiceKey != frame.ChoiceKey) continue;
                var cardId = requestCombat.Options.FirstOrDefault(o => o.Legal.Id == id && !o.Selected)?.CardId;
                if (cardId != null && frame.Options.FirstOrDefault(o => !o.Selected && o.CardId == cardId &&
                    o.Legal.Kind == "select_card") is { } selection) return selection;
                continue;
            }
            if (frame.Options.FirstOrDefault(option => option.Legal.Id == id) is { } match) return match;
        }
        if (coop && frame.ChoiceKey == null)
        {
            // A teammate may have finished the intended enemy. Preserve the exact
            // card instance and retarget only attacks, never support or potion actions.
            foreach (var id in step.ActionIds)
            {
                if (!id.StartsWith("play:", StringComparison.Ordinal)) continue;
                var parts = id.Split(':');
                if (parts.Length != 3 || !uint.TryParse(parts[2], out var previous)
                    || frame.Battle.GetCreature(previous) is { IsAlive: true }) continue;
                var replacement = frame.Options.Where(o => o.IsEnemy && o.CardType == "Attack" && o.CardId == parts[1])
                    .OrderBy(o => o.TargetHealth).FirstOrDefault();
                if (replacement != null) return replacement;
            }
        }
        return null;
    }

    private ApiCombatOption? MatchChoice(ApiCombatFrame frame, ApiCombatChoice choice)
    {
        if (choice.Count < frame.MinSelect || choice.Count > frame.MaxSelect) return null;
        if (choice.Count == 0 && frame.Selected == 0)
            return frame.Options.FirstOrDefault(option => option.Legal.Kind is "alternative" or "confirm");
        if (frame.Selected >= choice.Count)
            return frame.Options.FirstOrDefault(option => option.Legal.Kind == "confirm");
        var candidates = frame.Options.Where(option => option.Legal.Kind == "select_card" && !option.Selected).ToArray();
        foreach (var id in choice.CardIds)
            if (candidates.FirstOrDefault(option => option.CardId == id) is { } match) return match;
        var matching = candidates.Where(option => option.Hint?.Card != null &&
            choice.CardTypes.Contains(option.CardType, StringComparer.OrdinalIgnoreCase));
        return GameAdapter.RankCombatCards(frame, matching.ToArray(), ReservedCards())?.Option;
    }

    private HashSet<string> ReservedCards() =>
        plan!.Steps.Skip(cursor).Where(step => !step.Optional).SelectMany(step => step.ActionIds)
            .Where(id => id.StartsWith("play:", StringComparison.Ordinal)).Select(id => id.Split(':')[1])
            .ToHashSet(StringComparer.Ordinal);

    private static ApiCombatOption? MechanicalAction(ApiCombatFrame frame)
    {
        if (frame.ChoiceKey == null)
            return frame.Options.Count == 1 && frame.Options[0].Legal.Kind == "end_turn" ? frame.Options[0] : null;
        var confirm = frame.Options.FirstOrDefault(o => o.Legal.Kind == "confirm");
        if (frame.Selected >= frame.MaxSelect && frame.Selected >= frame.MinSelect) return confirm;
        if (frame.Options.Any(o => o.Legal.Kind is "alternative" or "cancel_selection")) return null;
        var picks = frame.Options.Where(o => !o.Selected && o.Legal.Kind is "select_card" or "select_bundle").ToArray();
        if (picks.Length == 0 && frame.Selected >= frame.MinSelect) return confirm;
        return picks.Length == 1 && frame.Selected + 1 == frame.MinSelect ? picks[0] : null;
    }

    private ApiCombatOption? ForcedChoice(ApiCombatFrame frame)
    {
        if (plan!.Steps[cursor].ActionIds.Any(id => id.StartsWith("select_", StringComparison.Ordinal))) return null;
        if (MechanicalAction(frame) is { } action) return action;
        // A triggered mandatory discard that wasn't in the model's turn plan needn't
        // spend another request. Never substitute for a named selection that went stale.
        if (frame.PromptKey is not ("TO_DISCARD" or "TO_EXHAUST") || frame.MinSelect == 0) return null;
        if (frame.Selected >= frame.MinSelect) return frame.Options.FirstOrDefault(o => o.Legal.Kind == "confirm");
        var candidates = frame.Options.Where(o => o is { Selected: false, Legal.Kind: "select_card", Hint.Card: not null }).ToArray();
        return GameAdapter.RankCombatCards(frame, candidates, ReservedCards())?.Option;
    }

    private bool WaitingForChoice(ApiCombatFrame frame)
    {
        if (choiceSubmitted is { } previous && previous.Key == frame.ChoiceKey &&
            previous.Selection == frame.ChoiceStamp() && frame.Options.Any(o => o.Legal.Id == previous.Id && !o.Selected))
        {
            // Only local selection controls can be retried. Queued plays, throws
            // and end-turn requests always wait for their native network echo.
            if (Environment.TickCount64 - previous.SentAt < 1500) return true;
            partySolver.Reset();
        }
        choiceSubmitted = null;
        return false;
    }

    private bool TickCoSpiral(ApiCombatFrame frame, AutopilotConfig config)
    {
        if (!coSpiral.Poll(frame, config, out var action, out string phase)) return false;
        ClearSolverAdvice();
        Hint = null;
        if (action == null)
        {
            Progress = new("search", phase);
            return true;
        }
        if (config.AdvisorMode)
        {
            Hint = action.Hint;
            MarkPrompt(frame, action);
            Progress = new("advice", phase, CurrentAction: action.Legal.Label);
            return true;
        }
        if (WaitForPlay(frame)) return true;
        if (Dispatch(action, frame))
        {
            Godot.GD.Print($"[CoSpiral] submitted strategy={config.EffectivePartyStrategy} turn={frame.Turn} move={action.Legal.Id}");
            Progress = new("deployment", phase, CurrentAction: action.Legal.Label);
        }
        coSpiral.ClearPosition();
        partySolver.Reset();
        return true;
    }

    private void TickSolver(ApiCombatFrame frame, bool advisor)
    {
        // On a client the UI marks a potion queued before the host echoes its
        // action. Keep the proposal until we can check the actual recipient.
        if (advisor && frame.ChoiceKey == null && solverMove is { Move.Hint.PotionSlot: int slot } &&
            GameAdapter.LocalCombatPlayer(frame.Battle) is { } me &&
            (uint)slot < (uint)me.PotionSlots.Count && me.PotionSlots[slot]?.IsQueued == true)
        {
            Hint = null;
            Progress = new("waiting", "等待房主确认");
            return;
        }
        if (advisor) CheckSolverPick(frame);
        solverPick = null;
        solverMove = null;
        var action = partySolver.Poll(frame, localPlays, out var view);
        Hint = advisor ? action?.Hint : null;
        Progress = view;
        if (advisor) MarkPrompt(frame, action);
        if (action == null) return;
        if (advisor)
        {
            // Keep the proposal itself: the route commits by identity, while
            // a joining client receives a reconstructed network action.
            if (frame.ChoiceKey is { } key) solverPick = (action, key, frame.SelectedCards);
            else solverMove = (action, CombatSubmission.From(action));
            Progress = view with { Mode = "advice", CurrentAction = action.Legal.Label };
            return;
        }
        if (WaitForPlay(frame)) return;
        if (Dispatch(action, frame))
        {
            partySolver.Submitted(action);
            Progress = view with { Mode = "deployment", CurrentAction = action.Legal.Label };
        }
        else partySolver.Reset();
    }

    private void TickLocal(ApiCombatFrame frame, bool advisor, bool usePreference)
    {
        if (WaitingForChoice(frame)) return;
        var preferred = usePreference ? LocalPreference?.Invoke(frame) : null;
        if (preferred == null && usePreference && WaitForPreference)
        {
            Hint = null;
            Progress = new("search", "SpireAdvisor 联机评估");
            return;
        }
        var action = preferred == null ? null : frame.Options.FirstOrDefault(o => o.Legal.Id == preferred.Legal.Id);
        action ??= CoopCombatPolicy.Pick(frame, localPlays);
        if (coop && usePreference && localPlays < 64 && frame.ChoiceKey == null)
            action = CoopTeam.Select(frame, action, preferred != null);
        if (action == null)
        {
            Hint = null;
            Progress = new("waiting", "等待选牌界面就绪");
            return;
        }
        if (advisor)
        {
            Hint = action.Hint;
            MarkPrompt(frame, action);
            Progress = new("advice", !coop ? "本地战斗建议" : preferred == null ? "联机战斗建议" :
                ReferenceEquals(preferred, action) ? "SpireAdvisor 联机建议" : "联机支援建议", CurrentAction: action.Legal.Label);
            return;
        }
        if (!WaitForPlay(frame)) Dispatch(action, frame);
    }

    private bool Dispatch(ApiCombatOption option, ApiCombatFrame? frame = null)
    {
        try
        {
            if (coop && (GameAdapter.LocalCombatPlayer(battle)?.NetId != ownerId || !CoopRun.CanAct(battle?.RunState))) return false;
            if (coop && frame is { ChoiceKey: null } && !partyPacing.Current(CoopTeam.Stamp(frame)))
            {
                if (plan != null) Replan("队伍局面已变化，重新评估出牌。");
                return false;
            }
            dispatching = true;
            if (coop && option.Legal.Kind is "play_card" or "use_potion" or "end_turn")
                awaitingEcho = CombatSubmission.From(option);
            if (coop && option.Legal.Kind == "end_turn" && GameAdapter.LocalCombatPlayer(battle)?.PlayerCombatState is { } state)
                autoEnd = GameAdapter.AutoEndResources.Capture(state);
            if (coop && frame?.ChoiceKey is { } key)
                choiceSubmitted = (key, frame.ChoiceStamp(), option.Legal.Id, Environment.TickCount64);
            game.ExecuteApiCombatOption(option.Legal.Id);
            if (coop && frame?.ChoiceKey == null) partyPacing.OwnAction(Environment.TickCount64);
            endSubmitted |= option.Legal.Kind == "end_turn";
            if (coop && option.Legal.Kind == "play_card") localPlays++;
            Progress = new("deployment", incomingPotion != null ? "处理队友药水" : endSubmitted ? "回合结算" : "执行回合计划",
                CompletedActions: plan == null ? null : cursor, TotalActions: plan?.Steps.Count, CurrentAction: option.Legal.Label);
            Executed?.Invoke(option.Legal.Label);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            if (frame?.ChoiceKey == null)
            {
                autoEnd = null;
                awaitingEcho = null;
            }
            choiceSubmitted = null;
            Replan(ex.Message);
            return false;
        }
        finally { dispatching = false; }
    }

    private void AttachQueue()
    {
        var nativeQueue = RunManager.Instance.ActionQueueSet;
        if (ReferenceEquals(actionQueue, nativeQueue) && ReferenceEquals(executor, RunManager.Instance.ActionExecutor)) return;
        DetachQueue();
        actionQueue = nativeQueue;
        executor = RunManager.Instance.ActionExecutor;
        actionQueue.ActionEnqueued += ObserveQueue;
        if (coop) executor.BeforeActionExecuted += ObserveThrow;
        executor.AfterActionExecuted += ObserveResult;
        if (coop && RunManager.Instance.PlayerChoiceSynchronizer is { } sync)
        {
            choiceSync = sync;
            sync.PlayerChoiceReceived += ObserveSolverPick;
        }
    }

    private void DetachQueue()
    {
        if (actionQueue != null) actionQueue.ActionEnqueued -= ObserveQueue;
        if (executor != null)
        {
            executor.BeforeActionExecuted -= ObserveThrow;
            executor.AfterActionExecuted -= ObserveResult;
        }
        if (choiceSync != null) choiceSync.PlayerChoiceReceived -= ObserveSolverPick;
        choiceSync = null;
        actionQueue = null;
        executor = null;
    }

    private void ClearSolverAdvice()
    {
        if (solverMove == null && solverPick == null) return;
        solverMove = null;
        solverPick = null;
        Hint = null;
        MarkPrompt(null, null);
    }

    private void CheckSolverPick(ApiCombatFrame frame)
    {
        if (solverPick is not { } pick) return;
        // A multi-pick window stays open between clicks. Only consume the
        // recommended instance, never a different copy of the same card.
        if (pick.Key != frame.ChoiceKey)
        {
            if (pick.Move.Legal.Kind is "confirm" or "alternative") partySolver.Submitted(pick.Move);
            else partySolver.Reset();
            return;
        }
        if (pick.Selected.SequenceEqual(frame.SelectedCards, ReferenceEqualityComparer.Instance)) return;
        if (pick.Move.Hint?.Card is { } card && frame.Selected == pick.Selected.Count + 1 &&
            frame.SelectedCards.Contains(card, ReferenceEqualityComparer.Instance) &&
            pick.Selected.All(old => frame.SelectedCards.Contains(old, ReferenceEqualityComparer.Instance)))
            partySolver.Submitted(pick.Move);
        else partySolver.Reset();
    }

    private void ObserveSolverPick(Player player, uint _, NetPlayerChoiceResult result)
    {
        // Single picks can close the screen before the next tick. The native
        // choice receipt includes the exact cards chosen even in that case.
        if (player.NetId != ownerId || solverPick is not { } pick || result.combatCards is not { } cards) return;
        var next = pick.Move.Hint?.Card;
        bool Contains(CardModel card) => cards.Any(c => ReferenceEquals(c.ToCardModelOrNull(), card));
        if (cards.Count == pick.Selected.Count + (next == null ? 0 : 1) &&
            pick.Selected.All(Contains) && (next == null || Contains(next)))
            partySolver.Submitted(pick.Move);
        else partySolver.Reset();
        ClearSolverAdvice();
    }

    private void ObserveQueue(GameAction action)
    {
        if (action.OwnerId != ownerId)
        {
            if (coop && action is PlayCardAction or UsePotionAction)
            {
                partyPacing.PeerActed();
                ClearSolverAdvice();
                partySolver.Invalidate();
            }
            return;
        }
        if (action is not (PlayCardAction or UsePotionAction or EndPlayerTurnAction or UndoEndPlayerTurnAction)) return;
        if (activeMode is { Advisor: true, LocalPlan: true, Engine: CombatMethod.CombatSolver } &&
            !manualInput && solverMove is { } suggested && suggested.Receipt.Matches(action))
        {
            partySolver.Submitted(suggested.Move, advisor: true);
            ClearSolverAdvice();
            partyPacing.OwnAction(Environment.TickCount64);
            if (action is PlayCardAction) localPlays++;
            submittedActions.Add(action);
            Progress = new("waiting", "等待当前动作结算");
            return;
        }
        if (activeMode is { Advisor: true, LocalPlan: false } && !manualInput &&
            advisedPlay?.Matches(action) == true && plan != null && cursor < plan.Steps.Count)
        {
            // The same card played at another target changes the line. Only the
            // matching native receipt unlocks this step's nested choice preferences.
            advisedPlay = null;
            Hint = null;
            if (coop) partyPacing.OwnAction(Environment.TickCount64);
            AcceptStep(plan.Steps[cursor], true);
            submittedActions.Add(action);
            Progress = new("waiting", "等待当前动作结算");
            if (action is EndPlayerTurnAction) { AbandonPlan(); localRemainder = true; }
            return;
        }
        if (dispatching || awaitingEcho?.Matches(action) == true)
        {
            awaitingEcho = null;
            submittedActions.Add(action);
        }
        else
        {
            // F9 leaves this listener attached. A manual undo/re-end while
            // paused must transfer ownership even when no Tick is running.
            autoEnd = null;
            if (activeMode != null) manualInput = true;
        }
    }

    // Distilled Chaos can create several separate choices attributed to its
    // auto-played cards. Only include hooks generated during the targeted throw.
    private void ObserveThrow(GameAction action)
    {
        if (action is UsePotionAction { TargetId: { } target } use && use.OwnerId != ownerId &&
            GameAdapter.LocalCombatPlayer(battle)?.Creature.CombatId == target)
            incomingThrow = (use, RunManager.Instance.ActionQueueSynchronizer.NextHookId);
    }

    private void ObserveResult(GameAction action)
    {
        if (incomingThrow is { } gift && action == gift.Action)
        {
            uint end = RunManager.Instance.ActionQueueSynchronizer.NextHookId;
            for (uint id = gift.FirstHook; id < end; id++) potionHooks.Add(id);
            incomingThrow = null;
        }
        if (coop && action.OwnerId != ownerId && action is PlayCardAction or UsePotionAction)
        {
            partyPacing.PeerActed(settled: action.Exception == null);
            ClearSolverAdvice();
            partySolver.Invalidate();
        }
        if (!submittedActions.Remove(action)) return;
        if (action.Exception != null || (coop || activeMode is { Advisor: true }) && action is PlayCardAction { PlayerChoiceContext: null }
            or UsePotionAction { PlayerChoiceContext: null }) { endSubmitted = false; manualInput = activeMode != null; }
    }

    private void Replan(string reason)
    {
        AbandonPlan();
        divergence = reason;
        if (coop && requests >= RequestsPerTurn) localRemainder = true;
        else if (requests >= RequestsPerTurn) Hold(reason);
        else Progress = new("waiting", "更新本回合计划", Detail: reason);
    }

    private void Hold(string reason)
    {
        blocked = true;
        Progress = new("waiting", "由你操作本回合", Detail: reason);
    }

    private void AbandonPlan()
    {
        if (pending != null)
        {
            cancellation?.Cancel();
            if (pending.IsFaulted) _ = pending.Exception;
            else if (!pending.IsCompleted)
                _ = pending.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            // A canceled completion has its own session revision and cannot become context for the next plan.
            provider.ResetSession();
        }
        cancellation?.Dispose();
        cancellation = null;
        pending = null;
        timer = null;
        startingHand.Clear();
        requestFrame = null;
        requestCombat = null;
        ClearSolverAdvice();
        advisedPlay = null;
        advisedPick = null;
        MarkPrompt(null, null);
        Hint = null;
        plan = null;
        validated = false;
        choiceKey = null;
        currentChoice = null;
        choices.Clear();
        cursor = 0;
        drawUses = 0;
    }

    private void ClearPlanning()
    {
        coSpiral.ClearPosition();
        partyPacing.Reset();
        partySolver.Reset();
        AbandonPlan();
        activeMode = null;
        WaitForPreference = false;
        requests = 0;
        blocked = manualInput = false;
        localRemainder = false;
        divergence = null;
        Progress = new("waiting", "等待出牌阶段");
    }

    // A client may pause after sending RequestEnqueue and before the host's
    // ActionEnqueued arrives. Keep the listener and native turn receipts live
    // across F9, mode changes and API edits, but drop the old model plan.
    public void Pause()
    {
        if (!coop || battle == null || !ReferenceEquals(battle, CombatManager.Instance.DebugOnlyGetState())
            || !ReferenceEquals(actionQueue, RunManager.Instance.ActionQueueSet)
            || !ReferenceEquals(executor, RunManager.Instance.ActionExecutor)
            || GameAdapter.LocalCombatPlayer(battle) is not { } player
            || ownerId != player.NetId || turn != player.PlayerCombatState?.TurnNumber
            || !CoopRun.CanAct(battle.RunState))
        {
            Reset();
            return;
        }
        ClearPlanning();
        provider.ResetSession();
    }

    private void ResetTurn()
    {
        ClearPlanning();
        // Only a new turn or an intervening manual action invalidates the
        // resource snapshot taken before our own automatic end.
        autoEnd = null;
        endSubmitted = false;
        incomingPotion = null;
        incomingThrow = null;
        potionHooks.Clear();
        awaitingEcho = null;
        choiceSubmitted = null;
        localPlays = 0;
        submittedActions.Clear();
    }

    public void Reset()
    {
        WaitForPreference = false;
        if (battle == null) return;
        ResetTurn();
        DetachQueue();
        battle = null;
        turn = -1;
        provider.ResetSession();
    }

    public void Dispose()
    {
        Reset();
        coSpiral.Dispose();
    }
}
