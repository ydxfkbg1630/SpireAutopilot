using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;

namespace SpireAutopilot;

// Only the owner spends a potion. Re-evaluate the recipient from the live legal
// actions, including when the advisor recommended a target before a remote move.
internal static class CoopPotionSupport
{
    internal static bool IsAllyPotion(ApiCombatFrame frame, ApiCombatOption option) =>
        option.Legal.Kind == "use_potion" && option.Hint?.Target?.Player is { } recipient &&
        frame.Actor is { } me && recipient != me;

    // Card legality includes zero-effect plays. Do not probe ShouldDraw here:
    // several powers and runes mutate their own trigger state when queried.
    internal static bool BlockedDraw(CardModel card) => card.Id.Entry == "BATTLE_TRANCE" &&
        card.Owner.Creature.HasPower<NoDrawPower>();

    internal static ApiCombatFrame Filter(ApiCombatFrame frame)
    {
        if (frame.ChoiceKey != null || frame.PartyFiltered) return frame;
        // Slot locks are shared. Survival is evaluated per recipient, including
        // multiple copies of the same potion and co-op support from an AI seat.
        int previous = -1;
        bool enabled = false, forced = false;
        PotionModel? bottle = null;
        List<ApiCombatOption>? legal = null;
        for (int i = 0; i < frame.Options.Count; i++)
        {
            var option = frame.Options[i];
            bool keep = true;
            if (option.Legal.Kind == "use_potion")
            {
                int slot = option.Hint?.PotionSlot ?? -1;
                if (slot != previous)
                {
                    previous = slot;
                    enabled = SlotAllowed(frame, option, out bottle, out forced);
                }
                keep = enabled && Useful(frame, option, bottle!, forced);
            }
            else if (option.Legal.Kind == "play_card" && option.Hint?.Card is { } card)
                keep = !BlockedDraw(card);
            if (!keep)
                legal ??= frame.Options.Take(i).ToList();
            else legal?.Add(option);
        }
        return frame with { Options = legal ?? frame.Options, PartyFiltered = true };
    }

    internal static bool Allowed(ApiCombatFrame frame, ApiCombatOption option) =>
        SlotAllowed(frame, option, out var potion, out var forced) && Useful(frame, option, potion!, forced);

    private static bool Useful(ApiCombatFrame frame, ApiCombatOption option, PotionModel potion, bool forced)
    {
        if (potion.Id.Entry != "BLOOD_POTION" || forced) return true;
        if (option.Hint?.Target is not { IsAlive: true, Player: { } recipient } target ||
            recipient.Creature != target || !frame.Battle.Players.Contains(recipient) ||
            target.CurrentHp >= target.MaxHp) return false;
        int heal = (int)(target.MaxHp * potion.DynamicVars["HealPercent"].BaseValue / 100m);
        var key = (recipient, heal);
        var cache = frame.BloodDecisions ??= new();
        if (!cache.TryGetValue(key, out bool need))
            cache[key] = need = CoopEndTurn.NeedsBlood(frame, recipient, heal);
        return need;
    }

    private static bool SlotAllowed(ApiCombatFrame frame, ApiCombatOption option, out PotionModel? potion, out bool forced)
    {
        potion = null;
        forced = false;
        if (option.Hint?.PotionSlot is not int slot ||
            frame.Actor is not { CanUseOrRemovePotions: true } me ||
            (uint)slot >= (uint)me.PotionSlots.Count || (potion = me.PotionSlots[slot]) == null) return false;
        var settings = OfficialSolver.EmbeddedController?.Assembly.GetType("CombatSolver.SolverSettings");
        var data = settings?.GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        if (data?.GetType().GetProperty("PotionPolicy")?.GetValue(data)?.ToString() == "Disabled") return false;
        string? directive = settings?.GetMethod("ResolvePotionDirective", BindingFlags.Public | BindingFlags.Static)?
            .Invoke(null, [slot, potion.Id.Entry])?.ToString();
        forced = directive == "Force";
        return directive != "Disabled";
    }

    private static int HitCount(ApiCombatFrame frame) => frame.Battle.Enemies.Where(e => e.IsAlive)
        .Sum(e => e.Monster?.NextMove?.Intents.OfType<AttackIntent>().Sum(i => Math.Max(1, i.Repeats)) ?? 0);

    private static string Purpose(string id) => id switch
    {
        "BLOCK_POTION" or "SHIP_IN_A_BOTTLE" or "FORTIFIER" or "HEART_OF_IRON" or "BONE_BREW" => "block",
        "GHOST_IN_A_JAR" or "LUCKY_TONIC" => "prevent",
        "BLOOD_POTION" or "REGEN_POTION" or "AMBERGRIS" or "FRUIT_JUICE" => "heal",
        "ENERGY_POTION" or "RADIANT_TINCTURE" or "CURE_ALL" => "energy",
        "SWIFT_POTION" or "CLARITY" => "draw",
        "STRENGTH_POTION" or "FYSH_OIL" or "FLEX_POTION" or "MAZALETHS_GIFT" => "strength",
        "SPEED_POTION" or "DEXTERITY_POTION" => "dexterity",
        _ => id
    };

    // Return one legal action at a time. A null result rejects a proposed
    // ally throw, but leaves ordinary card play to the engine.
    internal static ApiCombatOption? Pick(ApiCombatFrame frame, ApiCombatOption? planned, bool finishing) =>
        PickWithPriority(frame, planned, finishing, out _);

    internal static ApiCombatOption? PickWithPriority(ApiCombatFrame frame, ApiCombatOption? planned,
        bool finishing, out bool rescue)
    {
        rescue = false;
        if (frame.ChoiceKey != null || frame.Battle.Players.Count < 2 ||
            !finishing && planned?.Legal.Kind != "use_potion" ||
            frame.Actor is not { CanUseOrRemovePotions: true } me ||
            !frame.Options.Any(o => o.Legal.Kind == "use_potion" && o.Hint?.Target?.Player != null))
            return null;

        var manager = CombatManager.Instance;
        var settings = OfficialSolver.EmbeddedController?.Assembly.GetType("CombatSolver.SolverSettings");
        var current = settings?.GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        if (current?.GetType().GetProperty("PotionPolicy")?.GetValue(current)?.ToString() == "Disabled") return null;
        var directive = settings?.GetMethod("ResolvePotionDirective", BindingFlags.Public | BindingFlags.Static);
        var used = manager.History.Entries.OfType<PotionUsedEntry>().Where(e => e.HappenedThisTurn(frame.Battle)).ToArray();
        int hits = HitCount(frame);
        var bottles = new List<Bottle>();
        foreach (var option in frame.Options)
        {
            if (option.Legal.Kind != "use_potion" ||
                option.Hint is not { PotionSlot: int slot, Target: { IsAlive: true, Player: { } recipient } target } ||
                recipient.Creature != target || recipient.PlayerCombatState == null ||
                !frame.Battle.Players.Contains(recipient) ||
                (uint)slot >= (uint)me.PotionSlots.Count || me.PotionSlots[slot] is not { } potion ||
                potion.Owner != me || potion.IsQueued || potion.HasBeenRemovedFromState ||
                potion.Usage is not (PotionUsage.CombatOnly or PotionUsage.AnyTime) ||
                !potion.PassesCustomUsabilityCheck || !potion.IsValidTarget(target) ||
                directive?.Invoke(null, [slot, potion.Id.Entry])?.ToString() == "Disabled") continue;
            bottles.Add(new(option, slot, potion, recipient));
        }
        if (bottles.Count == 0) return null;

        var own = Threat(frame, me, hits);
        int best = 0;
        ApiCombatOption? result = null;
        foreach (var seat in bottles.GroupBy(b => b.Player))
        {
            var ally = seat.Key;
            var risk = ally == me ? own : Threat(frame, ally, hits);
            bool ready = manager.IsPlayerReadyToEndTurn(ally) || ally.PlayerCombatState!.Phase != PlayerTurnPhase.Play;
            var prior = used.Where(e => e.Target == ally.Creature).ToArray();
            // The allowance counts our own defensive bottles, not a teammate's
            // strength drink. Always wait for the native queue before replanning.
            int remaining = 2 - prior.Count(e => e.Potion.Owner == me &&
                Purpose(e.Potion.Id.Entry) is "block" or "heal" or "prevent");
            foreach (var bottle in seat)
            {
                bool preferred = planned?.Legal.Id == bottle.Option.Legal.Id;
                var potion = bottle.Potion;
                int score = 0;
                var after = risk.Apply(potion);
                if (risk.Lethal && remaining > 0 && after.Margin > risk.Margin)
                {
                    if (!after.Lethal)
                        score = Rescue + 200 - Reserve(potion) + Math.Min(20, after.Margin);
                    else if (remaining >= 2)
                    {
                        // Only return the first live option. The actual follow-up will
                        // be selected again after all parties' queued actions resolve.
                        foreach (var next in seat)
                        {
                            if (next.Slot == bottle.Slot || next.Potion == potion) continue;
                            var final = after.Apply(next.Potion);
                            if (final.Lethal || !risk.Apply(next.Potion).Lethal) continue;
                            score = Math.Max(score, Rescue + 100 - Reserve(potion) - Reserve(next.Potion)
                                + Math.Min(15, after.Margin - risk.Margin));
                        }
                    }
                    // Keep an available survival line for our seat. Once it
                    // resolves, the next frame reallocates any remaining bottles.
                    if (score >= Rescue && ally == me) score += 300;
                }
                if (score < Rescue)
                {
                    if (ally == me || own.Lethal || !preferred && !finishing ||
                        prior.Any(e => Purpose(e.Potion.Id.Entry) == Purpose(potion.Id.Entry))) continue;
                    if (!risk.Lethal && remaining == 2) score = Protection(potion, risk, after, preferred);
                    if (!ready && (preferred || finishing && risk.Gap >= 10))
                        score = Math.Max(score, Resources(potion, ally, ally.PlayerCombatState!, preferred));
                }
                if (score <= 0) continue;
                if (preferred) score += score >= Rescue ? 8 : 200;
                if (score <= best) continue;
                best = score;
                result = bottle.Option;
            }
        }
        rescue = best >= Rescue;
        return result;
    }

    private const int Rescue = 1000;
    private readonly record struct Bottle(ApiCombatOption Option, int Slot, PotionModel Potion, Player Player);

    // Treat turn-end plating and regeneration as pending. Fortifier only doubles
    // actual block. Percentage healing uses the recipient's HP cap and truncates.
    private readonly record struct Danger(int Damage, int Hits, int Buffers, int Block, int Absorb, int Hp, int MaxHp)
    {
        public int Gap => Buffers >= Hits ? 0 : (int)Math.Max(0, (long)Damage - Block - Absorb);
        public int Margin => Hp - Gap;
        public bool Lethal => Margin <= 0;

        public Danger Apply(PotionModel potion)
        {
            var vars = potion.DynamicVars;
            int current = Block;
            int MoreBlock(int added) => (int)Math.Min(999999999, (long)current + added);
            return potion.Id.Entry switch
            {
                "BLOCK_POTION" or "SHIP_IN_A_BOTTLE" => this with { Block = MoreBlock(vars.Block.IntValue) },
                "FORTIFIER" => this with { Block = MoreBlock(Block) },
                "HEART_OF_IRON" => this with { Absorb = Absorb + vars["PlatingPower"].IntValue },
                "BONE_BREW" => this with { Absorb = Absorb + vars.Summon.IntValue },
                "GHOST_IN_A_JAR" => this with { Damage = Math.Min(Hits, Damage) },
                "LUCKY_TONIC" => this with { Buffers = Buffers + vars["BufferPower"].IntValue },
                "REGEN_POTION" => this with { Hp = Math.Min(MaxHp, Hp + vars["RegenPower"].IntValue) },
                "BLOOD_POTION" or "AMBERGRIS" => this with
                {
                    Hp = Math.Min(MaxHp, Hp + (int)(MaxHp * vars["HealPercent"].BaseValue / 100m)),
                    // Ambergris grants its recipient another player turn before
                    // the enemy phase, even when the heal alone would fall short.
                    Damage = potion.Id.Entry == "AMBERGRIS" ? 0 : Damage
                },
                "FRUIT_JUICE" => this with { Hp = Hp + vars.MaxHp.IntValue, MaxHp = MaxHp + vars.MaxHp.IntValue },
                _ => this
            };
        }
    }

    private static Danger Threat(ApiCombatFrame frame, Player player, int hits)
    {
        var target = player.Creature;
        int incoming = CoopTeam.Incoming(frame, target);
        int absorb = target.GetPowerAmount<PlatingPower>() + (player.Osty?.CurrentHp ?? 0);
        int hp = Math.Min(target.MaxHp, target.CurrentHp + target.GetPowerAmount<RegenPower>());
        if (target.HasPower<IntangiblePower>()) incoming = Math.Min(hits, incoming);
        if (target.GetPowerAmount<ExtraTurnPower>() > 0) incoming = 0;
        return new(incoming, hits, target.GetPowerAmount<BufferPower>(), target.Block, absorb, hp, target.MaxHp);
    }

    internal static bool Required(int slot, PotionModel potion)
    {
        var settings = OfficialSolver.EmbeddedController?.Assembly.GetType("CombatSolver.SolverSettings");
        var data = settings?.GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        return data?.GetType().GetProperty("PotionPolicy")?.GetValue(data)?.ToString() == "RequireAtLeastOne" ||
            settings?.GetMethod("ResolvePotionDirective", BindingFlags.Public | BindingFlags.Static)?
                .Invoke(null, [slot, potion.Id.Entry])?.ToString() == "Force";
    }

    internal static int Reserve(PotionModel potion) => potion.Id.Entry switch
    {
        "AMBERGRIS" => 45,
        "GHOST_IN_A_JAR" or "LUCKY_TONIC" => 22,
        "FRUIT_JUICE" or "REGEN_POTION" or "BLOOD_POTION" => 15,
        _ => 9
    };

    private static int Protection(PotionModel potion, Danger risk, Danger after, bool preferred)
    {
        int saved = after.Margin - risk.Margin;
        if (saved <= 0) return 0;
        int value = Math.Min(risk.Gap, saved);
        int reserve = Reserve(potion);
        if (preferred && potion.Id.Entry is "BLOOD_POTION" or "REGEN_POTION" or "AMBERGRIS" &&
            after.Hp > risk.Hp && risk.Hp * 2 < risk.MaxHp) return 50;
        if (preferred && potion.Id.Entry is "FRUIT_JUICE" or "HEART_OF_IRON") return 40;
        if (value < (preferred ? 3 : reserve)) return 0;
        return 50 + Math.Min(100, value) - reserve;
    }

    private static int Resources(PotionModel potion, Player ally, PlayerCombatState state, bool preferred)
    {
        var target = ally.Creature;
        var hand = state.Hand.Cards;
        int space = Math.Max(0, CardPile.MaxCardsInHand - hand.Count);
        int draw = target.HasPower<NoDrawPower>() ? 0 :
            Math.Min(space, state.DrawPile.Cards.Count + state.DiscardPile.Cards.Count);
        var vars = potion.DynamicVars;
        string id = potion.Id.Entry;
        bool EnergyHelps() => !target.HasPower<NoEnergyGainPower>() && hand.Any(card =>
        {
            bool playable = card.CanPlay(out var reason, out _);
            if (card.EnergyCost.CostsX) return playable;
            return reason == UnplayableReason.EnergyCostTooHigh &&
                card.EnergyCost.GetWithModifiers(CostModifiers.All) <= state.Energy + vars.Energy.IntValue;
        });

        // Autonomous resource aid needs a concrete play or a stalled hand.
        // Broader build-specific gifts require an explicit advisor recommendation.
        switch (id)
        {
            case "ENERGY_POTION":
            case "RADIANT_TINCTURE":
                return EnergyHelps() ? 30 : 0;
            case "CURE_ALL":
                return EnergyHelps() || draw > 0 && !target.HasPower<NoEnergyGainPower>() ? 35 : 0;
            case "STAR_POTION":
                return hand.Any(c => !c.CanPlay(out var reason, out _) && reason == UnplayableReason.StarCostTooHigh &&
                    c.GetStarCostWithModifiers() <= state.Stars + vars.Stars.IntValue) ? 30 : 0;
            case "SWIFT_POTION":
            case "CLARITY":
                return draw > 0 && state.Energy > 0 && (preferred || !state.HasCardsToPlay()) ? 25 : 0;
        }
        if (!preferred) return 0;
        bool attack = hand.Any(c => c.Type == CardType.Attack && c.CanPlay());
        bool worthwhile = id switch
        {
            "STRENGTH_POTION" or "FYSH_OIL" or "MAZALETHS_GIFT" =>
                attack || state.DrawPile.Cards.Any(c => c.Type == CardType.Attack),
            "FLEX_POTION" or "GIGANTIFICATION_POTION" => attack,
            "SOLDIERS_STEW" => state.AllCards.Any(c => c.Tags.Contains(CardTag.Strike)),
            "SPEED_POTION" or "DEXTERITY_POTION" =>
                hand.Any(c => c.CanPlay() && c.DynamicVars.TryGetValue("Block", out _)),
            "BLESSING_OF_THE_FORGE" => hand.Any(c => c.IsUpgradable && c.CanPlay()),
            "DUPLICATOR" => !target.HasPower<DuplicationPower>() && state.HasCardsToPlay(),
            "FOCUS_POTION" => state.OrbQueue.Orbs.Count > 0,
            "POTION_OF_CAPACITY" => state.OrbQueue.Capacity is > 0 and < 10,
            "KINGS_COURAGE" => space > 0 || hand.Any(c => c.Id.Entry == "SOVEREIGN_BLADE"),
            "PRECISION_POTION" => state.AvailableArrowCount > 0,
            "STABLE_SERUM" => hand.Count > 0 && !target.HasPower<RetainHandPower>(),
            "LIQUID_BRONZE" => !target.HasPower<ThornsPower>(),
            "CUNNING_POTION" or "POT_OF_GHOULS" or "COSMIC_CONCOCTION" => space >= vars.Cards.IntValue,
            "BOTTLED_SONG" or "OROBIC_ACID" => space >= 3,
            "ENTROPIC_BREW" => ally.HasOpenPotionSlots,
            // Selection prompts, hand replacement, exhaust, random costs and
            // automatic plays belong to the recipient's own decision.
            _ => false
        };
        return worthwhile ? 20 : 0;
    }
}
