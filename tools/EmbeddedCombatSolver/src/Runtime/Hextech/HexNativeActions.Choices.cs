using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.TestSupport;

namespace CombatSolver;

internal static partial class HexNativeActions
{
    internal static ICardSelector OpeningSelector(Player player) => new Selector(player, "PRELUDE", []);

    // Record one zero-based index array per actual ICardSelector window, including
    // empty optional choices. The game sorts draw-pile options before this call.
    private sealed class Selector(Player me, string? origin, List<int[]> choices, HexChoiceSearch? branch = null) : ICardSelector
    {
        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            var cards = options as IReadOnlyList<CardModel> ?? options.ToArray();
            var normal = Select(cards, minSelect, maxSelect);
            var picks = branch?.Choose(cards, minSelect, maxSelect, false, normal) ?? normal;
            choices.Add(picks);
            return Task.FromResult<IEnumerable<CardModel>>(Array.ConvertAll(picks, index => cards[index]));
        }

        public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options,
            IReadOnlyList<CardRewardAlternative> alternatives)
        {
            var cards = options.Select(result => result.Card).ToArray();
            var normal = Select(cards, 1, 1);
            var picks = branch?.Choose(cards, 1, 1, true, normal) ?? normal;
            choices.Add(picks);
            return new() { card = picks.Length == 0 ? null : options[picks[0]].Card };
        }

        private int[] Select(IReadOnlyList<CardModel> cards, int min, int max)
        {
            if (choices.Count >= 128) throw new InvalidOperationException("Runaway Hextech card selection.");
            int limit = Math.Clamp(max, 0, cards.Count);
            if (limit == 0) return [];
            int mandatory = Math.Clamp(min, 0, limit);
            var pcs = me.PlayerCombatState;
            var pile = cards[0].Pile?.Type;
            bool inHand = pile == PileType.Hand;
            var request = inHand ? HexHandPromptPatch.For(me) : default;
            var source = request.Source ?? pcs?.PlayPile.Cards.LastOrDefault()?.Id.Entry ?? origin;
            var action = inHand ? HexHandPriority.Resolve(request.Prompt, source) : HexHandPriority.Action.Other;
            int incoming = 0, enemyHp = 0;
            if (action != HexHandPriority.Action.Other && me.Creature.CombatState is { } combat)
            {
                foreach (var enemy in combat.Enemies)
                {
                    if (!enemy.IsAlive) continue;
                    if (enemy.IsHittable)
                        enemyHp = enemyHp == 0 ? enemy.CurrentHp + enemy.Block : Math.Min(enemyHp, enemy.CurrentHp + enemy.Block);
                    if (enemy.Monster?.NextMove?.Intents is not { } intents) continue;
                    foreach (var intent in intents)
                        if (intent is AttackIntent attack)
                            incoming += attack.GetTotalDamage(combat.PlayerCreatures, enemy);
                }
                incoming = Math.Max(0, incoming - me.Creature.Block);
            }
            bool remove = inHand
                ? source is not ("ARMAMENTS" or "HAND_TRICK" or "NIGHTMARE" or "DUAL_WIELD" or
                    "DECISIONS_DECISIONS" or "HEIRLOOM_HAMMER" or "TRANSFIGURE")
                : pile == PileType.Draw && source is "CHARGE" or "SEANCE";
            // Generated-card screens use 0..1 even when a selection is required.
            if (pile is null or PileType.None) mandatory = Math.Max(mandatory, 1);
            var ranked = new HexHandPriority.Ranked[cards.Count];
            for (int i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                int value = card.Rarity switch
                {
                    CardRarity.Ancient or CardRarity.Rare => 9,
                    CardRarity.Uncommon => 6,
                    CardRarity.Basic => 1,
                    _ => 4
                };
                value += 2 * card.CurrentUpgradeLevel + (card.Enchantment != null ? 2 : 0);
                if (card.Type == CardType.Power) value += 2;
                bool unplayable = card.Keywords.Contains(CardKeyword.Unplayable);
                // White Hole is a playable status token. It draws cards when played
                // and can generate energy on draw. Keep it for Prelude and for
                // discard/exhaust prompts instead of throwing it away as a status.
                bool whiteHole = card.Id.Entry == "WHITE_HOLE_CARD" && !unplayable;
                bool junk = card.Type is CardType.Curse or CardType.Quest ||
                    card.Type == CardType.Status && !whiteHole;
                if (whiteHole) value += 2 * card.DynamicVars.Cards.IntValue;
                bool affordable = !unplayable;
                if (junk || (unplayable && action == HexHandPriority.Action.Other))
                    value = -10;
                else if (pcs != null && !card.IsCanonical && card.CombatState != null &&
                    !card.EnergyCost.CostsX && source is not ("DECISIONS_DECISIONS" or "HAND_TRICK"))
                {
                    int cost = card.EnergyCost.GetResolved();
                    if (cost > pcs.Energy)
                    {
                        affordable = false;
                        if (action == HexHandPriority.Action.Other) value -= 4;
                    }
                    else if (cost == 0) value += 2;
                }
                int score = remove ? 2 - value : value;
                if (action != HexHandPriority.Action.Other && pcs != null)
                {
                    int Read(string key) => card.DynamicVars.TryGetValue(key, out var v)
                        ? (int)Math.Clamp(v.BaseValue, 0m, 10000m) : 0;
                    int hits = Math.Clamp(Math.Max(Read("Hits"), Math.Max(Read("HitCount"), Read("Repeat"))), 1, 100);
                    score = HexHandPriority.Score(action, card.Id.Entry, value, junk, card.IsSlyThisTurn,
                        affordable && card.GetStarCostWithModifiers() <= pcs.Stars, card.ShouldRetainThisTurn,
                        Math.Max(Read("Damage"), Read("CalculatedDamage")) * hits,
                        Math.Max(Read("Block"), Read("CalculatedBlock")), Read("Cards"), incoming,
                        me.Creature.CurrentHp, enemyHp);
                }
                // Preserve the native sorted order of generated rewards and draw-pile setup.
                uint key = inHand ? NetCombatCardDb.Instance.TryGetCardId(card, out var id) ? id : 0 : (uint)i;
                ranked[i] = new(score, inHand ? card.Id.Entry : string.Empty, key, i);
            }
            Array.Sort(ranked);
            int count = mandatory;
            while (count < limit && ranked[count].Score > 0) count++;
            var result = new int[count];
            for (int i = 0; i < count; i++) result[i] = ranked[i].Index;
            if (source == "PRELUDE" && pile == PileType.Draw && count > 1)
            {
                incoming = me.Creature.CombatState is { } state
                    ? state.Enemies.Where(e => e.IsAlive).Sum(e => e.Monster!.NextMove.Intents
                        .OfType<AttackIntent>().Sum(a => a.GetTotalDamage(state.PlayerCreatures, e))) : 0;
                int guards = Math.Min(count - 1, Math.Max(0, (incoming - me.Creature.Block + 4) / 5));
                var picked = ranked.Where(c => c.Score > 0 && cards[c.Index].Id.Entry.StartsWith("DEFEND_", StringComparison.Ordinal))
                    .Take(guards).Concat(ranked.Where(c => c.Score > 0 && cards[c.Index].Type == CardType.Attack)
                        .Take(Math.Max(1, count - guards - 1))).Concat(ranked)
                    .Select(c => c.Index).Distinct().Take(count).ToArray();
                return picked;
            }
            return result;
        }
    }
}
