using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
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
    private bool dispatching;
    private bool coop;
    private readonly CoopSolver partySolver = new();
    private bool localRemainder;
    private ulong ownerId;
    private (bool LocalPlan, bool Advisor, CombatMethod Engine)? activeMode;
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
            _ => false
        };
    }
    private CombatSubmission? awaitingEcho;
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
        var mode = (localPlan, config.AdvisorMode, config.BattleMethod);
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
        }
        else if (coop && activeMode is { } previous && previous != mode)
            Pause();

        activeMode = mode;
        AttachQueue();
        if (coop && (local.Creature.IsDead || local.PlayerCombatState == null))
        {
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
                partySolver.Reset();
                if (!localPlan) Replan("同步队列已更新，按当前局面重新规划。");
            }
            submittedActions.RemoveWhere(a => a.CompletionTask.IsCompletedSuccessfully);
        }
        if (coop && awaitingEcho != null)
        {
            Progress = new("waiting", "等待房主确认", CurrentAction: awaitingEcho.Label);
            return;
        }
        if (!localPlan && string.IsNullOrWhiteSpace(config.Model))
        {
            Progress = new("waiting", "在「设置 → 模型」配置战斗模型");
            return;
        }
        if (manualInput)
        {
            manualInput = false;
            partySolver.Reset();
            if (config.AdvisorMode)
            {
                AbandonPlan();
                if (coop) localRemainder = true;
                else Hold("你的行动已记录，下回合继续建议。");
            }
            else if (!localPlan) Replan("玩家已改变本回合局面。");
        }
        if (blocked || endSubmitted && !coop) return;
        bool waitingForPeers = coop && CombatManager.Instance.IsPlayerReadyToEndTurn(local);
        // A player can undo readiness manually while F9 is paused. Once the
        // native action has settled, the game owns the authoritative status.
        if (coop && endSubmitted && !waitingForPeers && !CombatManager.Instance.PlayerActionsDisabled
            && !submittedActions.Any(a => a is EndPlayerTurnAction && !a.CompletionTask.IsCompleted))
            endSubmitted = false;
        if (waitingForPeers || endSubmitted || coop && liveBattle.CurrentSide != CombatSide.Player)
        {
            if (pending != null || plan != null) AbandonPlan();
            if (game.CaptureApiCombatFrame() is { ChoiceKey: not null } forced)
            {
                if (coop && localPlan && config.BattleMethod == CombatMethod.CombatSolver)
                {
                    if (!WaitingForChoice(forced)) TickSolver(forced, config.AdvisorMode);
                }
                else TickLocal(forced, config.AdvisorMode, coop && localPlan);
            }
            else
            {
                Hint = null;
                Progress = new("waiting", liveBattle.CurrentSide != CombatSide.Player ? "敌方行动" :
                    CombatManager.Instance.AllPlayersReadyToEndTurn() ? "回合结算" : "已结束回合，等待队友");
            }
            return;
        }
        if (pending is { IsCompleted: false })
        {
            Progress = new("search", "模型规划本回合", timer?.Elapsed.TotalSeconds);
            return;
        }

        var frame = game.CaptureApiCombatFrame();
        if (frame == null)
        {
            if (coop) Hint = null;
            if (coop || pending == null && plan == null) Progress = new("waiting", "等待出牌或选牌阶段");
            return;
        }
        if (coop && frame.ChoiceKey == null && submittedActions.Count > 0) return;
        if (coop && WaitingForChoice(frame)) return;
        if (localPlan || localRemainder)
        {
            if (coop && localPlan && config.BattleMethod == CombatMethod.CombatSolver)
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
            if (!config.AdvisorMode && config.LocalMechanicalActions && frame.Options.Count == 1
                && frame.Options[0].Legal.Kind == "end_turn")
            {
                Dispatch(frame.Options[0]);
                return;
            }
            StartRequest(config, frame);
            return;
        }
        if (config.AdvisorMode)
        {
            if (coop)
            {
                var first = MatchStep(frame, plan.Steps[0]);
                if (first == null) TickLocal(frame, true, false);
                else
                {
                    Hint = first.Hint;
                    Progress = new("advice", "联机回合建议", CurrentAction: first.Legal.Label, Detail: plan.Reason);
                }
            }
            return;
        }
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
        pending = provider.DecideAsync(config, requestFrame, cancellation.Token);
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

    private void Advance(ApiCombatFrame frame)
    {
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
                    if (choiceOption != null) Dispatch(choiceOption, frame);
                    else Replan("战斗选牌的候选或数量已变化。");
                    return;
                }
            }

            var option = MatchStep(frame, step);
            if (option == null)
            {
                var forced = frame.ChoiceKey == null ? null : ForcedChoice(frame);
                if (forced != null) { Dispatch(forced, frame); return; }
                if (step.Optional || (step.DrawRule != null && drawUses > 0))
                {
                    cursor++;
                    drawUses = 0;
                    continue;
                }
                Replan(frame.ChoiceKey != null ? "当前出牌触发了计划以外的选牌。" :
                    "局面变化使当前战斗计划的下一步失效。");
                return;
            }
            if (frame.ChoiceKey == null) InstallChoices(step.Choices);
            if (step.DrawRule == null || ++drawUses >= step.DrawRule.Count)
            {
                cursor++;
                drawUses = 0;
            }
            Dispatch(option, frame);
            return;
        }
    }

    private void InstallChoices(IEnumerable<ApiCombatChoice> expected)
    {
        choices.Clear();
        foreach (var choice in expected) choices.Enqueue(choice);
    }

    private ApiCombatOption? MatchStep(ApiCombatFrame frame, ApiCombatStep step)
    {
        if (step.DrawRule is { } rule)
        {
            if (frame.ChoiceKey != null) return null;
            return frame.Options.Where(option => option.Legal.Kind == "play_card" && option.CardId != null
                && !startingHand.Contains(option.CardId) && option.Cost <= rule.MaxCost
                && string.Equals(option.CardType, rule.CardType, StringComparison.OrdinalIgnoreCase)
                && (rule.Target == "lowest_hp_enemy" ? option.IsEnemy
                    : rule.Target == "self" ? option.Hint?.Target != null && option.Hint.Target == GameAdapter.LocalCombatPlayer(frame.Battle)?.Creature
                    : option.TargetHealth == null))
                .OrderBy(option => rule.Target == "lowest_hp_enemy" ? option.TargetHealth : option.Cost)
                .ThenBy(option => option.Cost).FirstOrDefault();
        }
        foreach (var id in step.ActionIds)
            if (frame.Options.FirstOrDefault(option => option.Legal.Id == id) is { } match) return match;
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

    private static ApiCombatOption? MatchChoice(ApiCombatFrame frame, ApiCombatChoice choice)
    {
        if (choice.Count < frame.MinSelect || choice.Count > frame.MaxSelect) return null;
        if (choice.Count == 0 && frame.Selected == 0)
            return frame.Options.FirstOrDefault(option => option.Legal.Kind is "alternative" or "confirm");
        if (frame.Selected >= choice.Count)
            return frame.Options.FirstOrDefault(option => option.Legal.Kind == "confirm");
        var candidates = frame.Options.Where(option => option.Legal.Kind == "select_card" && !option.Selected).ToArray();
        foreach (var id in choice.CardIds)
            if (candidates.FirstOrDefault(option => option.CardId == id) is { } match) return match;
        return candidates.FirstOrDefault(option => choice.CardTypes.Contains(option.CardType, StringComparer.OrdinalIgnoreCase));
    }

    private static ApiCombatOption? ForcedChoice(ApiCombatFrame frame)
    {
        var choices = frame.Options.Where(x => x.Legal.Kind is "select_card" or "select_bundle" or "alternative" or "confirm")
            .Where(x => !x.Selected).ToArray();
        return choices.Length == 1 && (choices[0].Legal.Kind == "confirm" || frame.MinSelect > frame.Selected) ? choices[0] : null;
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

    private void TickSolver(ApiCombatFrame frame, bool advisor)
    {
        var action = partySolver.Poll(frame, localPlays, out var view);
        Hint = advisor ? action?.Hint : null;
        Progress = view;
        if (action == null) return;
        if (advisor)
        {
            Progress = view with { Mode = "advice", CurrentAction = action.Legal.Label };
            return;
        }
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
            Progress = new("advice", preferred == null ? "联机战斗建议" :
                ReferenceEquals(preferred, action) ? "SpireAdvisor 联机建议" : "联机支援建议", CurrentAction: action.Legal.Label);
            return;
        }
        Dispatch(action, frame);
    }

    private bool Dispatch(ApiCombatOption option, ApiCombatFrame? frame = null)
    {
        try
        {
            if (coop && (GameAdapter.LocalCombatPlayer(battle)?.NetId != ownerId || !CoopRun.CanAct(battle?.RunState))) return false;
            dispatching = true;
            if (coop && option.Legal.Kind is "play_card" or "use_potion" or "end_turn")
                awaitingEcho = CombatSubmission.From(option);
            if (coop && frame?.ChoiceKey is { } key)
                choiceSubmitted = (key, frame.ChoiceStamp(), option.Legal.Id, Environment.TickCount64);
            game.ExecuteApiCombatOption(option.Legal.Id);
            endSubmitted |= option.Legal.Kind == "end_turn";
            if (coop && option.Legal.Kind == "play_card") localPlays++;
            Progress = new("deployment", endSubmitted ? "回合结算" : "执行回合计划",
                CompletedActions: plan == null ? null : cursor, TotalActions: plan?.Steps.Count, CurrentAction: option.Legal.Label);
            Executed?.Invoke(option.Legal.Label);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            awaitingEcho = null;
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
        executor.AfterActionExecuted += ObserveResult;
    }

    private void DetachQueue()
    {
        if (actionQueue != null) actionQueue.ActionEnqueued -= ObserveQueue;
        if (executor != null) executor.AfterActionExecuted -= ObserveResult;
        actionQueue = null;
        executor = null;
    }

    private void ObserveQueue(GameAction action)
    {
        if (action.OwnerId != ownerId)
        {
            if (coop && action is PlayCardAction or UsePotionAction) partySolver.Invalidate();
            return;
        }
        if (action is not (PlayCardAction or UsePotionAction or EndPlayerTurnAction)) return;
        if (dispatching || awaitingEcho?.Matches(action) == true)
        {
            awaitingEcho = null;
            submittedActions.Add(action);
        }
        else if (activeMode != null) manualInput = true;
    }

    private void ObserveResult(GameAction action)
    {
        if (coop && action.OwnerId != ownerId && action is PlayCardAction or UsePotionAction)
            partySolver.Invalidate();
        if (!submittedActions.Remove(action)) return;
        if (action.Exception != null || coop && action is PlayCardAction { PlayerChoiceContext: null }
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
        endSubmitted = false;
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

    public void Dispose() => Reset();
}
