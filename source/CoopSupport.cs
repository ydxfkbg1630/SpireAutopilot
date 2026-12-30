using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireAutopilot;

// The single-seat simulator assigns ally resources to the caster. Reserve these cards
// for the live team instead. Never issue a play to a player outside the legal action list.
internal static class CoopSupport
{
    internal static bool IsSupport(ApiCombatOption action) =>
        action.Legal.Kind == "play_card" && action.Hint?.Card?.TargetType == TargetType.AnyAlly;

    // Single-seat rules either use the wrong beneficiary, have no effect op, or
    // simulate a different effect (e.g. Hibernate grants block instead of frost).
    // Other cards keep their native effects and get additional party evaluation.
    internal static bool ReserveForTeam(CardModel card) =>
        card.TargetType == TargetType.AnyAlly || card.Id.Entry is
            "BLADE_SYMPHONY" or "ENERGY_SURGE" or "ONE_FOR_ALL" or "RALLY" or
            "FLANKING" or "GANG_UP" or "OUTRAGE" or "TAG_TEAM" or "THE_BALL" or
            "ENSEMBLE" or "HIBERNATE" or "TANK";

    internal static ApiCombatOption? Pick(ApiCombatFrame frame, bool finishing) =>
        Pick(frame, null, finishing, advisor: false);

    internal static ApiCombatOption? Select(ApiCombatFrame frame, ApiCombatOption? planned, bool finishing, bool advisor) =>
        SelectWithPriority(frame, planned, finishing, advisor, out _);

    internal static ApiCombatOption? SelectWithPriority(ApiCombatFrame frame, ApiCombatOption? planned,
        bool finishing, bool advisor, out bool rescue)
    {
        var pick = Rank(frame, planned, finishing, advisor, out rescue);
        if (pick != null || frame.ChoiceKey != null || !NeedsBenefit(planned)) return pick;

        // The proposed support lost its beneficiary, or would endanger the caster.
        // Never feed the rejected action back to the fallback policy.
        var safe = frame with { Options = frame.Options.Where(o => !TeamPlay(o)).ToArray() };
        var replacement = CoopCombatPolicy.Pick(safe, 0);
        if (replacement?.Legal.Kind != "end_turn") return replacement;
        return Rank(frame, null, true, false, out rescue) ?? replacement;
    }

    private static bool TeamPlay(ApiCombatOption? action) =>
        action is { Legal.Kind: "play_card", Hint.Card: { } card } &&
        (card.TargetType == TargetType.AnyAlly || card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly);

    private static bool NeedsBenefit(ApiCombatOption? option) =>
        TeamPlay(option) && option!.Hint!.Card!.Id.Entry is
            "INTERCEPT" or "DEMONIC_SHIELD" or "TANK" or "BELIEVE_IN_YOU" or "CONSTELLATION" or
            "CONCOCT" or "COORDINATE" or "FADE" or "TUTOR" or "LARGESSE" or "MIMIC" or "LIFT" or
            "IGNITION" or "IMITATION_LEARNING" or "ENERGY_SURGE" or "HUDDLE_UP" or "SELF_DEPRECATE" or
            "FLANKING" or "UNDERWORLD" or "ENSEMBLE" or "RALLY";

    // Evaluate the exact recipient, before the network sorts or scores its rows.
    internal static bool CanRecommend(ApiCombatFrame frame, ApiCombatOption option) =>
        !NeedsBenefit(option) || Rank(frame with { Options = [option] }, option, false, true, out _) != null;

    // A null result leaves the current engine in charge. Restrict retargeting to the same
    // card instance, so an Advisor play never changes into a costlier duplicate by accident.
    internal static ApiCombatOption? Pick(ApiCombatFrame frame, ApiCombatOption? planned, bool finishing, bool advisor) =>
        Rank(frame, planned, finishing, advisor, out _);

    private static ApiCombatOption? Rank(ApiCombatFrame frame, ApiCombatOption? planned,
        bool finishing, bool advisor, out bool rescue)
    {
        rescue = false;
        if (frame.ChoiceKey != null || !frame.Options.Any(TeamPlay) ||
            GameAdapter.LocalCombatPlayer(frame.Battle) is not { PlayerCombatState: not null } me) return null;

        if (ClosesCombat(frame, planned))
        {
            // A confirmed finish removes every pending attack before the enemy turn.
            rescue = true;
            return planned;
        }
        int hits = frame.Battle.Enemies.Where(e => e.IsAlive)
            .Sum(e => e.Monster?.NextMove?.Intents.OfType<AttackIntent>().Sum(i => Math.Max(1, i.Repeats)) ?? 0);
        var self = new Seat(frame, me, hits);
        var allies = frame.Battle.Players.Where(p => p != me && p.Creature.IsAlive && p.PlayerCombatState != null)
            .Select(p => new Seat(frame, p, hits)).ToArray();
        var plannedCard = planned?.Hint?.Card;
        bool teamPlan = TeamPlay(planned);
        bool urgent = self.Lethal || allies.Any(s => s.Lethal);
        var endStep = frame.Options.Any(o => o.Hint?.Card?.Id.Entry is "LIFT" or "RALLY" or "MIMIC" or "DEMONIC_SHIELD")
            ? CoopEndTurn.EmergencyDefense(frame, me) : null;
        int reserve = Math.Max(0, planned?.Cost ?? 0);
        double best = 0;
        int bestSaved = 0;
        ApiCombatOption? pick = null;
        foreach (var option in frame.Options)
        {
            if (!TeamPlay(option) || option.Hint is not { Card: { } card } hint || card.Owner != me) continue;
            bool same = teamPlan && card == plannedCard;
            int cost = Math.Max(0, option.Cost ?? 0);
            Benefit value;
            if (endStep != null && card.Id.Entry is "LIFT" or "RALLY" or "MIMIC" or "DEMONIC_SHIELD" &&
                endStep.ByFirst.TryGetValue(option.Legal.Id, out var after))
            {
                // The hand resolves before Osty can absorb an attack. Use the
                // same end step when validating a recommendation for an ally.
                int saved = endStep.Start.Deaths - after.Deaths;
                int prevented = endStep.Start.Loss - after.Loss;
                if (saved < 0 || saved == 0 && prevented <= 0) continue;
                value = new Benefit(Math.Max(1, prevented) * (saved > 0 ? 2 : 1.3), saved);
            }
            else if (IsSupport(option))
            {
                var target = Array.Find(allies, s => s.Body == hint.Target);
                if (target == null) continue;
                value = ForAlly(frame, card, self, target);
            }
            else if (card.TargetType == TargetType.AnyEnemy)
            {
                if (hint.Target is not { IsEnemy: true, IsAlive: true, IsHittable: true } enemy) continue;
                value = AgainstEnemy(frame, card, enemy, self, allies);
            }
            else value = ForParty(card, self, allies);

            double score = value.Score;
            bool savesLife = value.Saved > 0;
            if (value.Saved < bestSaved || !savesLife && score <= 0) continue;
            if (!same && !savesLife && !finishing)
            {
                // Keep the planned action affordable. Paid support must have a concrete
                // payoff now. Setup is also considered when the engine is ready to end.
                if (advisor || cost + reserve > self.State.Energy ||
                    cost > 0 && (urgent || score < 8 + 5 * cost) ||
                    card.GetStarCostWithModifiers() + Math.Max(0, plannedCard?.GetStarCostWithModifiers() ?? 0) > self.State.Stars) continue;
            }
            if (urgent && !savesLife && !same && !finishing && card.Type != CardType.Attack && score < 8) continue;
            score /= 1 + cost * .24;
            if (same) score += advisor ? 12 : 5;
            if (option == planned) score += 0.5;
            if (value.Saved == bestSaved && score <= best) continue;
            bestSaved = value.Saved;
            rescue = savesLife;
            best = score;
            pick = option;
        }
        return pick;
    }

    private readonly record struct Benefit(double Score, int Saved = 0)
    {
        public static implicit operator Benefit(double score) => new(score);
        public static Benefit operator +(Benefit a, Benefit b) => new(a.Score + b.Score, a.Saved + b.Saved);
        public static Benefit operator -(Benefit a, double cost) => new(a.Score - cost, a.Saved);
    }

    private static Benefit Total(IEnumerable<Seat> seats, Func<Seat, Benefit> value) =>
        seats.Aggregate(default(Benefit), (sum, seat) => sum + value(seat));

    private static bool ClosesCombat(ApiCombatFrame frame, ApiCombatOption? planned)
    {
        if (planned is not { Legal.Kind: "play_card", Hint.Card: { Type: CardType.Attack } card } ||
            card.TargetType is not (TargetType.AnyEnemy or TargetType.AllEnemies)) return false;
        bool hasTarget = false;
        foreach (var enemy in frame.Battle.Enemies.Where(e => e.IsAlive))
        {
            if (!enemy.IsHittable || CoopEndTurn.NextPhase(enemy) ||
                card.TargetType == TargetType.AnyEnemy && enemy != planned.Hint.Target) return false;
            int damage = CoopTeam.Damage(frame, card, enemy);
            if (damage < enemy.CurrentHp + enemy.Block) return false;
            hasTarget = true;
        }
        return hasTarget;
    }

    // Price prevention in HP saved, with a separate priority for crossing a lethal
    // threshold. A partial shield still helps if another player can close the gap.
    private sealed class Seat
    {
        internal readonly PlayerCombatState State;
        internal readonly Creature Body;
        internal readonly int Incoming, Defense, Gap, Hp, Need, Attacks, FreeAttacks, Blocks, Powers, HitCount, AttackValue;
        internal readonly bool Active;
        internal bool Lethal => Gap >= Hp;
        internal int Room => Active ? Math.Max(0, CardPile.MaxCardsInHand - State.Hand.Cards.Count) : 0;
        internal int Draws => State.DrawPile.Cards.Count + State.DiscardPile.Cards.Count;
        internal int Draw(int amount, bool leavesHand = false) => !Active || Body.HasPower<NoDrawPower>() ? 0 :
            Math.Min(amount, Math.Min(Draws, Room + (leavesHand ? 1 : 0)));
        internal int Energy(int amount) => Body.HasPower<NoEnergyGainPower>() ? 0 : Math.Min(amount, Need);
        internal Benefit Save(int block)
        {
            if (Gap <= 0 || block <= 0) return 0;
            return new(Math.Min(Gap, block) * (Lethal ? 2 : 1.3), Lethal && Gap - block < Hp ? 1 : 0);
        }

        internal Seat(ApiCombatFrame frame, Player player, int hits)
        {
            State = player.PlayerCombatState!;
            Body = player.Creature;
            Hp = Math.Min(Body.MaxHp, Body.CurrentHp + Body.GetPowerAmount<RegenPower>());
            Incoming = CoopTeam.Incoming(frame, Body);
            if (Body.HasPower<IntangiblePower>()) Incoming = Math.Min(hits, Incoming);
            if (Body.GetPowerAmount<BufferPower>() >= hits || Body.HasPower<ExtraTurnPower>()) Incoming = 0;
            Defense = Body.Block + Body.GetPowerAmount<PlatingPower>() + (player.Osty?.CurrentHp ?? 0);
            Gap = Math.Max(0, Incoming - Defense);
            Active = !CombatManager.Instance.IsPlayerReadyToEndTurn(player) && State.Phase == PlayerTurnPhase.Play;
            if (!Active) return;
            int spend = 0;
            foreach (var c in State.Hand.Cards)
            {
                if (c.Type is not (CardType.Attack or CardType.Skill or CardType.Power) ||
                    c.Keywords.Contains(CardKeyword.Unplayable) || c.GetStarCostWithModifiers() > State.Stars) continue;
                int cost = c.EnergyCost.GetAmountToSpend();
                bool playable = c.CanPlay(out var reason, out _);
                if (!playable && reason != UnplayableReason.EnergyCostTooHigh) continue;
                spend += c.EnergyCost.CostsX ? State.Energy + 1 : cost;
                if (!playable) continue;
                if (c.Type == CardType.Power) Powers++;
                if (c.GainsBlock || c.Enchantment?.GainsBlock == true) Blocks++;
                if (c.Type != CardType.Attack) continue;
                Attacks++;
                if (cost == 0 && !c.EnergyCost.CostsX) FreeAttacks++;
                int attackHits = Math.Clamp(Math.Max(Amount(c, "HitCount"), Amount(c, "Repeat")), 1, 10);
                HitCount += attackHits;
                AttackValue += attackHits * Math.Max(Amount(c, "Damage"), 4);
            }
            Need = Math.Max(0, spend - State.Energy);
        }
    }

    private static int Amount(CardModel card, string key) =>
        card.DynamicVars.TryGetValue(key, out var value) ? Math.Clamp(value.IntValue, 0, 10000) : 0;

    internal static int Shield(CardModel card, Creature target, Creature? copy = null)
    {
        var vars = card.DynamicVars;
        decimal value = copy == null ? vars.Block.BaseValue : vars.CalculatedBlock.Calculate(copy);
        var props = copy == null ? vars.Block.Props : vars.CalculatedBlock.Props;
        return (int)Math.Clamp(Hook.ModifyBlock(card.CombatState!, target, value, props, card, null, out _), 0m, 10000m);
    }

    private static int AfterIntercept(ApiCombatFrame frame, Seat self)
    {
        if (self.Body.HasPower<IntangiblePower>() || self.Body.HasPower<ExtraTurnPower>()) return self.Incoming;
        // The live damage hooks already include our current Intercept multiplier.
        // Going from one protected ally to two changes it from 2x to 3x, not 4x.
        int multiplier = 1 + frame.Battle.PlayerCreatures.Count(c => c.IsAlive &&
            c.Powers.Any(p => p is CoveredPower && p.Applier == self.Body));
        int hits = 0;
        long damage = 0;
        foreach (var enemy in frame.Battle.Enemies)
        {
            if (!enemy.IsAlive || enemy.Monster?.NextMove is not { } move) continue;
            foreach (var intent in move.Intents.OfType<AttackIntent>())
            {
                hits += Math.Max(1, intent.Repeats);
                if (intent.DamageCalc == null || intent is not (SingleAttackIntent or MultiAttackIntent))
                {
                    damage += (long)Math.Max(0, intent.GetTotalDamage(frame.Battle.PlayerCreatures, enemy)) *
                        (multiplier + 1) / multiplier;
                    continue;
                }
                decimal current = Hook.ModifyDamage(frame.Battle.RunState, frame.Battle, self.Body, enemy,
                    intent.DamageCalc(), ValueProp.Move, null, null, ModifyDamageHookType.All, CardPreviewMode.None, out _);
                damage += (long)Math.Clamp(current * (multiplier + 1) / multiplier, 0m, int.MaxValue) *
                    Math.Max(0, intent.Repeats);
            }
        }
        return self.Body.GetPowerAmount<BufferPower>() >= hits ? 0 : (int)Math.Min(int.MaxValue, damage);
    }

    private static Benefit ForAlly(ApiCombatFrame frame, CardModel card, Seat self, Seat ally)
    {
        var target = ally.Body;
        var state = ally.State;
        switch (card.Id.Entry)
        {
            case "LIFT":
                return ally.Save(Shield(card, target));
            case "MIMIC":
                // Mimic copies an ally's block onto the caster. Demonic Shield
                // copies in the opposite direction and charges the caster HP.
                return self.Save(Shield(card, self.Body, target));
            case "DEMONIC_SHIELD":
                int loss = card.DynamicVars.HpLoss.IntValue;
                if (self.Body.CurrentHp <= loss || self.Hp <= self.Gap + loss) return 0;
                int block = Shield(card, target, target);
                return ally.Save(block) - 2 * loss;
            case "INTERCEPT":
                // Covered sets the ally's attack damage taken to zero. Intercept
                // multiplies OUR incoming attacks by (1 + covered players).
                if (target.HasPower<CoveredPower>()) return 0;
                int after = Math.Max(0, AfterIntercept(frame, self) - self.Defense - Shield(card, self.Body));
                if (after >= self.Hp) return 0;
                return ally.Save(ally.Gap) + self.Save(self.Gap - after) - Math.Max(0, after - self.Gap);
            case "BELIEVE_IN_YOU":
                return 8 * ally.Energy(card.DynamicVars.Energy.IntValue);
            case "CONSTELLATION":
                return ally.Save(Shield(card, target)) + 7 * ally.Energy(card.DynamicVars.Energy.IntValue)
                    + 5 * ally.Draw(card.DynamicVars.Cards.IntValue);
            case "CONCOCT":
                return Math.Min(5, ally.HitCount) * Amount(card, "ConcoctPower");
            case "BLAZE":
                // Strength persists, even for players who already ended this turn.
                return card.DynamicVars.Strength.IntValue * (1 + ally.HitCount) +
                    Math.Min(6, state.DrawPile.Cards.Count(c => c.Type == CardType.Attack));
            case "COORDINATE":
                return card.DynamicVars.Strength.IntValue * ally.HitCount;
            case "ENRAPTURE":
                return 4 + Math.Min(3, ally.HitCount) * Amount(card, "VigorPower") +
                    (ally.Blocks > 0 ? Math.Min(ally.Gap, Amount(card, "StretchPower")) : 0);
            case "FADE":
                return Math.Min(ally.Gap, ally.Blocks * card.DynamicVars.Dexterity.IntValue);
            case "IGNITION":
                // A hero with no natural orb slots receives a slot on first channel.
                if (state.OrbQueue.Capacity == 0 && target.Player!.Character.BaseOrbSlotCount > 0) return 0;
                return 7 + Math.Min(5, ally.Need) + (state.OrbQueue.Orbs.Count < state.OrbQueue.Capacity ? 3 : 0);
            case "IMITATION_LEARNING":
                // Only Power plays by the chosen teammate are copied.
                return 14 * ally.Powers + 3 * (state.DrawPile.Cards.Count(c => c.Type == CardType.Power)
                    + state.DiscardPile.Cards.Count(c => c.Type == CardType.Power));
            case "LARGESSE":
                return ally.Room == 0 ? 0 : 3 + Math.Min(4, state.Energy);
            case "TUTOR":
                return ally.Room > 0 && state.DrawPile.Cards.Any(c => c.Type is CardType.Skill or CardType.Attack or CardType.Power)
                    ? 6 + Math.Min(4, state.Energy) * 2 : 0;
            case "SOULBOUND":
                // The caster creating Souls is the trigger. The ally receives
                // additional Souls in their draw pile, even with a full hand.
                return 5 + Math.Max(0, 6 - state.DrawPile.Cards.Count) + Math.Min(3, state.Energy);
            default:
                return 0;
        }
    }

    private static Benefit ForParty(CardModel card, Seat self, Seat[] allies)
    {
        var team = allies.Append(self);
        var vars = card.DynamicVars;
        switch (card.Id.Entry)
        {
            case "RALLY":
                return Total(team, s => s.Save(Shield(card, s.Body)));
            case "LEGION_OF_BONE":
                // Summons can absorb a hit, but an Osty is not guaranteed block.
                return team.Sum(s => 3 + Math.Min(s.Gap, vars.Summon.IntValue));
            case "BLADE_SYMPHONY":
                return team.Sum(s => Math.Min(vars.Cards.IntValue, s.Room + (s == self ? 1 : 0))) * 4;
            case "ENERGY_SURGE":
                return 8 * team.Sum(s => s.Energy(vars.Energy.IntValue));
            case "ONE_FOR_ALL":
                return 4 + Amount(card, "OneForAllPower") * team.Sum(s => s.FreeAttacks);
            case "HUDDLE_UP":
                return team.Sum(s => s.Draw(vars.Cards.IntValue, s == self) * (s.State.Energy > 0 ? 4 : 1));
            case "PLOT":
                return 3 * vars.Cards.IntValue * team.Count(s => s.Draws > 0);
            case "GLIMPSE_BEYOND":
                return team.Sum(s => Math.Min(vars.Cards.IntValue, 2) + (s.State.DrawPile.Cards.Count < 6 ? 2 : 0));
            case "SELF_DEPRECATE":
                return allies.Sum(s => Math.Min(s.Room, Amount(card, "Joy")) * 6) - Amount(card, "Sadness") * 2;
            case "YOGA":
                return team.Sum(s => s.Blocks > 0 ? Math.Min(s.Gap, Amount(card, "StretchPower")) : 1);
            case "BEACON_OF_HOPE":
                return allies.Length == 0 ? 0 : 5 + allies.Sum(s => Math.Min(s.Gap, self.Blocks * 3));
            case "CACOPHONY":
                return team.Count() * 3 + team.Sum(s => Math.Min(s.Draws, s.Room)) / 2;
            case "COMPOST":
                return team.Sum(s => s.Energy(vars.Energy.IntValue)) * 3 + 4;
            case "COVERING_FIRE":
                return allies.Length == 0 ? 0 : 4 + allies.Sum(s =>
                    Math.Min(s.Gap, self.State.AvailableArrowCount * Amount(card, "CoveringFirePower")));
            case "ENSEMBLE":
                return 8 * Math.Min(vars.Cards.IntValue, allies.Sum(s => s.Need));
            case "HAMMER_TIME":
                return allies.Length == 0 ? 0 : 4 + 5 * self.State.Hand.Cards.Count(c => Amount(c, "Forge") > 0);
            case "HIBERNATE":
                return 4 + Math.Min(self.Gap, 2 * vars.Repeat.IntValue);
            case "SNEAKY":
                return 4 + Math.Min(self.Gap, allies.Sum(s => s.Attacks) * Amount(card, "SneakyPower"));
            case "TANK":
                int extra = Math.Max(0, self.Incoming + (self.Incoming + 1) / 2 - self.Defense) - self.Gap;
                if (self.Gap + extra >= self.Hp || allies.Length == 0) return 0;
                return Total(allies, s => s.Save(s.Incoming / 2)) - extra + (self.Gap == 0 ? 3 : 0);
            case "UNDERWORLD":
                return allies.Sum(s => s.AttackValue) * .7;
            default:
                return 0;
        }
    }

    private static Benefit AgainstEnemy(ApiCombatFrame frame, CardModel card, Creature enemy, Seat self, Seat[] allies)
    {
        var id = card.Id.Entry;
        int hp = enemy.CurrentHp + enemy.Block;
        if (id == "FLANKING") return Math.Min(hp, allies.Sum(s => s.AttackValue));
        if (id is not ("GANG_UP" or "KNOCKDOWN" or "MIDNIGHT" or "OUTRAGE" or "TAG_TEAM" or "THE_BALL")) return 0;

        // Gang Up computes its base from actual allied hits against this enemy this
        // turn. The normal damage hooks include Strength, Weak and enemy powers.
        var vars = card.DynamicVars;
        bool gang = id == "GANG_UP";
        decimal raw = gang ? vars.CalculatedDamage.Calculate(enemy) : vars.Damage.BaseValue;
        var props = gang ? vars.CalculatedDamage.Props : vars.Damage.Props;
        int damage = (int)Math.Clamp(Hook.ModifyDamage(frame.Battle.RunState, frame.Battle, enemy,
            self.Body, raw, props, card, null, ModifyDamageHookType.All, CardPreviewMode.Normal, out _), 0m, 10000m);
        if (damage >= hp)
        {
            var saved = Total(allies.Append(self), s => s.Save(CoopTeam.Threat(frame, enemy, s.Body)));
            return saved + 35 + Math.Min(25, hp);
        }
        double synergy = id switch
        {
            "KNOCKDOWN" => allies.Sum(s => s.AttackValue) * (Amount(card, "KnockdownPower") - 1),
            "TAG_TEAM" => allies.Max(s => (double?)s.AttackValue / Math.Max(1, s.Attacks)) ?? 0,
            "OUTRAGE" => allies.Length * 1.5,
            "THE_BALL" => allies.Length > 0 ? Amount(card, "Increase") * .5 : 0,
            _ => 0
        };
        return damage + Math.Min(hp - damage, synergy) + 5d / Math.Max(1, hp);
    }
}
