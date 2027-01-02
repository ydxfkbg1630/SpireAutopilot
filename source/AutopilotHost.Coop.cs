using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    private static bool InParty => CoopRun.IsMultiplayer(RunManager.Instance.DebugOnlyGetState());
    private bool CoopNavigation => config.LocalNavigation && CoSpiralWorker.Installed && InParty;
    private string LocalNavigator => InParty && CoopRun.Expanded ? "联机领航" : CoopNavigation ? "CoSpiral" : "SpireAdvisor";
    private (IRunState? Run, Player? Me, INetGameService? Service, object? Queue, bool Ready) partySession;
    private SolverProgressView partyProgress = new("waiting", "等待联机战斗");

    // Rejoining can recreate the run and its action queues with the same seed and character.
    // Release references and pending callbacks as soon as the connection or local seat changes.
    private void RefreshPartySession()
    {
        var manager = RunManager.Instance;
        var run = manager.DebugOnlyGetState();
        bool multiplayer = CoopRun.IsMultiplayer(run);
        if (!multiplayer && partySession.Run == null) return;
        var next = multiplayer
            ? (run, CoopRun.Local(run), manager.NetService, (object?)manager.ActionQueueSet, CoopRun.CanAct(run))
            : default;
        if (partySession == next) return;
        bool sameSeat = ReferenceEquals(partySession.Run, run) && ReferenceEquals(partySession.Me, CoopRun.Local(run)) &&
            ReferenceEquals(partySession.Service, manager.NetService) && ReferenceEquals(partySession.Queue, manager.ActionQueueSet);
        partySession = next;
        apiCombat.CoSpiral.ResetRooms();
        // SetUpSavedMultiplayer exposes State before awaiting IncrementNumReloads.
        // Only InitializeShared, after the save is committed, attaches the new
        // queue and net service. Ready changing to true triggers this method again.
        if (partySession is { Ready: true, Queue: not null, Service.Type: NetGameType.Host or NetGameType.Client } &&
            run!.Players.Count is >= 2 and <= CoopRun.EncoderSeats &&
            (config.EffectivePartyStrategy != CoopStrategy.Follow || config.LocalNavigation))
            apiCombat.PreloadCoSpiral();
        generation++;
        pending?.Cancel();
        ClearForcedChoice();
        shopHandoff = null;
        ClearOpening();
        if (!sameSeat)
        {
            navigationReadyAt = 0;
            ClearChat();
            lastChatDecision = null;
            chatGame.ResetPartySession();
        }
        ResetAdvice();
        CancelApprovedShop();
        CancelApprovedUpgrade();
        game.ResetPartySession();
        partyProgress = new("waiting", "等待本机角色同步");
        apiCombat.Reset();
#if !SPIRE_AUTOPILOT_WORKSHOP
        spireAdvisor.Reset();
        advisorSince = null;
        advisorStamp = null;
        advisorRetry = 0;
#endif
        solverBattle = combatAdviceKey = lastActionToken = retryToken = null;
        combatEntry = 0;
        retryCount = 0;
        lastAutoCombatStep = null;
        retained = null;
        retainedDecision = null;
        toyOrder = null;
        decisionContext.RequireSnapshot();
        nextPoll = nextCombatControl = clock;
        if (enabled && multiplayer && !manager.IsCleaningUp && !manager.HasRunEnded)
        {
            string role = manager.NetService?.Type == NetGameType.Host ? "房主" : "加入者";
            string label = partySession.Ready && partySession.Me is { } me ? $"联机 · {role} · {CoopRun.Seat(run!, me) + 1} 号位" : "等待本机角色同步";
            SetStatus(label);
            Record(label);
        }
    }

    private void TickPartyBattle(CombatState? battle)
    {
        if (battle == null || !CoopRun.CanAct(battle.RunState) || GameAdapter.LocalCombatPlayer(battle) is not { } me)
        {
            partyProgress = new("waiting", "等待本机角色同步");
            return;
        }
        // Each engine uses the synchronized local action queue and keeps its own plan.
        apiCombat.Tick(config, localPlan: config.EffectivePartyStrategy != CoopStrategy.Follow || config.BattleMethod != CombatMethod.ApiModel);
        partyProgress = apiCombat.Progress;
        if (config.AdvisorMode && partyProgress is { Mode: "advice", CurrentAction: { Length: > 0 } action })
        {
            var key = $"{solverBattle}:{me.PlayerCombatState?.TurnNumber}:{action}:{apiCombat.Hint?.Target?.CombatId}";
            if (combatAdviceKey == key) return;
            combatAdviceKey = key;
            if (config.EffectivePartyStrategy != CoopStrategy.Follow || config.BattleMethod != CombatMethod.ApiModel)
                combatEntry = AddEntry("联机顾问", "战斗", action, partyProgress.Detail ?? "", "建议");
        }
    }

#if !SPIRE_AUTOPILOT_WORKSHOP
    private double? advisorSince;
    private int? advisorStamp;
    private double advisorRetry;
    private ApiCombatOption? PreferAdvisorAction(ApiCombatFrame frame)
    {
        apiCombat.WaitForPreference = false;
        if (config.BattleMethod != CombatMethod.SpireAdvisor || frame.Battle.Players.Count > CoopRun.EncoderSeats) return null;
        int stamp = CoopTeam.Stamp(frame);
        if (advisorStamp != stamp)
        {
            // A peer's action can occupy the executor longer than a whole
            // inference timeout. Give the next valid position its own deadline.
            advisorStamp = stamp;
            advisorSince = null;
            advisorRetry = 0;
        }
        if (clock < advisorRetry) return null;
        try
        {
            var pick = spireAdvisor.UpdateParty(frame, stamp);
            if (pick != null)
            {
                advisorSince = null;
                if (spireAdvisor.PartyVerb == "SelectCard" && spireAdvisor.Hint?.Card is { } card)
                    return GameAdapter.AdvisorCombatCard(frame, card, spireAdvisor.PartySelection);
                if (spireAdvisor.Hint is { } hint)
                    return frame.Options.FirstOrDefault(option => !option.Selected && option.Hint == hint);
                string? kind = spireAdvisor.PartyVerb switch
                {
                    "EndTurn" => "end_turn",
                    "ConfirmSelection" => "confirm",
                    "Skip" or "Cancel" => "alternative",
                    _ => null
                };
                return frame.Options.FirstOrDefault(o => o.Legal.Kind == kind);
            }
            advisorSince ??= clock;
            if (clock - advisorSince < (frame.ChoiceKey == null ? 2.5 : 1.2) && spireAdvisor.Progress.Phase != "SpireAdvisor 推理服务返回错误")
            {
                apiCombat.WaitForPreference = true;
                return null;
            }
        }
        catch (Exception e)
        {
            Record("SpireAdvisor 联机评估：" + e.GetBaseException().GetType().Name);
        }
        advisorSince = null;
        if (frame.ChoiceKey == null) advisorRetry = clock + 5;
        return null;
    }
#endif
}
