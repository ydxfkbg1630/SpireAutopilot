using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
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

    private static IEnumerable<Step> Moves(CombatState state, Player player, int[] costs, (int, ulong)[]? bloodTargets)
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
            // Check each branch: an earlier copy can apply NoDraw this very turn.
            if (team && card.Id.Entry == "BATTLE_TRANCE" && player.Creature.HasPower<NoDrawPower>()) continue;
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
            {
                if (team && p.Id.Entry == "BLOOD_POTION" && bloodTargets != null &&
                    (target?.Player is not { } recipient || !bloodTargets.Contains((i, recipient.NetId)))) continue;
                if (!(target == null && p.IsValidTarget(player.Creature)) && p.IsValidTarget(target) && (index > -3 || p.TargetType != TargetType.AnyPlayer || p.CanThrowAtAlly()))
                    yield return new(-1,i,index,cost);
            }
        }
    }


    // The two frontiers separate the number of cards played from the number of
    // enemy turns survived. A fast principal line supplies an incumbent, then
    // wider beams compete against its terminal HP and potion cost.
    private sealed record Trail(Trail? Parent, string Before, HexMove Move, int Turn, int Length);
    private sealed record Branch(object[] Board, Trail? Path, int Cost, bool Used, bool Forced, double Score,
        string Key, int Turn, bool Gambit);
    private sealed record Finish(Trail Path, double Value, int Turn, int Hp, bool Safe,
        bool CleanWin = false, int Damage = 0);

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
        bool clearFirst, bool stopAtHpTarget, int remainingLoss, Task<int>? advisorHpFloor, (int, ulong)[]? bloodTargets)
    {
        var watch = Stopwatch.StartNew();
        var original = (CombatState)root[0];
        var starting = Bind(root, id);
        int startHp = starting.Creature.CurrentHp;
        int startTurn = starting.PlayerCombatState!.TurnNumber;
        bool party = original.Players.Count > 1;
        int firstEntry = remainingLoss > 0 ? CombatManager.Instance.History.Entries.Count() : 0;
        int acceptedFloor = 0;
        bool exposed = starting.Creature.HasPower<TheGambitPower>();
        var initial = new Branch(root, null, 0, false, false, 0, HexPosition.Key(original), startTurn, false);
        int evaluated = 0, rejected = 0;
        bool endingKills = false, forcedAvailable = false, done = false;
        Exception? firstError = null;
        Finish? win = null, settled = null, rescue = null, partial = null, defeat = null;
        const int soloWindowMs = 7800, maxSoloMs = 22500;
        int budget = party ? 1450 : soloWindowMs;
        int deadline = budget;
        bool Expired() => rejected >= 48 || (evaluated + rejected >= 1 && watch.ElapsedMilliseconds >= deadline);
        static void Better(ref Finish? slot, Finish option)
        {
            if (slot == null || option.Safe && !slot.Safe ||
                option.Safe == slot.Safe && option.Value > slot.Value) slot = option;
        }

        // End-of-turn snapshots belong to this search only. If the best partial
        // path runs out, widen *there*, preserving the actual cards, RNG, potion
        // costs and rune counters that led to it. Only the Trail escapes the arena.
        Branch? checkpoint = null;
        Finish? lastStand = null;
        bool searchedLastTurn = false;
        var phaseRoot = initial;
        int[] widths = [1, 4, 10];
        // Keep the short co-op budget. Only extend an unresolved solo line,
        // with a strictly later turn and a shared deadline across all windows.
        for (int pass = 0; !done && rejected < 48; pass++)
        {
            int index = pass % widths.Length;
            if (index == 0 && pass > 0)
            {
                if (party || win != null || checkpoint == null || checkpoint.Turn <= phaseRoot.Turn ||
                    watch.ElapsedMilliseconds >= maxSoloMs) break;
                phaseRoot = checkpoint;
                checkpoint = null;
                lastStand = null;
                searchedLastTurn = false;
                budget = Math.Min(maxSoloMs, (int)watch.ElapsedMilliseconds + soloWindowMs);
            }
            int width = widths[index];
            deadline = party ? budget : width switch
            {
                1 => budget - soloWindowMs / 2,
                4 => budget - soloWindowMs / 5,
                _ => budget
            };
            if (watch.ElapsedMilliseconds >= deadline) continue;
            List<Branch> round = [phaseRoot];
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
                        var options = Moves(state, player, costs, bloodTargets).ToList();
                        int baseCount = options.Count;
                        int alternateLimit = party ? 0 : width == 1 ? (ReferenceEquals(parent, phaseRoot) ? 4 : 0) : width * 2;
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
                            // roots and the best checkpoint for subsequent passes.
                            var board = i == options.Count - 1 && alternateLimit == 0 &&
                                !ReferenceEquals(parent.Board, phaseRoot.Board) && !ReferenceEquals(parent.Board, checkpoint?.Board)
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
                                bool clean = !party && compliant && !used && hp > 0
                                    && me.Creature.MaxHp >= starting.Creature.MaxHp
                                    && !sim.Enemies.Any(e => e.IsAlive)
                                    && !SpentDeathSave(starting, me);
                                int damage = clean && remainingLoss > 0
                                    ? Math.Max(startHp - hp, CombatManager.Instance.History.Entries.Skip(firstEntry)
                                        .OfType<DamageReceivedEntry>().Where(e => ReferenceEquals(e.Receiver, me.Creature))
                                        .Sum(e => Math.Max(0, e.Result.UnblockedDamage)))
                                    : 0;
                                Better(ref win, new(path, utility, turn, hp, compliant, clean, damage));
                                if (compliant && (clearFirst || stopAtHpTarget && hp + restored >= Math.Min(starting.Creature.MaxHp, startHp + heal) && cost == 0 &&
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
                                // Keep a real EndTurn, never a self-kill or a speculative
                                // Gambit. It is usable only if the widest pass on this
                                // turn finishes with no surviving continuation.
                                if (!party && end && turn == phaseRoot.Turn && !parent.Gambit && hp <= 0)
                                {
                                    double value = ReferenceEquals(parent, phaseRoot) ? double.MinValue : parent.Score;
                                    Better(ref lastStand, new(path, value, turn, hp, compliant));
                                }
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
                                if (party) Better(ref settled, outcome);
                                else if (after > phaseRoot.Turn)
                                {
                                    // A new window extends its validated prefix. Never let an
                                    // earlier, higher-HP prefix displace all later progress.
                                    if (checkpoint == null && (settled == null || !settled.Safe || compliant))
                                        settled = outcome;
                                    else Better(ref settled, outcome);
                                    if (ReferenceEquals(settled, outcome))
                                        checkpoint = new(board, path, cost, used, forced, score,
                                            HexPosition.Key(sim), after, false);
                                }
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
            if (index == widths.Length - 1 && !party && !Expired() && rejected == 0 &&
                checkpoint == null && win == null && rescue == null && lastStand != null)
                searchedLastTurn = true;
            // Like the ordinary portfolio, finish the pass before testing its
            // incumbent. The floor is absolute HP before post-combat healing.
            if (!done && stopAtHpTarget && win is { CleanWin: true })
            {
                if (remainingLoss > 0 && win.Damage <= remainingLoss) break;
                if (startTurn == 1 && advisorHpFloor is { IsCompletedSuccessfully: true }
                    && advisorHpFloor.Result > 0 && advisorHpFloor.Result < startHp && win.Hp >= advisorHpFloor.Result)
                {
                    acceptedFloor = advisorHpFloor.Result;
                    break;
                }
            }
        }
        var result = win ?? (searchedLastTurn ? lastStand : null) ?? settled ?? rescue ?? partial ?? defeat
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
            result.Turn - startTurn + 1, result.Hp, acceptedFloor, searchedLastTurn];
    }

    private static bool SpentDeathSave(Player before, Player after)
        => before.Relics.Count(r => r is LizardTail { WasUsed: false } && !r.IsMelted)
                > after.Relics.Count(r => r is LizardTail { WasUsed: false } && !r.IsMelted)
            || before.PotionSlots.Count(p => p?.Id.Entry == "FAIRY_IN_A_BOTTLE")
                > after.PotionSlots.Count(p => p?.Id.Entry == "FAIRY_IN_A_BOTTLE");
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
