using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal sealed partial class PartyBotCombat(CombatState battle, Player bot, int turn, AutopilotConfig settings)
{
    // Ready bots keep observing card/energy gifts until the team finishes.
    // Neither a second seat nor a new run may inherit that task.
    private static readonly Dictionary<ulong, PartyBotCombat> Active = new();
    private Task action = Task.CompletedTask;
    private static long Now => System.Environment.TickCount64;

    internal static Task Run(CombatState battle, Player bot, AutopilotConfig settings)
    {
        int turn = bot.PlayerCombatState!.TurnNumber;
        if (Active.TryGetValue(bot.NetId, out var old) && old.Matches(battle, bot, turn))
            return old.action;
        var combat = new PartyBotCombat(battle, bot, turn, settings);
        Active[bot.NetId] = combat;
        return combat.action = combat.RunOwned();
    }

    private bool Matches(CombatState state, Player seat, int index) =>
        battle == state && bot == seat && turn == index;

    private bool Current(bool includeReady = false)
    {
        var cm = CombatManager.Instance;
        var rm = RunManager.Instance;
        return Active.GetValueOrDefault(bot.NetId) == this && cm.IsInProgress && ReferenceEquals(cm.DebugOnlyGetState(), battle)
            && battle.CurrentSide == CombatSide.Player && battle.Players.Contains(bot)
            && bot.PlayerCombatState?.TurnNumber == turn && (includeReady || !cm.IsPlayerReadyToEndTurn(bot))
            && !cm.EndingPlayerTurnPhaseOne && !cm.EndingPlayerTurnPhaseTwo
            && rm.NetService is { Type: NetGameType.Host, IsConnected: true } && !rm.IsChangingRooms
            && !rm.ActionQueueSet.WasReset && CoopRun.CanAct(battle.RunState)
            && PartyBot.IsBot(bot.NetId) && CoopRun.Local(battle.RunState) != bot;
    }

    private bool Idle()
    {
        var run = RunManager.Instance;
        var current = run.ActionExecutor.CurrentlyRunningAction;
        return !run.IsPaused && !CombatManager.Instance.IsPaused &&
            bot.PlayerCombatState?.Phase == PlayerTurnPhase.Play &&
            run.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase &&
            !run.ActionQueueSet.ActionQueueIsPaused(bot.NetId) &&
            run.ActionExecutor.FinishedExecutingActions().IsCompleted &&
            (current == null || current.OwnerId != bot.NetId && current.State == GameActionState.GatheringPlayerChoice);
    }

    private async Task Play(bool resumed = false)
    {
        int plays = 0, rejected = 0;
        try
        {
            var orders = PartyOrders.For(bot);
            orders.Enter(battle);
            int revision = orders.Revision;
            var pace = new CoopCombatPacing();
            pace.Reset(afterGift: resumed);
            if (resumed) ResetPlan();
            while (Current() && bot.Creature.IsAlive && !CombatManager.Instance.IsOverOrEnding &&
                rejected < 3 && plays < 64)
            {
                if (!Idle())
                {
                    // A player can hold a choice open indefinitely. Only the
                    // native turn transition should retire this bot's task.
                    await Task.Delay(40);
                    continue;
                }
                if (revision != orders.Revision) { ResetPlan(); revision = orders.Revision; }
                if (orders.Waiting) { await Task.Delay(60); continue; }
                var frame = orders.Filter(CoopPotionSupport.Filter(Snapshot()));
                if (frame.Options.Count == 1) break;
                var stamp = CoopTeam.Stamp(frame);
                var cm = CombatManager.Instance;
                bool peers = battle.Players.Any(p => p != bot && p.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(p));
                bool urgent = battle.Players.Any(p => p.Creature.IsAlive &&
                    (CoopTeam.Incoming(frame, p.Creature) >= (long)p.Creature.CurrentHp + p.Creature.Block ||
                        CoopTactics.Sandpit(frame, p.Creature) is { Amount: 1 }));
                if (pace.Observe(Now, stamp))
                {
                    pace.PeerActed(settled: true);
                    pace.Observe(Now, stamp);
                    ResetPlan();
                }
                var config = Config;
                long wait = Math.Max(pace.BeforeSearch(Now, config, peers, urgent), pace.BeforePlay(Now));
                if (wait > 0)
                {
                    await Task.Delay((int)Math.Min(wait, 80));
                    continue;
                }

                var pick = orders.Prefer(frame);
                if (pick != null) { ResetPlan(); engine = "TeamOrder"; }
                else pick = await Choose(frame, plays, config, stamp);
                if (revision != orders.Revision) { ResetPlan(); continue; }
                if (!Current() || !Idle() || CombatManager.Instance.IsOverOrEnding || !bot.Creature.IsAlive ||
                    !ReferenceEquals(Config, config)) { ResetPlan(); continue; }
                var fresh = orders.Filter(CoopPotionSupport.Filter(Snapshot()));
                if (stamp != CoopTeam.Stamp(fresh))
                {
                    ResetPlan();
                    continue;
                }
                if (pick == null)
                {
                    await Task.Delay(14);
                    continue;
                }
                // The solver commits by object identity. Revalidate against the
                // new list without substituting a different instance or target.
                if (!fresh.Options.Any(o => o.Legal.Id == pick.Legal.Id && o.Hint == pick.Hint))
                {
                    ResetPlan();
                    rejected++;
                    continue;
                }
                if (pick.Legal.Kind == "end_turn") break;
                if (pick.Hint is not { } hint) { ResetPlan(); rejected++; continue; }
                GameAction? move = null;
                if (hint.Card is { } card && card.Owner == bot &&
                    bot.PlayerCombatState!.Hand.Cards.Contains(card) && card.CanPlayTargeting(hint.Target))
                    move = new PlayCardAction(card, hint.Target);
                else if (hint.PotionSlot is int slot && (uint)slot < (uint)bot.PotionSlots.Count &&
                    bot.PotionSlots[slot] is { } potion && potion.Owner == bot && !potion.IsQueued &&
                    bot.CanUseOrRemovePotions && !RunManager.Instance.IsPotionUseLocked &&
                    !potion.HasBeenRemovedFromState && potion.PassesCustomUsabilityCheck && potion.IsValidTarget(hint.Target))
                    move = new UsePotionAction(potion, hint.Target, true);
                if (move == null || move.OwnerId != bot.NetId) { ResetPlan(); rejected++; continue; }
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(move);
                pace.OwnAction(Now);
                try
                {
                    while (!move.CompletionTask.IsCompleted && Current())
                        await Task.WhenAny(move.CompletionTask, Task.Delay(250));
                    if (!Current()) return;
                    await move.CompletionTask;
                    if (move.Exception != null || move is PlayCardAction { PlayerChoiceContext: null }
                        or UsePotionAction { PlayerChoiceContext: null }) { ResetPlan(); rejected++; continue; }
                }
                catch (OperationCanceledException) { ResetPlan(); rejected++; continue; }
                orders.Committed(pick);
                Committed(pick);
                plays++;
                rejected = 0;
            }
        }
        catch (Exception e) { GD.PrintErr($"[SpireAutopilot] PARTY_BOT turn={turn} error={e.GetBaseException().GetType().Name}"); }
        finally
        {
            reservingPlan = false;
            try
            {
                if (Current() && !CombatManager.Instance.IsOverOrEnding)
                {
                    var before = GameAdapter.AutoEndResources.Capture(bot.PlayerCombatState!);
                    var end = new EndPlayerTurnAction(bot, turn);
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(end);
                    GD.Print($"[SpireAutopilot] PARTY_BOT {bot.Character.Id.Entry} turn={turn} plays={plays} seat={bot.NetId}");
                    await end.CompletionTask.WaitAsync(TimeSpan.FromSeconds(10));
                    if (end.Exception == null && await ReopenForGift(before))
                        await Play(resumed: true);
                }
            }
            // Victory cancels queued end-turn actions for the other seats.
            catch (OperationCanceledException) when (CombatManager.Instance.IsOverOrEnding || !Current(includeReady: true)) { }
            catch (Exception e) { GD.PrintErr($"[SpireAutopilot] PARTY_BOT end={e.GetBaseException().GetType().Name}"); }
            if (Active.GetValueOrDefault(bot.NetId) == this) Active.Remove(bot.NetId);
        }
    }

    // A teammate can give an ended seat cards, stars or energy. Wait for a
    // genuine gain and an available play. Host hand UI belongs to the human.
    private async Task<bool> ReopenForGift(GameAdapter.AutoEndResources before)
    {
        var cm = CombatManager.Instance;
        while (Current(includeReady: true) && cm.IsPlayerReadyToEndTurn(bot) &&
            !cm.AllPlayersReadyToEndTurn() && !cm.IsOverOrEnding && bot.Creature.IsAlive)
        {
            var pcs = bot.PlayerCombatState!;
            if (Idle() && cm.CanUnEndTurn(bot))
            {
                bool gained = pcs.Energy > before.Energy || pcs.Stars > before.Stars;
                if (pcs.Hand.Cards.Any(card => gained || !before.Hand.Contains(card, ReferenceEqualityComparer.Instance))
                    && Snapshot().Options.Any(o => o.Hint?.Card is { } card &&
                        (gained || !before.Hand.Contains(card, ReferenceEqualityComparer.Instance))))
                {
                    var undo = new UndoEndPlayerTurnAction(bot, turn);
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(undo);
                    await undo.CompletionTask.WaitAsync(TimeSpan.FromSeconds(10));
                    return undo.Exception == null && Current();
                }
            }
            await Task.Delay(60);
        }
        return false;
    }

    private ApiCombatFrame Snapshot()
    {
        static string TargetId(Creature? target) => target?.CombatId?.ToString() ?? "none";
        string TargetLabel(Creature? target) => target == null ? "" : target == bot.Creature ? " → 自己" :
            target.Player is { } other ? $" → {CoopRun.Seat(battle.RunState, other) + 1} 号队友" : " → " + target.Name;
        var pcs = bot.PlayerCombatState!;
        var options = new List<ApiCombatOption>();
        var targets = new Creature?[] { null }.Concat(battle.Creatures.Where(c =>
            c.IsAlive && c.CombatId != null && (c.IsPlayer || c.IsEnemy && c.IsHittable))).ToArray();
        for (int i = 0; i < pcs.Hand.Cards.Count; i++)
        {
            var card = pcs.Hand.Cards[i];
            if (card.Owner != bot) continue;
            int cost = card.EnergyCost.GetAmountToSpend();
            foreach (var target in targets)
            {
                if (target == bot.Creature && card.TargetType == TargetType.AnyAlly ||
                    !card.CanPlayTargeting(target)) continue;
                string cardId = game.PartyCardId(card);
                string id = $"play:{cardId}:{TargetId(target)}";
                options.Add(new(new(id, card.Title + TargetLabel(target), "play_card"), cardId, card.Type.ToString(), cost,
                    target?.IsEnemy == true, target?.CurrentHp + target?.Block) { Hint = new(target, card) });
            }
        }
        if (bot.CanUseOrRemovePotions && !RunManager.Instance.IsPotionUseLocked)
        {
            for (int slot = 0; slot < bot.PotionSlots.Count; slot++)
            {
                if (bot.PotionSlots[slot] is not { } potion || potion.Owner != bot || potion.IsQueued ||
                    potion.HasBeenRemovedFromState || !potion.PassesCustomUsabilityCheck ||
                    potion.Usage is not (PotionUsage.CombatOnly or PotionUsage.AnyTime)) continue;
                foreach (var target in targets)
                {
                    if (!potion.IsValidTarget(target) || target is { IsPlayer: true } && target != bot.Creature &&
                        potion.TargetType == TargetType.AnyPlayer && !potion.CanThrowAtAlly()) continue;
                    string potionId = game.PartyPotionId(potion);
                    string targetId = TargetId(target);
                    options.Add(new(new($"potion:{potionId}:{targetId}", potion.Id.Entry + TargetLabel(target),
                        "use_potion", new { potionId, targetId }))
                    {
                        Hint = new(target, PotionSlot: slot)
                    });
                }
            }
        }
        options.Add(new(new("end_turn", "结束回合", "end_turn")));
        return new ApiCombatFrame(battle, turn, null, null, 0, 0, 0, options) { Companion = bot };
    }
}
