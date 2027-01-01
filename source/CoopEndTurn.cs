using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.ValueProps;
using static SpireAutopilot.CoopTurnSearch;

namespace SpireAutopilot;

// Capture only cards actually in hand. Phrog Parasite and Wriggler put
// Infection in the discard pile; a status intent alone costs no HP this turn.
internal static class CoopEndTurn
{
    private static int? Effect(CardModel card) => card.HasTurnEndInHandEffect
        ? Hit.HandEffect(card.Id.Entry, card.Type == CardType.Status && card.IsTransformable) : null;

    internal static bool Pending(ApiCombatFrame frame)
    {
        foreach (var player in frame.Battle.Players)
        {
            if (!player.Creature.IsAlive || player.PlayerCombatState is not { } state) continue;
            foreach (var card in state.Hand.Cards)
                if (Effect(card) != null) return true;
            foreach (var power in player.Creature.Powers)
                if (power is ConstrictPower or MagicBombPower or DemisePower or DoomPower
                    or DisintegrationPower or InsatiableDominionPower) return true;
        }
        return false;
    }

    internal static bool NextPhase(Creature foe) => foe.Powers.Any(p =>
        p is InfestedPower or SurprisePower or SteamEruptionPower or AdaptablePower or StockPower { Amount: > 0 });

    // The recipient of a copied shield is not necessarily its selected target.
    // Resolve the same amount for the fallback's ranking and the end-step model.
    internal static int Shield(CardModel card, Creature? target, out Creature recipient)
    {
        var owner = card.Owner.Creature;
        recipient = target is { IsPlayer: true } && card.Id.Entry is not ("MIMIC" or "INTERCEPT") ? target : owner;
        if (!card.GainsBlock) return 0;
        if (card.Id.Entry == "ENTRENCH")
            return (int)Math.Clamp(Hook.ModifyBlock(card.CombatState!, owner, owner.Block,
                ValueProp.Unpowered | ValueProp.Move, card, null, out _), 0m, 10000m);
        if (card.Id.Entry == "ESCAPE_PLAN") return 0; // Depends on a future draw.
        if (card.Id.Entry is "STACK" or "MIRAGE" or "MIMIC" or "DEMONIC_SHIELD")
            return CoopSupport.Shield(card, recipient, target ?? owner);
        return card.DynamicVars.TryGetValue("Block", out _) ? CoopSupport.Shield(card, recipient) : 0;
    }

    // Use exactly the same hand, passive defenses, powers and intent order as the
    // team search. A heal has to help this recipient, not the owner of the bottle.
    internal static bool NeedsBlood(ApiCombatFrame frame, Player recipient, int heal)
    {
        var foes = frame.Battle.Enemies.Where(e => e.IsAlive).ToArray();
        if (foes.Length == 0 || recipient.PlayerCombatState == null) return false;
        if (foes.Length > MaxFoes)
            return CoopTeam.Incoming(frame, recipient.Creature) >= recipient.Creature.Block + recipient.Creature.CurrentHp;
        CaptureThreat(frame, recipient, foes, null, out var seat, out var hits);
        return BloodWorthUsing(seat, hits, foes.Length, heal);
    }

    private static void CaptureThreat(ApiCombatFrame frame, Player player, Creature[] foes,
        Dictionary<object, int>? resources, out Seat seat, out Hit[] hits)
    {
        var body = player.Creature;
        seat = WithPassiveBlock(frame, player, new(body.CurrentHp, body.MaxHp, body.Block,
            body.GetPowerAmount<PlatingPower>(), body.GetPowerAmount<BufferPower>(), body.HasPower<IntangiblePower>(),
            body.HasPower<ExtraTurnPower>(), body.GetPowerAmount<RegenPower>(), Osty: player.Osty?.CurrentHp ?? 0));
        var row = new List<Hit>();
        Hand(frame, player, row, resources);
        Powers(frame, body, foes, row);
        for (int f = 0; f < foes.Length; f++)
        {
            if (foes[f].Monster?.NextMove is not { } next) continue;
            foreach (var intent in next.Intents.OfType<AttackIntent>())
            {
                if (intent is MultiAttackIntent && intent.Repeats <= 0) continue;
                int n = Math.Clamp(intent.Repeats, 1, 100);
                row.Add(new(f, CoopTeam.DamagePerHit(frame, foes[f], body, intent, n), n));
            }
        }
        hits = row.ToArray();
    }

    // Emergency play may run after a failed route import. Keep it independent
    // of that importer, and use the same end-step resolver for one legal play
    // at a time. No follow-up search, enemy-state cloning or network actions.
    internal static Plan? EmergencyDefense(ApiCombatFrame frame, Player me)
    {
        if (!Pending(frame)) return null;
        var players = frame.Battle.Players.Where(p => p.Creature.IsAlive && p.PlayerCombatState != null)
            .OrderBy(p => p == me ? 0 : 1).ToArray();
        var foes = frame.Battle.Enemies.Where(e => e.IsAlive).ToArray();
        if (players.Length is < 1 or > MaxSeats || players[0] != me || foes.Length is < 1 or > MaxFoes) return null;
        var seats = new Seat[players.Length];
        var hits = new Hit[players.Length][];
        var resources = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < players.Length; i++)
        {
            CaptureThreat(frame, players[i], foes, i == 0 ? resources : null, out seats[i], out hits[i]);
        }
        var defenses = new List<Move>();
        foreach (var option in frame.Options)
        {
            if (option.Selected || option.Hint is not { } hint) continue;
            int seat = hint.Target is { IsPlayer: true } target ? Array.FindIndex(players, p => p.Creature == target) : 0;
            if (seat < 0) continue;
            if (option.Legal.Kind == "play_card" && hint.Card is { } card)
            {
                int resource = resources.GetValueOrDefault(card, 63);
                int block = Shield(card, hint.Target, out var recipient);
                if (recipient == me.Creature) seat = 0;
                int[]? party = card.Id.Entry == "RALLY"
                    ? players.Select(p => CoopSupport.Shield(card, p.Creature)).ToArray() : null;
                bool discard = card.Id.Entry == "SURVIVOR" && hits[0].Any(h => h.DiscardRank > 0) &&
                    !me.PlayerCombatState!.Hand.Cards.Any(c => c != card && c.IsSlyThisTurn);
                if (block <= 0 && resource == 63 && card.Id.Entry != "COMPACT" && !discard && party == null) continue;
                defenses.Add(new(option.Legal.Id, resource, Target: seat, Block: block, Terminal: true,
                    HpCost: card.Id.Entry == "DEMONIC_SHIELD" ? card.DynamicVars.HpLoss.IntValue : 0,
                    TeamBlock: party != null, PartyBlock: party, Compact: card.Id.Entry == "COMPACT",
                    DiscardBurn: discard));
            }
            else if (option.Legal.Kind == "use_potion" && hint.PotionSlot is int slot &&
                me.PotionSlots[slot] is { } potion && potion.DynamicVars.TryGetValue("Block", out var shield))
                defenses.Add(new(option.Legal.Id, 63, Target: seat, Block: shield.IntValue, Terminal: true, Price: 1));
        }
        return Search(new(seats, hits, foes.Select(e => e.CurrentHp + e.Block).ToArray(), 0, 0,
            defenses.ToArray()), CancellationToken.None, width: 1, limit: defenses.Count);
    }

    // Native solutions own their explicit choices. When the team policy
    // plays Survivor, discard the projected threat from the live legal list.
    internal static ApiCombatOption? PickDiscard(ApiCombatFrame frame)
    {
        if (frame.PromptKey != "TO_DISCARD" || frame.Selected >= frame.MaxSelect ||
            frame.Selected >= frame.MinSelect || frame.Actor is not
                { PlayerCombatState: { } pcs } player) return null;
        int best = 0;
        ApiCombatOption? choice = null;
        foreach (var option in frame.Options)
        {
            if (option.Selected || option.Legal.Kind != "select_card" || option.Hint?.Card is not { } card ||
                card.Owner != player || card.Pile?.Type != PileType.Hand) continue;
            if (card.IsSlyThisTurn) return null;
            if (Effect(card) is not { } effect) continue;
            int rank = Hit.Rank(effect, Amount(frame, player.Creature, card, effect, pcs.Hand.Cards.Count));
            if (rank <= best) continue;
            best = rank;
            choice = option;
        }
        return choice;
    }

    private static int Amount(ApiCombatFrame frame, Creature body, CardModel card, int effect, int handCount)
    {
        if (effect == Hit.Regret) return handCount;
        if (effect is Hit.Beckon or Hit.HpLoss)
            return CoopTeam.EndDamage(frame, body, card.DynamicVars.HpLoss.BaseValue,
                ValueProp.Unblockable | ValueProp.Unpowered | ValueProp.Move, card);
        var damage = card.DynamicVars.Damage;
        return CoopTeam.EndDamage(frame, body, damage.BaseValue, damage.Props, card);
    }

    // Zero-block relics check actual block before plating and orbs trigger.
    // Include only personal Frost; a teammate's orbs may trigger after our hand.
    internal static Seat WithPassiveBlock(ApiCombatFrame frame, Player player, Seat seat)
    {
        int empty = 0, perCard = 0, frost = 0;
        foreach (var relic in player.Relics)
        {
            if (relic.IsMelted || relic.IsUsedUp) continue;
            if (relic is Orichalcum or FakeOrichalcum) empty += relic.DynamicVars.Block.IntValue;
            else if (relic is CloakClasp) perCard += relic.DynamicVars.Block.IntValue;
        }
        var state = player.PlayerCombatState!;
        foreach (var orb in state.OrbQueue.Orbs)
            if (orb is FrostOrb)
                frost += (int)Math.Clamp(orb.PassiveVal, 0m, 99999m) *
                    Math.Clamp(Hook.ModifyOrbPassiveTriggerCount(frame.Battle, orb, 1, out _), 0, 100);
        return seat with { Absorb = seat.Absorb + frost, EmptyBlockBonus = empty,
            BlockPerCard = perCard, HandCount = state.Hand.Cards.Count };
    }

    internal static void Hand(ApiCombatFrame frame, Player player, List<Hit> hits,
        Dictionary<object, int>? resources)
    {
        var body = player.Creature;
        var hand = player.PlayerCombatState!.Hand.Cards;
        foreach (var card in hand)
        {
            if (Effect(card) is not { } effect) continue;
            int resource = -1;
            if (resources != null && resources.Count < 64 && !card.Keywords.Contains(CardKeyword.Unplayable))
                resources.Add(card, resource = resources.Count);
            int amount = Amount(frame, body, card, effect, hand.Count);
            hits.Add(new(effect, amount, 1, resource, Burn: resources != null && card.Id.Entry == "BURN",
                DiscardRank: resources == null ? 0 : Hit.Rank(effect, amount)));
        }
    }

    internal static void Powers(ApiCombatFrame frame, Creature body, Creature[] foes, List<Hit> hits)
    {
        foreach (var power in body.Powers)
        {
            if (power is ConstrictPower or MagicBombPower)
            {
                if (power is MagicBombPower && power.Applier is not { IsAlive: true }) continue;
                int source = power.Applier == null ? -1 : Array.IndexOf(foes, power.Applier);
                hits.Add(new(Hit.TurnEnd, CoopTeam.EndDamage(frame, body, power.Amount, ValueProp.Unpowered,
                    dealer: body), 1, Source: source));
            }
            else if (power is DemisePower)
                hits.Add(new(Hit.HpLoss, CoopTeam.EndDamage(frame, body, power.Amount,
                    ValueProp.Unblockable | ValueProp.Unpowered), 1));
            else if (power is DoomPower) hits.Add(new(Hit.Doom, power.Amount, 1));
        }
        // Late hooks follow the hand, normal end-of-turn powers and Doom.
        foreach (var power in body.Powers)
        {
            if (power is DisintegrationPower)
                hits.Add(new(Hit.TurnEnd, CoopTeam.EndDamage(frame, body, power.Amount, ValueProp.Unpowered,
                    dealer: body), 1));
            else if (power is InsatiableDominionPower hunger)
                hits.Add(new(Hit.TurnEnd, CoopTeam.EndDamage(frame, body, hunger.DisplayAmount, ValueProp.Unpowered), 1));
        }
    }
}
