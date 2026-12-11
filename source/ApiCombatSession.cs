using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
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
    private AutomationProposal? proposal;
    private int requests;
    private int cursor;
    private int drawUses;
    private bool approved;
    private bool blocked;
    private bool endSubmitted;
    private bool dispatching;
    private bool manualInput;
    private string? divergence;
    private string? choiceKey;
    private ApiCombatChoice? currentChoice;
    private readonly Queue<ApiCombatChoice> choices = new();
    private readonly HashSet<string> startingHand = new(StringComparer.Ordinal);
    private readonly HashSet<GameAction> submittedActions = new(ReferenceEqualityComparer.Instance);

    public SolverProgressView Progress { get; private set; } = new("waiting", "等待出牌阶段");
    public bool HasProposal => plan != null && !approved && !blocked;
    public event Action<ProviderUsage?>? Usage;
    public event Action<DecisionFrame, string, string, string?>? Planned;
    public event Action<string>? Executed;

    public void Tick(AutopilotConfig config, Func<AutomationProposal, ApprovalState>? approve = null)
    {
        if (string.IsNullOrWhiteSpace(config.Model))
        {
            Progress = new("waiting", "在 F8 配置战斗模型");
            return;
        }

        var liveBattle = CombatManager.Instance.DebugOnlyGetState();
        if (!game.InCombat || liveBattle?.Players.Count != 1)
        {
            Reset();
            return;
        }
        int liveTurn = liveBattle.Players[0].PlayerCombatState?.TurnNumber ?? -1;
        if (!ReferenceEquals(battle, liveBattle) || turn != liveTurn)
        {
            if (!ReferenceEquals(battle, liveBattle)) provider.ResetSession();
            ResetTurn();
            battle = liveBattle;
            turn = liveTurn;
        }

        AttachQueue();
        if (manualInput)
        {
            manualInput = false;
            if (approve != null)
            {
                AbandonPlan();
                divergence = "玩家已改变本回合局面。";
            }
            else Replan("玩家已改变本回合局面。");
        }
        if (blocked || endSubmitted) return;
        if (pending is { IsCompleted: false })
        {
            Progress = new("search", "模型规划本回合", timer?.Elapsed.TotalSeconds);
            return;
        }

        var frame = game.CaptureApiCombatFrame();
        if (frame == null)
        {
            if (pending == null && plan == null) Progress = new("waiting", "等待出牌或选牌阶段");
            return;
        }

        if (pending != null)
        {
            ReadPlan(frame);
            if (plan == null) return;
        }
        if (plan == null)
        {
            if (approve == null && config.LocalMechanicalActions && frame.Options.Count == 1
                && frame.Options[0].Legal.Kind == "end_turn")
            {
                Dispatch(frame.Options[0]);
                return;
            }
            StartRequest(config, frame);
            return;
        }
        if (!approved)
        {
            var approval = approve?.Invoke(proposal!) ?? ApprovalState.Allowed;
            if (approval == ApprovalState.Pending) return;
            if (approval == ApprovalState.Denied)
            {
                AbandonPlan();
                Hold("由你操作本回合");
                return;
            }
            if (game.BuildApiCombatRequest(frame, divergence).Token != requestFrame!.Token)
            {
                Replan("战斗局面已更新，请按当前快照继续。");
                return;
            }
            approved = true;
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
            plan = ApiCombatPlan.Read(decision);
            var first = plan.Steps[0];
            if (!first.Optional && first.ActionIds.Length > 0 && !first.ActionIds.Any(id => frame.Options.Any(o => o.Legal.Id == id)))
                throw new ModelProtocolException("首个战斗动作需要来自当前可用动作。");
            var firstAction = frame.Options.FirstOrDefault(o => first.ActionIds.Contains(o.Legal.Id, StringComparer.Ordinal));
            int cardSteps = plan.Steps.Count(step => step.DrawRule != null || step.ActionIds.Any(id => id.StartsWith("play:", StringComparison.Ordinal)));
            int potionSteps = plan.Steps.Count(step => step.ActionIds.Any(id => id.StartsWith("potion:", StringComparison.Ordinal)));
            string title = "本回合安排 " + cardSteps + " 步出牌" + (potionSteps > 0 ? "、使用药水" : "") +
                (firstAction != null ? " · " + firstAction.Legal.Label : "");
            proposal = new AutomationProposal(potionSteps > 0 ? "combat:api:potion" : "combat:api:cards",
                "api-combat:" + requestFrame!.Token, title, plan.Reason, requestFrame.State);
            Progress = new("advice", "本回合计划就绪", TotalActions: plan.Steps.Count, CurrentAction: title, Detail: plan.Reason);
            Planned?.Invoke(requestFrame, title, plan.Reason, plan.Summary);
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
            Hold(ex.Message);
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
                    if (choiceOption != null) Dispatch(choiceOption);
                    else Replan("战斗选牌的候选或数量已变化。");
                    return;
                }
            }

            var option = MatchStep(frame, step);
            if (option == null)
            {
                var forced = frame.ChoiceKey == null ? null : ForcedChoice(frame);
                if (forced != null) { Dispatch(forced); return; }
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
            Dispatch(option);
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
                    : rule.Target == "self" ? option.TargetHealth != null && !option.IsEnemy
                    : option.TargetHealth == null))
                .OrderBy(option => rule.Target == "lowest_hp_enemy" ? option.TargetHealth : option.Cost)
                .ThenBy(option => option.Cost).FirstOrDefault();
        }
        foreach (var id in step.ActionIds)
            if (frame.Options.FirstOrDefault(option => option.Legal.Id == id) is { } match) return match;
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

    private void Dispatch(ApiCombatOption option)
    {
        try
        {
            dispatching = true;
            game.ExecuteApiCombatOption(option.Legal.Id);
            endSubmitted = option.Legal.Kind == "end_turn";
            Progress = new("deployment", endSubmitted ? "回合结算" : "执行回合计划",
                CompletedActions: plan == null ? null : cursor, TotalActions: plan?.Steps.Count, CurrentAction: option.Legal.Label);
            Executed?.Invoke(option.Legal.Label);
        }
        catch (InvalidOperationException ex)
        {
            Replan(ex.Message);
        }
        finally { dispatching = false; }
    }

    private void AttachQueue()
    {
        var nativeQueue = RunManager.Instance.ActionQueueSet;
        if (ReferenceEquals(actionQueue, nativeQueue)) return;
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
        if (action is not (PlayCardAction or UsePotionAction or EndPlayerTurnAction)) return;
        if (dispatching) submittedActions.Add(action);
        else manualInput = true;
    }

    private void ObserveResult(GameAction action)
    {
        if (!submittedActions.Remove(action)) return;
        if (action.Exception != null) { endSubmitted = false; manualInput = true; }
    }

    private void Replan(string reason)
    {
        AbandonPlan();
        divergence = reason;
        if (requests >= RequestsPerTurn) Hold(reason);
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
        requestFrame = null;
        plan = null;
        proposal = null;
        approved = false;
        choiceKey = null;
        currentChoice = null;
        choices.Clear();
        cursor = 0;
        drawUses = 0;
    }

    private void ResetTurn()
    {
        AbandonPlan();
        requests = 0;
        blocked = endSubmitted = manualInput = false;
        divergence = null;
        submittedActions.Clear();
        Progress = new("waiting", "等待出牌阶段");
    }

    public void Reset()
    {
        if (battle == null) return;
        ResetTurn();
        DetachQueue();
        battle = null;
        turn = -1;
        provider.ResetSession();
    }

    public void Dispose() => Reset();
}
