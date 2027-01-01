using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    internal string PartyCardId(CardModel card) => ApiCombatId(card);
    internal string PartyPotionId(PotionModel potion) => ApiCombatId(potion);
}

public partial class AutopilotHost
{
    internal void PartyCombatUsage(ProviderUsage? usage) => RecordUsage(usage, false);
}

internal sealed partial class PartyBotCombat
{
    private readonly CoopSolver solver = new();
    private readonly GameAdapter game = new();
    private ProviderClient? provider;
    private AutopilotConfig? observed;
    private readonly HashSet<string> startingHand = new(StringComparer.Ordinal);
    private ApiCombatPlan? plan;
    private int requests, cursor, drawUses;
    private bool fallback, usingSolver;
    // A teammate's play invalidates every pending turn plan. Admit only one
    // paid bot plan at a time and give its remaining steps a chance to execute.
    // This code runs on the game thread, never while holding a network lock.
    private bool reservingPlan;
    private bool ReservePlan()
    {
        if (reservingPlan) return true;
        if (Active.Values.Any(other => other != this && other.reservingPlan && other.Current()))
            return false;
        return reservingPlan = true;
    }
    private string engine = "";
    private AutopilotHost? Host => NGame.Instance?.GetNodeOrNull<AutopilotHost>("SpireAutopilotHost");
    private AutopilotConfig Config => Host?.PartySettings ?? settings;

#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
    private CoSpiralSession? spiral;
#endif

    private async Task RunOwned()
    {
        try { await Play(); }
        finally
        {
            solver.Reset();
            provider?.Dispose();
#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
            spiral?.Dispose();
#endif
        }
    }

    private void ResetPlan()
    {
        solver.Reset();
        reservingPlan = false;
        plan = null;
        cursor = drawUses = 0;
        usingSolver = false;
#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
        spiral?.ClearPosition();
#endif
    }

    private void Committed(ApiCombatOption pick)
    {
        PartyBot.Remember(bot, pick.Legal.Label);
        if (usingSolver) solver.Submitted(pick);
        else solver.Reset();
#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
        spiral?.ClearPosition();
#endif
        GD.Print($"[SpireAutopilot] PARTY_PLAY seat={CoopRun.Seat(battle.RunState, bot) + 1} engine={engine} turn={turn} move={pick.Legal.Id}");
    }

    private async Task<ApiCombatOption?> Choose(ApiCombatFrame frame, int plays, AutopilotConfig config, int stamp)
    {
        if (!ReferenceEquals(config, observed))
        {
            observed = config;
            ResetPlan();
            fallback = false;
            provider?.ResetSession();
        }
        usingSolver = false;
        bool follow = true;
#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
        follow = config.EffectivePartyStrategy == CoopStrategy.Follow;
#endif
        bool hex = CoopHexRoute.Active(battle);
        try
        {
#if !SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID && !SPIRE_AUTOPILOT_MACOS
            if (!hex && !follow && battle.Players.Count <= 4 && !fallback &&
                (spiral ??= Host?.CompanionCombatSession()) is { } policy &&
                policy.Poll(frame, config, out var action, out _))
            {
                engine = "CoSpiral";
                return action;
            }
#endif
            if (follow && !fallback && config.BattleMethod == CombatMethod.ApiModel && config.HasModelAccess)
            {
                if (!ReservePlan()) return null;
                engine = "API";
                if (await AskApi(config, frame) is { } api) return api;
                reservingPlan = false;
                fallback = true;
            }
#if !SPIRE_AUTOPILOT_WORKSHOP
            if (follow && !fallback && config.BattleMethod == CombatMethod.SpireAdvisor && battle.Players.Count <= 4)
            {
                engine = "SpireAdvisor";
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var preferred = await SpireAdvisorBridge.CompanionAction(frame, deadline.Token);
                if (!Current() || !Idle() || stamp != CoopTeam.Stamp(frame)) return null;
                if (preferred != null) return CoopTeam.Select(frame, preferred, true) ?? preferred;
                fallback = true;
            }
#endif
        }
        catch (Exception e)
        {
            reservingPlan = false;
            fallback = true;
            GD.PrintErr($"[SpireAutopilot] PARTY_MODEL fallback seat={CoopRun.Seat(battle.RunState, bot) + 1} engine={engine} error={e.GetBaseException().GetType().Name}");
        }
        if (!Current() || !Idle() || stamp != CoopTeam.Stamp(frame)) return null;
        engine = hex ? "CombatSolver.Hex" : "CombatSolver";
        if (PartyCombatProjection.Poll(solver, frame, plays, out var move))
        {
            usingSolver = true;
            return move;
        }
        engine = "CoopTurnSearch";
        var planned = await LocalTeamSearch(frame, plays);
        if (!Current() || !Idle() || stamp != CoopTeam.Stamp(frame)) return null;
        return CoopTeam.Select(frame, planned, false) ?? frame.Options.First(x => x.Legal.Kind == "end_turn");
    }

    // One remaining-turn plan per seat. Reuse card identities after a draw.
    // Permit one correction for a changed hand or an invalid response, like
    // ApiCombatSession. A provider failure immediately finishes the turn locally.
    private async Task<ApiCombatOption?> AskApi(AutopilotConfig config, ApiCombatFrame frame)
    {
        provider ??= new ProviderClient();
        while (true)
        {
            if (plan == null)
            {
                if (requests >= 2) return null;
                var request = game.BuildApiCombatRequest(frame, requests == 0 ? null : "按当前手牌和队伍状态重新规划本回合。");
                requests++;
                startingHand.Clear();
                startingHand.UnionWith(game.ApiCombatHandIds(frame));
                cursor = drawUses = 0;
                using var cancellation = new CancellationTokenSource();
                var pending = provider.DecideAsync(config, DecisionContext.CombatTurn(request), cancellation.Token);
                while (!pending.IsCompleted)
                {
                    await Task.WhenAny(pending, Task.Delay(100));
                    if (!Current() || !ReferenceEquals(Config, config))
                    {
                        cancellation.Cancel();
                        _ = pending.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                        return null;
                    }
                }
                try
                {
                    var decision = await pending;
                    Host?.PartyCombatUsage(decision.Usage);
                    plan = ApiCombatPlan.Read(decision);
                }
                catch (ModelProtocolException)
                {
                    provider.DiscardLastDecision();
                    if (requests < 2 && Current() && Idle()) { frame = CoopPotionSupport.Filter(Snapshot()); continue; }
                    return null;
                }
            }
            while (cursor < plan.Steps.Count)
            {
                var step = plan.Steps[cursor];
                var pick = ApiCombatSession.MatchPlanStep(frame, step, startingHand, null, true);
                if (pick != null)
                {
                    if (step.DrawRule == null || ++drawUses >= step.DrawRule.Count) { cursor++; drawUses = 0; }
                    return pick;
                }
                if (!step.Optional && drawUses == 0) break;
                cursor++;
                drawUses = 0;
            }
            plan = null;
        }
    }

    private static async Task<ApiCombatOption?> LocalTeamSearch(ApiCombatFrame frame, int plays)
    {
        if (CoopTactics.Capture(frame) is { Board: { } board })
        {
            var plan = await Task.Run(() => CoopTurnSearch.Search(board, CancellationToken.None));
            if (plan.First is { } id && frame.Options.FirstOrDefault(o => o.Legal.Id == id) is { } selected)
                return selected;
            if (plan.HazardEnd != null) return null;
        }
        return CoopCombatPolicy.Pick(frame, plays);
    }
}
