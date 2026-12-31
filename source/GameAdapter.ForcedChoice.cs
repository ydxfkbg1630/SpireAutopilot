using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    internal static (ApiCombatOption Option, string Reason)? RecommendForcedChoice(ApiCombatFrame frame)
    {
        if (frame.ChoiceKey == null)
            return null;
        var confirm = frame.Options.FirstOrDefault(o => o.Legal.Kind == "confirm");
        var skip = frame.Options.FirstOrDefault(o => o.Legal.Kind == "alternative");
        // Acknowledging a player's existing picks must never replace the last one.
        bool optionalLoss = frame.MinSelect == 0 &&
            frame.PotionChoice is ForcedChoicePolicy.PotionEffect.Exhaust or ForcedChoicePolicy.PotionEffect.Redraw;
        if (frame.Selected >= frame.MinSelect && confirm != null && (frame.Selected > 0 || frame.MaxSelect == 0)
            && (!optionalLoss || frame.Selected == frame.MaxSelect))
            return (confirm, $"已选 {frame.Selected} 张，确认当前选择。");
        if (frame.Selected >= frame.MaxSelect) return null;
        var options = frame.Options.Where(o => o is { Selected: false, Legal.Kind: "select_card", Hint.Card: not null }).ToArray();
        if (options.Length == 0)
        {
            var sole = frame.Options.Where(o => !o.Selected && o.Legal.Kind is "select_card" or "select_bundle").ToArray();
            if (sole.Length == 1 && frame.MinSelect > frame.Selected) return (sole[0], "当前只有这一项可选。");
            if (frame.Selected >= frame.MinSelect && (confirm ?? skip) is { } done) return (done, "完成当前选择。");
            return null;
        }
        if (RankCombatCards(frame, options) is not { } rated) return null;
        if (frame.MinSelect == 0 && rated.Rating.Score <= 0)
        {
            if ((confirm ?? skip) is { } pass) return (pass, "保留其余手牌更合适。");
            if (optionalLoss) return null;
        }
        return (rated.Option, rated.Rating.Reason);
    }

    // A model can constrain a future choice to a card type. Rank only that subset, while
    // keeping its requested count and explicitly named card instances under model control.
    internal static (ApiCombatOption Option, ForcedChoicePolicy.Rating Rating)? RankCombatCards(
        ApiCombatFrame frame, ApiCombatOption[] options, IReadOnlySet<string>? reserved = null)
    {
        if (options.Length == 0 || frame.ChoiceKey == null ||
            LocalCombatPlayer(frame.Battle) is not { PlayerCombatState: { } state } player) return null;
        bool curses = frame.ChoiceKey.StartsWith("grid:", StringComparison.Ordinal)
            && options.All(o => ForcedChoicePolicy.IsCurse(o.Hint!.Card!.Id.Entry));
        var creature = player.Creature;
        int Power(string id) => creature.Powers.FirstOrDefault(p => p.Id.Entry == id)?.Amount ?? 0;
        int incoming = 0;
        if (!curses && frame.Battle.CurrentSide == CombatSide.Player)
        {
            try { incoming = Math.Max(0, CoopTeam.Incoming(frame, creature) - creature.Block); }
            catch (Exception) { /* A modded intent can require a later phase to render its damage. */ }
        }
        int lowest = frame.Battle.Enemies.Where(e => e.IsAlive && e.IsHittable)
            .Select(e => e.CurrentHp + e.Block).DefaultIfEmpty().Min();
        var situation = new ForcedChoicePolicy.Situation(creature.CurrentHp, incoming,
            curses ? state.MaxEnergy : state.Energy, state.Stars, lowest,
            Power("DISINTEGRATION_POWER"), Power("MIND_ROT_POWER"), Power("SLOTH_POWER"),
            curses ? player.Deck.Cards.Count(c => c.EnergyCost.Canonical <= 1) : 0, player.Deck.Cards.Count);

        string? prompt = frame.PotionChoice switch
        {
            ForcedChoicePolicy.PotionEffect.Exhaust => "TO_EXHAUST",
            ForcedChoicePolicy.PotionEffect.Redraw => "TO_DISCARD",
            _ => frame.PromptKey
        };
        var cards = options.Select(o => ChoiceFacts(o.Hint!.Card!, o.CardId is { } id && reserved?.Contains(id) == true,
            frame.PotionChoice == ForcedChoicePolicy.PotionEffect.Free)).ToArray();
        var rated = ForcedChoicePolicy.Best(cards, situation, prompt, curses, frame.PotionChoice);
        // A type-only suggestion can conflict with every remaining play. Replan
        // before committing an irreversible choice in that case.
        if (cards[rated.Index].Reserved && ForcedChoicePolicy.LosesCard(prompt)) return null;
        string verb = prompt switch
        {
            "TO_EXHAUST" => "消耗", "TO_DISCARD" => "弃掉", "TO_UPGRADE" or "CHOOSE_CARD_UPGRADE_HEADER" => "升级",
            "TO_TRANSFORM" => "变化", "TO_REMOVE" => "移除", _ => "选择"
        };
        var chosen = options[rated.Index];
        return (chosen with { Legal = chosen.Legal with { Label = $"{verb}「{chosen.Hint!.Card!.Title}」" } }, rated.Rating);
    }

    private static ForcedChoicePolicy.Card ChoiceFacts(CardModel card, bool reserved, bool free)
    {
        bool hand = card.Pile?.Type == PileType.Hand;
        int Value(string key) => card.DynamicVars.TryGetValue(key, out var value) ? (int)Math.Clamp(value.BaseValue, 0m, 10000m) : 0;
        int hits = Math.Clamp(Math.Max(Value("Hits"), Math.Max(Value("HitCount"), Value("Repeat"))), 1, 100);
        int cost = card.EnergyCost.CostsX ? 0 : Math.Max(0, card.EnergyCost.GetResolved());
        uint instance = hand && NetCombatCardDb.Instance.TryGetCardId(card, out uint id) ? id
            : unchecked((uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(card));
        bool unplayable = card.Keywords.Contains(CardKeyword.Unplayable);
        if (free)
        {
            // The potion waives both resource costs only after the native pick.
            // Conditional plays (e.g. Grand Finale) still need their prerequisites.
            card.CanPlay(out var reason, out _);
            unplayable |= (reason & ~(UnplayableReason.EnergyCostTooHigh | UnplayableReason.StarCostTooHigh)) != 0;
        }
        return new(card.Id.Entry, card.Type.ToString(), free ? 0 : cost, free ? 0 : Math.Max(0, hand ? card.GetStarCostWithModifiers() : card.CurrentStarCost),
            Math.Max(Value("Damage"), Value("CalculatedDamage")) * hits,
            Math.Max(Value("Block"), Value("CalculatedBlock")), Value("Cards"),
            card.Rarity == CardRarity.Basic, card.IsUpgraded, card.Enchantment != null,
            unplayable, card.ShouldRetainThisTurn,
            Value("DisintegrationPower"), hand && card.IsSlyThisTurn, instance, reserved);
    }
}
