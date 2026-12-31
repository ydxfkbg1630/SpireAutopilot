using System.Text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// Object identity differs between the private game and the real game. Compare
// ordered, playable state instead. Never keep native objects in the returned path.
internal static class HexPosition
{
    internal static string Key(CombatState state)
    {
        var s = new StringBuilder(2048);
        AppendState(s, state);
        return s.ToString();
    }

    internal static void AppendState(StringBuilder s, CombatState state)
    {
        s.Append(state.RoundNumber).Append('/').Append((int)state.CurrentSide)
            .Append('/').Append(state.RunState.CurrentActIndex);
        foreach (var c in state.Creatures)
        {
            s.Append("|u").Append(c.CombatId).Append('/').Append(c.Monster?.Id.Entry).Append('/')
                .Append(c.CurrentHp).Append('/').Append(c.MaxHp).Append('/').Append(c.Block)
                .Append('/').Append(c.Monster?.NextMove?.Id).Append('/').Append(c.IsHittable);
            if (c.Monster is { } monster) HexGraph.PositionRecords.AppendMonster(s, monster);
            foreach (var p in c.Powers)
            {
                s.Append(':').Append(p.Id.Entry).Append('/').Append(p.Amount).Append('/').Append(p.AmountOnTurnStart);
                HexRouteStamp.AppendCounters(s,p);
            }
        }
        foreach (var c in state.Enemies) s.Append("|e").Append(c.CombatId);
        foreach (var m in state.Modifiers.Concat(state.RunState.Modifiers))
        {
            s.Append("|m").Append(m.Id.Entry);
            HexRouteStamp.AppendCounters(s,m);
        }
        foreach (var p in state.Players)
        {
            s.Append("|p").Append(p.Creature.CombatId).Append('/').Append(p.NetId).Append('/').Append(p.Gold);
            foreach (var r in p.Relics)
            {
                s.Append("|r").Append(r.Id.Entry).Append('/').Append(r.IsMelted);
                HexRouteStamp.AppendCounters(s,r);
            }
            foreach (var potion in p.PotionSlots) s.Append("|v").Append(potion?.Id.Entry).Append('/').Append(potion?.IsQueued);
            if (p.PlayerCombatState is not { } pcs) continue;
            s.Append("|t").Append(pcs.TurnNumber).Append('/').Append(pcs.Energy).Append('/').Append(pcs.Stars);
            foreach (var o in pcs.OrbQueue.Orbs) s.Append("|o").Append(o.Id.Entry);
            foreach (var pile in new[] { pcs.Hand, pcs.DrawPile, pcs.DiscardPile, pcs.ExhaustPile, pcs.PlayPile })
            {
                s.Append('|').Append(pile.Type);
                foreach (var c in pile.Cards)
                {
                    s.Append(':').Append(c.Id.Entry).Append('/').Append(c.CurrentUpgradeLevel).Append('/')
                        .Append(c.EnergyCost._base).Append('/').Append(c.ExhaustOnNextPlay).Append('/')
                        .Append(c.BaseReplayCount).Append('/').Append(c.Enchantment?.Id.Entry).Append('/')
                        .Append(c.Enchantment?.Amount).Append('/').Append(c.Affliction?.Id.Entry).Append('/').Append(c.Affliction?.Amount);
                    if (pile == pcs.Hand)
                        s.Append('/').Append(c.EnergyCost.GetAmountToSpend()).Append('/').Append(c.GetStarCostWithModifiers());
                    HexRouteStamp.AppendCounters(s,c);
                    AppendCostAndGrowth(s,c);
                    HexGraph.PositionRecords.AppendCard(s,c);
                    if (c.Enchantment is { } enchant) HexRouteStamp.AppendCounters(s,enchant);
                    if (c.Affliction is { } affliction) HexRouteStamp.AppendCounters(s,affliction);
                }
            }
            foreach (var rng in p.PlayerRng.ToSerializable().Rngs)
                s.Append("|pr").Append(rng.Key).Append('/').Append(rng.Value.counter);
        }
        foreach (var rng in state.RunState.Rng.ToSerializable().Rngs)
            s.Append("|rng").Append(rng.Key).Append('/').Append(rng.Value.counter);
        foreach (var p in CombatManager.Instance.PlayersTakingExtraTurn) s.Append("|extra").Append(p.Creature.CombatId);
        AppendHistory(s);
    }

    private static void AppendCostAndGrowth(StringBuilder s, CardModel c)
    {
        foreach (var m in c.EnergyCost._localModifiers)
            s.Append("/e").Append(m.Amount).Append('/').Append((int)m.Type)
                .Append('/').Append((int)m.Expiration).Append('/').Append(m.IsReduceOnly);
        foreach (var m in c._temporaryStarCosts)
        {
            if (m == null) continue;
            s.Append("/s").Append(m.Cost).Append('/').Append(m.ClearsWhenTurnEnds)
                .Append('/').Append(m.ClearsWhenCardIsPlayed);
        }
        if (c._keywordsAddedFromOutside.Count > 0)
            s.Append("/+").AppendJoin(',', c._keywordsAddedFromOutside.Order());
        if (c._keywordsRemovedFromOutside.Count > 0)
            s.Append("/-").AppendJoin(',', c._keywordsRemovedFromOutside.Order());
        // Evolution and Claw can change the combat copy without touching the
        // deck card's persistent bonus. Read base values, never preview damage.
        if (c.DynamicVars.TryGetValue("Damage", out var damage)) s.Append("/D").Append(damage.BaseValue);
        if (c.DynamicVars.TryGetValue("Block", out var block)) s.Append("/B").Append(block.BaseValue);
    }

    // A rune can count earlier draws, attacks or first-in-series manual plays
    // even when all piles and HP are identical. Keep the ordered history compact
    // and independent of process-local object addresses and string hash seeds.
    private static void AppendHistory(StringBuilder s)
    {
        ulong history = 14695981039346656037UL;
        int plays = 0, draws = 0;
        void Add(uint value) => history = unchecked((history ^ value) * 1099511628211UL);
        void Card(string id)
        {
            Add((uint)id.Length);
            foreach (char ch in id) Add(ch);
        }
        void Play(CardPlay play)
        {
            Card(play.Card.Id.Entry);
            Add((uint)play.Card.Type);
            Add(play.Target?.CombatId ?? uint.MaxValue);
            Add(play.IsAutoPlay ? 1U : 0U);
            Add(play.IsFirstInSeries ? 1U : 0U);
            Add((uint)play.Resources.EnergyValue);
            Add((uint)play.Resources.StarValue);
        }
        foreach (var entry in CombatManager.Instance.History.Entries)
        {
            switch (entry)
            {
                case CardDrawnEntry drawn:
                    draws++;
                    Add(1);
                    Card(drawn.Card.Id.Entry);
                    Add(drawn.FromHandDraw ? 1U : 0U);
                    break;
                case CardPlayStartedEntry started:
                    Add(2);
                    Play(started.CardPlay);
                    break;
                case CardPlayFinishedEntry finished:
                    plays++;
                    Add(3);
                    Play(finished.CardPlay);
                    Add(finished.WasEthereal ? 1U : 0U);
                    break;
                default: continue;
            }
            Add((uint)entry.RoundNumber);
            Add((uint)entry.CurrentSide);
            Add(entry.Actor?.CombatId ?? uint.MaxValue);
            if (entry.Actor?.Player is { } owner)
                Add(entry._playerTurnNumbers.TryGetValue(owner.NetId, out var n) ? (uint)n : uint.MaxValue);
        }
        s.Append("|h").Append(plays).Append('/').Append(draws).Append('/').Append(history);
    }
}
