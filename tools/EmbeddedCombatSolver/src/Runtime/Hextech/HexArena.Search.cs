using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;

namespace CombatSolver;

internal static partial class HexArena
{
    private readonly record struct Step(int Hand, int Potion, int Target, int Cost = 0,
        HexChoiceSearch.Pick[]? Prefix = null);
    private static Func<int, string, int>? resolvePotion;
    private static Func<Creature, IReadOnlyList<AttackIntent>, int> attackDamage = null!;

    private static IEnumerable<Step> Moves(CombatState state, Player player, int[] costs)
    {
        var cards = player.PlayerCombatState!.Hand.Cards;
        var targets = new List<(Creature? Creature, int Slot)> { (null, -1), (player.Creature, -2) };
        for (var j = 0; j < state.Enemies.Count; j++)
            if (state.Enemies[j].IsHittable) targets.Add((state.Enemies[j],j));
        bool team = state.RunState.Players.Count > 1;
        if (team)
            foreach (var ally in state.PlayerCreatures)
                if (ally != player.Creature && ally is { IsAlive: true, CombatId: { } id, Player.PlayerCombatState: not null })
                    targets.Add((ally, HexNativeActions.AllyIndex(id)));
        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            // The native wrapper normalizes both legal self targets to null.
            if (card.TargetType == TargetType.Self && card.CanPlayTargeting(null))
            {
                yield return new(i,-1,-1);
                continue;
            }
            foreach (var (target, index) in targets)
                if ((!team || card.TargetType != TargetType.AnyAlly || index <= -3) && card.CanPlayTargeting(target))
                    yield return new(i,-1,index);
        }
        yield return new(-1,-1,-1);
        if (!player.CanUseOrRemovePotions || MegaCrit.Sts2.Core.Runs.RunManager.Instance.IsPotionUseLocked) yield break;
        for (int i = 0; i < player.PotionSlots.Count; i++)
        {
            var p = player.PotionSlots[i];
            if (p == null || p.IsQueued || p.HasBeenRemovedFromState || !p.PassesCustomUsabilityCheck ||
                p.Usage is not (PotionUsage.CombatOnly or PotionUsage.AnyTime)) continue;
            int cost = resolvePotion?.Invoke(i,p.Id.Entry) ?? (i < costs.Length ? costs[i] : int.MaxValue);
            if (cost == int.MaxValue) continue;
            foreach (var (target,index) in targets)
                if (!(target == null && p.IsValidTarget(player.Creature)) && p.IsValidTarget(target) && (index > -3 || p.TargetType != TargetType.AnyPlayer || p.CanThrowAtAlly()))
                    yield return new(-1,i,index,cost);
        }
    }


    // The two frontiers separate the number of cards played from the number of
    // enemy turns survived. A fast principal line supplies an incumbent, then
    // wider beams compete against its terminal HP and potion cost.
    private sealed record Trail(Trail? Parent, string Before, HexMove Move, int Turn, int Length);
    private sealed record Branch(object[] Board, Trail? Path, int Cost, bool Used, bool Forced, double Score,
        string Key, int Turn, bool Gambit);
    private sealed record Finish(Trail Path, double Value, int Turn, int Hp, bool Safe);

    private static void Retain(List<Branch> beam, Branch candidate, int width)
    {
        if (beam.Count == width && beam[^1].Score >= candidate.Score) return;
        for (int i = 0; i < beam.Count; ++i)
            if (beam[i].Key == candidate.Key && beam[i].Used == candidate.Used && beam[i].Forced == candidate.Forced)
            {
                if (beam[i].Score >= candidate.Score) return;
                beam.RemoveAt(i);
                break;
            }
        int ordinal = beam.Count;
        while (ordinal > 0 && beam[ordinal - 1].Score < candidate.Score) ordinal--;
        beam.Insert(ordinal, candidate);
        if (beam.Count > width) beam.RemoveAt(width);
    }

    private static object[] Search(object[] root, ulong id, CancellationToken token, int[] costs, bool requirePotion,
        bool clearFirst)
    {
        var watch = Stopwatch.StartNew();
        var original = (CombatState)root[0];
        var starting = Bind(root, id);
        int startHp = starting.Creature.CurrentHp;
        int startTurn = starting.PlayerCombatState!.TurnNumber;
        bool party = original.Players.Count > 1;
        bool exposed = starting.Creature.HasPower<TheGambitPower>();
        var initial = new Branch(root, null, 0, false, false, 0, HexPosition.Key(original), startTurn, false);
        int evaluated = 0, rejected = 0;
        bool endingKills = false, forcedAvailable = false, done = false;
        Exception? firstError = null;
        Finish? win = null, settled = null, rescue = null, partial = null, defeat = null;
        int budget = party ? 1450 : 7800;
        int deadline = budget;
        bool Expired() => rejected >= 48 || (evaluated + rejected >= 1 && watch.ElapsedMilliseconds >= deadline);
        static void Better(ref Finish? slot, Finish option)
        {
            if (slot == null || option.Safe && !slot.Safe ||
                option.Safe == slot.Safe && option.Value > slot.Value) slot = option;
        }

        foreach (int width in new[] { 1, 4, 10 })
        {
            // Leave room to try alternative openings when a narrow line stalls.
            deadline = width switch
            {
                // In co-op the opening pass already runs under a short live-state
                // budget. Widen only when that pass reaches a terminal board early.
                1 when !party => budget / 2,
                4 when !party => budget * 4 / 5,
                _ => budget
            };
            if (done || rejected >= 48 || watch.ElapsedMilliseconds >= budget) break;
            List<Branch> round = [initial];
            while (round.Count > 0 && !done && !Expired())
            {
                var later = new List<Branch>();
                var open = round;
                var expanded = new HashSet<(string, bool, bool, int)>();
                while (open.Count > 0 && !done)
                {
                    var next = new List<Branch>();
                    foreach (var parent in open)
                    {
                        token.ThrowIfCancellationRequested();
                        if (parent.Path != null && Expired()) break;
                        if (!expanded.Add((parent.Key, parent.Used, parent.Forced, parent.Cost))) continue;
                        var state = (CombatState)parent.Board[0];
                        var player = Bind(parent.Board, id);
                        var options = Moves(state, player, costs).ToList();
                        int baseCount = options.Count;
                        int alternateLimit = party ? 0 : width == 1 ? (parent.Path == null ? 4 : 0) : width * 2;
                        if (parent.Path == null)
                            forcedAvailable = options.Any(s => s.Cost < 0);
                        int turn = parent.Turn;
                        var previousEnemies = state.Enemies.Select(e => e.CombatId).ToArray();
                        for (int i = 0; i < options.Count; i++)
                        {
                            var step = options[i];
                            token.ThrowIfCancellationRequested();
                            if (parent.Path != null && Expired()) break;
                            if (rejected >= 48 || watch.ElapsedMilliseconds >= budget + 2000) break;
                            bool end = step.Hand < 0 && step.Potion < 0;
                            // Branch boards have a single owner. The last successor
                            // can take over its parent's isolated board. Retain the
                            // original root for widening and the party baseline.
                            var board = i == options.Count - 1 && parent.Path != null && alternateLimit == 0
                                ? parent.Board : fork!.CopyRoot(parent.Board);
                            var sim = (CombatState)board[0];
                            var me = Bind(board, id);
                            var choices = new List<int[]>();
                            var decision = new HexChoiceSearch(step.Prefix, Math.Max(0, alternateLimit - (options.Count - baseCount)));
                            try
                            {
                                HexNativeActions.ApplyForSearch(sim, me, step.Hand, step.Potion, step.Target, choices, token, decision);
                                if (!decision.Complete) continue;
                                foreach (var prefix in decision.Alternatives)
                                    options.Add(step with { Prefix = prefix });
                                board[2] = CombatManager.Instance.PlayersTakingExtraTurn.ToArray();
                            }
                            catch (Exception error) when (error is not OperationCanceledException)
                            {
                                rejected++;
                                firstError ??= error;
                                ReportBranchFailure(error);
                                continue;
                            }
                            evaluated++;
                            int hp = me.Creature.CurrentHp;
                            bool lost = hp <= 0 || CombatManager.Instance.IsAboutToLose;
                            // Revives and delayed spawns can keep an empty board in combat.
                            bool won = !lost && CombatManager.Instance.IsEnding;
                            int after = me.PlayerCombatState?.TurnNumber ?? turn;
                            int cost = parent.Cost + Math.Max(0, step.Cost);
                            bool used = parent.Used || step.Potion >= 0;
                            bool forced = parent.Forced || step.Cost < 0;
                            int length = (parent.Path?.Length ?? 0) + 1;
                            var move = new HexMove(step.Hand,step.Potion,step.Target,choices.ToArray(),0,hp,
                                previousEnemies.Select(cid => sim.Enemies.FirstOrDefault(s => s.CombatId == cid)?.CurrentHp ?? 0).ToArray(), ChoiceKeys: decision.Keys);
                            var path = new Trail(parent.Path, parent.Key, move, turn, length);
                            double utility = (hp - startHp - cost) * 5.0 - (after - startTurn) * 0.25 - length * 0.025;
                            bool compliant = (!requirePotion || used) && (!forcedAvailable || forced);
                            if (!compliant) utility -= 500;
                            if (won)
                            {
                                // The private arena stops before combat rewards. Use the same
                                // unconditional relic recovery as the vanilla route ranker.
                                int heal = me.Relics.Where(r => !r.IsMelted && r is BurningBlood or BlackBlood)
                                    .Sum(r => r.DynamicVars.Heal.IntValue);
                                int restored = new PostCombatRelicHealProfile(heal, 0, 0)
                                    .MonotoneHealFor(hp, me.Creature.MaxHp);
                                utility += restored * 5.0;
                                if (party)
                                    utility += sim.Players.Where(p => p != me).Sum(p => p.Creature.CurrentHp - p.Creature.MaxHp) * 4.5;
                                Better(ref win, new(path, utility, turn, hp, compliant));
                                if (compliant && (clearFirst || hp + restored >= Math.Min(starting.Creature.MaxHp, startHp + heal) && cost == 0 &&
                                    (!party || sim.Players.All(p => p.Creature.CurrentHp >= original.Players.First(q => q.NetId == p.NetId).Creature.CurrentHp))))
                                {
                                    done = true;
                                    break;
                                }
                                continue;
                            }
                            if (lost)
                            {
                                if (parent.Path == null && end) endingKills = true;
                                if (!parent.Gambit)
                                    Better(ref defeat, new(path, (turn - startTurn) * 1000 + length, turn, hp, false));
                                continue;
                            }
                            if (me.PlayerCombatState == null || (end && after <= turn)) continue;
                            bool gambit = !exposed && me.Creature.HasPower<TheGambitPower>();
                            bool crossed = after > turn;
                            double score = utility + Assess(sim,me);
                            var outcome = new Finish(path, score, after, hp, compliant);
                            if (gambit)
                            {
                                if (!party && crossed && after == startTurn + 1 && endingKills)
                                    Better(ref rescue, outcome);
                                // A temporary shield earns no executable plan. Only a
                                // confirmed kill or removal of the debuff qualifies.
                                if (party && crossed) continue;
                            }
                            else if (crossed)
                            {
                                // Compare surviving lines on board quality and progress.
                                // An extra idle round by itself is never an improvement.
                                Better(ref settled, outcome);
                            }
                            else if (after == startTurn) Better(ref partial, outcome);
                            var dest = crossed ? later : next;
                            if (dest.Count == width && dest[^1].Score >= score) continue;
                            string key = HexPosition.Key(sim);
                            if (!crossed && expanded.Contains((key, used, forced, cost))) continue;
                            Retain(dest, new(board, path, cost, used, forced, score, key, after, gambit), width);
                        }
                        if (done) break;
                    }
                    if (Expired()) break;
                    open = next;
                }
                round = later;
            }
        }
        var result = win ?? settled ?? rescue ?? partial ?? defeat
            ?? throw new InvalidOperationException("海克斯模拟没有可执行的分支", firstError);
        var route = new object[result.Path.Length][];
        for (var t = result.Path; t != null; t = t.Parent)
        {
            var m = t.Move;
            route[t.Length - 1] = [m.HandIndex, m.PotionSlot, m.TargetIndex, m.Choices,
                m.PredictedHp, m.PredictedEnemyHp, t.Before, t.Turn, m.ChoiceKeys!];
        }
        var head = route[0];
        return [head[0], head[1], head[2], head[3], evaluated, head[4], head[5], route, win != null,
            result.Turn - startTurn + 1, result.Hp];
    }
    private static readonly HashSet<string> reported = [];
    private static void ReportBranchFailure(Exception ex)
    {
        var cause = ex.GetBaseException();
        var method = cause.TargetSite;
        if (reported.Count < 20 && reported.Add($"{cause.GetType().Name}:{method?.DeclaringType}.{method?.Name}:{cause.Message}"))
            Godot.GD.Print("[HexArena] rejected branch ",ex.ToString());
    }

    private static double Assess(CombatState state, Player me)
    {
        double score = 0;
        int incoming = 0;

        foreach (var enemy in state.Enemies)
        {
            if (!enemy.IsAlive) continue;
            score -= enemy.CurrentHp + Math.Min(enemy.Block,12)*0.4 + 7;
            var attacks = enemy.Monster?.NextMove?.Intents.OfType<AttackIntent>().ToArray();
            if (attacks is { Length: > 0 }) incoming += attackDamage(enemy, attacks);
            foreach (var power in enemy.Powers)
                score += power.Id.Entry switch
                {
                    "HEXTECH_BURN_POWER" or "POISON_POWER" => Math.Min(enemy.CurrentHp,power.Amount*1.45),
                    "WEAK_POWER" or "VULNERABLE_POWER" => Math.Min(2,power.Amount)*2,
                    "STRENGTH_POWER" => -power.Amount*1.5, _ => 0
                };
        }
        foreach (var power in me.Creature.Powers)
            score += power.Id.Entry switch
            {
                "STRENGTH_POWER" or "DEXTERITY_POWER" or "FOCUS_POWER" => power.Amount*3.5,
                "INTANGIBLE_POWER" => power.Amount*9,
                "HEXTECH_BURN_POWER" or "POISON_POWER" => -power.Amount*2, _ => 0
            };
        int uncovered = Math.Max(0, incoming-me.Creature.Block);
        score -= uncovered*3.8;
        if (uncovered > 0 && me.Creature.HasPower<TheGambitPower>()) score -= 1000;
        foreach (var ally in state.Players)
        {
            if (ally == me || ally.PlayerCombatState is not { } support) continue;
            var body = ally.Creature;
            int exposed = Math.Max(0, incoming-body.Block);
            score += (body.CurrentHp - body.MaxHp) * 4.5 - exposed * 3.2;
            if (body.CurrentHp <= exposed) score -= 90;
            score += support.Energy * 2.4 + support.Hand.Cards.Count * 0.4 + support.Stars * 0.8;
        }
        if (me.PlayerCombatState is { } pcs) score += pcs.Energy*1.25 + pcs.Hand.Cards.Count*0.2 + pcs.Stars*0.8;
        return score;
    }
}
