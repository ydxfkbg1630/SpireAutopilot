using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

/// <summary>Reads a solver route only when its captured root matches the current playable state.</summary>
internal sealed class CombatAdvisor : IDisposable
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly FieldInfo combatSession;
    private readonly FieldInfo searchSession;
    private readonly MethodInfo request;
    private readonly MethodInfo cancel;
    private readonly MethodInfo capture;
    private readonly MethodInfo renderAction;
    private readonly object manualReason;
    private readonly ActionExecutor executor;
    private readonly Action<string> reportPlayerAction;
    private readonly ConditionalWeakTable<GameAction, string> actionLabels = new();
    private readonly PropertyInfo latestStamp;
    private readonly PropertyInfo latestResult;
    private readonly PropertyInfo activeSearchStamp;
    private bool stateDirty = true;
    private bool issued;
    private int turn = -1;
    private object? liveStamp;
    private object? shownResult;
    private SolverProgressView? recommendation;
    public long Revision { get; private set; }
    public SolverProgressView Progress { get; private set; } = new("waiting", "等待出牌阶段");
    internal static bool AutomaticDeploymentAllowed { get; set; }
    internal static bool AdvisoryDeploymentAllowed { get; set; }
    internal static bool ModelOpeningEnabled { get; set; }
    internal static Action<Action> SubmitModelOpening { get; private set; } = submit => submit();
    internal static bool IsOpening(CombatState? state) =>
        state is { CurrentSide: CombatSide.Player }
        && GameAdapter.LocalCombatPlayer(state) is { Creature.IsAlive: true, PlayerCombatState:
            { TurnNumber: <= 1, Phase: PlayerTurnPhase.Start or PlayerTurnPhase.AutoPrePlay } };
    internal bool UsesPotion { get; private set; }

    internal static void InstallGuards(Harmony patcher, Type controller)
    {
        SubmitModelOpening = controller.Assembly.GetType("CombatSolver.CombatReplayRecording")
            ?.GetMethod("SubmitPilotOpening", Static, [typeof(Action)])?.CreateDelegate<Action<Action>>()
            ?? (submit => submit());
        // The solver can request deployment from turn start, an adopted route, or its own
        // preference. Guard native dispatch too, so a queued completion cannot play after F9.
        var guard = new HarmonyMethod(typeof(CombatAdvisor), nameof(AllowAutomatic));
        var setup = controller.Assembly.GetType("CombatSolver.PlayerTurnSetupCoordinator", true)!;
        foreach (string method in new[] { "StartDeployment", "StartFullAutoDeployment", "RequestDeploy" })
            patcher.Patch(controller.GetMethod(method, Static)!, prefix: guard);
        patcher.Patch(setup.GetMethod("TryInterceptSetup", Static)!,
            prefix: new HarmonyMethod(typeof(CombatAdvisor), nameof(AllowSetup)));
        foreach (string method in new[] { "TryContinuePlannedChoice", "StartReplayDriver" })
            patcher.Patch(setup.GetMethod(method, Static)!, prefix: guard);
        patcher.Patch(controller.GetMethod("SetFullAuto", Static)!,
            prefix: new HarmonyMethod(typeof(CombatAdvisor), nameof(AllowFullAutoChange)));
    }

    private static bool AllowAutomatic() => (AutomaticDeploymentAllowed || AdvisoryDeploymentAllowed)
        && !CoopRun.IsMultiplayer(RunManager.Instance.DebugOnlyGetState());
    // Returning false leaves the original game in charge of displaying the opening prompt.
    // Later turns still replay the solver's planned choices, including on-draw triggers.
    private static bool AllowSetup(CombatManager __0) =>
        AllowAutomatic() && !(ModelOpeningEnabled && IsOpening(__0.DebugOnlyGetState()));
    private static bool AllowFullAutoChange(bool __2) => !__2 || AutomaticDeploymentAllowed && AllowAutomatic();

    internal CombatAdvisor(Type controller, Action<string> reportPlayerAction)
    {
        this.reportPlayerAction = reportPlayerAction;
        var assembly = controller.Assembly;
        combatSession = controller.GetField("_combat", Static)!;
        searchSession = controller.GetField("_search", Static)!;
        latestStamp = combatSession.FieldType.GetProperty("LatestStamp")!;
        latestResult = combatSession.FieldType.GetProperty("LatestResult")!;
        activeSearchStamp = searchSession.FieldType.GetProperty("Stamp")!;
        request = controller.GetMethod("RequestSearch", Static)!;
        cancel = controller.GetMethod("CancelSearch", Static)!;
        capture = assembly.GetType("CombatSolver.LiveCombatStamp", true)!.GetMethod("Capture", Static)!;
        renderAction = assembly.GetType("CombatSolver.SolverOverlaySnapshot", true)!.GetMethod("CaptureAction", Static)!;
        manualReason = Enum.Parse(request.GetParameters()[2].ParameterType, "Manual");
        executor = RunManager.Instance.ActionExecutor;
        executor.BeforeActionExecuted += RememberActionLabel;
        executor.AfterActionExecuted += OnAction;
        CombatManager.Instance.PlayerEndedTurn += OnTurnEndedByPlayer;
        CombatManager.Instance.StateTracker.CombatStateChanged += OnCombatChanged;
    }

    // Snapshot localized titles and targets before a potion vanishes or an attack kills its target.
    // The executor can re-enter this hook after a nested card choice.
    private void RememberActionLabel(GameAction action)
    {
        if (actionLabels.TryGetValue(action, out _) ||
            GameAdapter.LocalCombatPlayer(CombatManager.Instance.DebugOnlyGetState())?.NetId != action.OwnerId) return;
        static string Target(Creature? creature) => creature == null ? "" : " → " + creature.Name;
        if (action is PlayCardAction card && card.NetCombatCard.ToCardModelOrNull() is { } model)
            actionLabels.Add(action, "打出「" + model.Title + "」" + Target(card.Target));
        if (action is UsePotionAction { WasEnqueuedInCombat: true } use &&
            use.Player.GetPotionAtSlotIndex((int)use.PotionIndex) is { } potion)
            actionLabels.Add(action, "使用药水「" + potion.Title.GetFormattedText() + "」" +
                Target(use.Player.Creature.CombatState?.GetCreature(use.TargetId)));
    }

    private void OnAction(GameAction action)
    {
        stateDirty = true;
        if (!actionLabels.TryGetValue(action, out var label)) return;
        actionLabels.Remove(action);
        // Both native action types assign their choice context only after target and cost validation.
        if (action.Exception == null &&
            action is (PlayCardAction { PlayerChoiceContext: not null } or UsePotionAction { PlayerChoiceContext: not null }))
            reportPlayerAction(label);
    }

    private void OnTurnEndedByPlayer(Player player, bool _)
    {
        if (GameAdapter.LocalCombatPlayer(CombatManager.Instance.DebugOnlyGetState()) == player
            && executor.CurrentlyRunningAction is EndPlayerTurnAction end && end.OwnerId == player.NetId)
            reportPlayerAction("结束回合");
    }
    private void OnCombatChanged(CombatState _) => stateDirty = true;

    internal void Update(NGame host, CombatState state)
    {
        var player = GameAdapter.LocalCombatPlayer(state)?.PlayerCombatState;
        if (player == null || state.CurrentSide != CombatSide.Player || player.Phase != PlayerTurnPhase.Play)
        {
            stateDirty = true;
            Progress = new("waiting", "等待玩家出牌阶段");
            return;
        }
        if (executor.CurrentlyRunningAction != null || CombatManager.Instance.PlayerActionsDisabled
            || !executor.FinishedExecutingActions().IsCompleted)
        {
            // A card with a pending choice can keep the native action alive until the
            // player selects a card. Keep its choice instructions available in the interim.
            Progress = recommendation ?? new("waiting", "等待当前动作结算");
            return;
        }
        if (stateDirty || turn != player.TurnNumber)
        {
            object next;
            try { next = capture.Invoke(null, [state])!; }
            catch (TargetInvocationException ex)
            {
                stateDirty = false;
                turn = player.TurnNumber;
                liveStamp = shownResult = null;
                recommendation = null;
                Progress = new("waiting", "求解器读取当前局面时遇到问题", Detail: ex.InnerException?.Message);
                return;
            }
            if (!Equals(liveStamp, next))
            {
                liveStamp = next;
                issued = false;
                shownResult = null;
                recommendation = null;
            }
            turn = player.TurnNumber;
            stateDirty = false;
        }
        if (liveStamp == null) return;
        object session = combatSession.GetValue(null)!;
        var result = latestResult.GetValue(session);
        if (result != null && Equals(liveStamp, latestStamp.GetValue(session)))
        {
            if (!ReferenceEquals(result, shownResult))
            {
                shownResult = result;
                Revision++;
                recommendation = DescribeTurn(result, state);
            }
            Progress = recommendation!;
            return;
        }
        if (searchSession.GetValue(null) is { } search)
        {
            if (Equals(activeSearchStamp.GetValue(search), liveStamp))
            {
                issued = true;
                Progress = SolverProgressCapture.ReadNativeSearch();
                return;
            }
            cancel.Invoke(null, null);
        }
        if (issued)
        {
            Progress = new("waiting", "等待玩家行动", Detail: "求解器本次尚无可用路线。");
            return;
        }
        issued = true;
        request.Invoke(null, [host, state, manualReason, false]);
        Progress = new("search", "计算出牌建议");
    }

    internal CombatHint? Hint { get; private set; }

    private SolverProgressView DescribeTurn(object result, CombatState state)
    {
        var best = Property(result, "BestNode")!;
        var actions = (IEnumerable)Property(best, "Actions")!;
        var steps = actions.Cast<object>().Where(a => (int)Property(a, "Turn")! == turn &&
            (Property(a, "IsExecutable") is true || Property(a, "Kind")?.ToString() == "EndTurn")).ToArray();
        UsesPotion = steps.Any(a => Property(a, "Kind")?.ToString() == "UsePotion");
        Hint = null;
        if (steps.Length == 0) return new("waiting", "等待玩家行动");
        var first = steps[0];
        var target = Property(first, "TargetCombatId") is uint id ? state.GetCreature(id) : null;
        if (Property(first, "Kind")?.ToString() == "UsePotion")
            Hint = new(target, PotionSlot: (int?)Property(first, "PotionSlot"));
        else if (Property(first, "CardId") is string cardId)
        {
            var hand = GameAdapter.LocalCombatPlayer(state)?.PlayerCombatState?.Hand.Cards;
            var card = hand?.Where(c => c.Id.Entry == cardId).ElementAtOrDefault((int)Property(first,"CardOccurrence")!);
            Hint = new(target, card);
        }
        var labels = steps.Select(DescribeAction).ToArray();
        return new("advice", "战斗建议", CurrentAction: string.Join(" → ", labels));
    }

    private string DescribeAction(object action)
    {
        string kind = Property(action, "Kind")!.ToString()!;
        if (kind == "EndTurn") return "结束回合";
        // Use the solver's native localization (card upgrades, occurrence names, potion
        // names and per-action nested card choices) without opening its overlay.
        var display = renderAction.Invoke(null, [action, Array.Empty<string>(), false])!;
        string title = (string)Property(display, "Title")!;
        string? target = (string?)Property(display, "TargetName");
        string? choice = (string?)Property(display, "ChoiceText");
        string verb = kind == "UsePotion" ? "使用药水" : "打出";
        return verb + "「" + title + "」" + (string.IsNullOrWhiteSpace(target) ? "" : " → " + target)
            + (string.IsNullOrWhiteSpace(choice) ? "" : "（" + choice + "）");
    }

    private static object? Property(object value, string name) => value.GetType().GetProperty(name)!.GetValue(value);

    internal bool CanDeployCurrent(CombatState state) => shownResult != null &&
        !stateDirty && state.CurrentSide == CombatSide.Player && !CoopRun.IsMultiplayer(state.RunState) &&
        GameAdapter.LocalCombatPlayer(state)?.PlayerCombatState?.Phase == PlayerTurnPhase.Play &&
        !CombatManager.Instance.PlayerActionsDisabled && !RunManager.Instance.IsPaused &&
        RunManager.Instance.ActionQueueSet.IsEmpty && executor.CurrentlyRunningAction == null && executor.FinishedExecutingActions().IsCompleted &&
        combatSession.GetValue(null) is { } session && ReferenceEquals(shownResult, latestResult.GetValue(session)) &&
        Equals(liveStamp, capture.Invoke(null, [state]));

    public void Dispose()
    {
        executor.BeforeActionExecuted -= RememberActionLabel;
        executor.AfterActionExecuted -= OnAction;
        CombatManager.Instance.PlayerEndedTurn -= OnTurnEndedByPlayer;
        CombatManager.Instance.StateTracker.CombatStateChanged -= OnCombatChanged;
    }
}
