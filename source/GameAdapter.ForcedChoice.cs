using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace SpireAutopilot;

public sealed partial class GameAdapter
{
    internal static (ApiCombatOption Option, string Reason)? RecommendForcedChoice(ApiCombatFrame frame)
    {
        if (frame.ChoiceKey == null || LocalCombatPlayer(frame.Battle) is not { PlayerCombatState: { } state } player)
            return null;
        var confirm = frame.Options.FirstOrDefault(o => o.Legal.Kind == "confirm");
        var skip = frame.Options.FirstOrDefault(o => o.Legal.Kind == "alternative");
        // Acknowledging a player's existing picks must never replace the last one.
        if (frame.Selected >= frame.MinSelect && confirm != null && (frame.Selected > 0 || frame.MaxSelect == 0))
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

        var rated = options.Select(o =>
        {
            var card = o.Hint!.Card!;
            return (Option: o, Card: card, Rating: ForcedChoicePolicy.Rate(ChoiceFacts(card), situation, frame.PromptKey, curses));
        }).OrderByDescending(r => r.Rating.Score)
            .ThenBy(r => r.Card.Id.Entry, StringComparer.Ordinal)
            .ThenBy(r => r.Option.CardId, StringComparer.Ordinal).First();
        if (frame.MinSelect == 0 && rated.Rating.Score <= 0 && (confirm ?? skip) is { } pass)
            return (pass, "保留现有手牌更合适。");
        string verb = frame.PromptKey switch
        {
            "TO_EXHAUST" => "消耗", "TO_DISCARD" => "弃掉", "TO_UPGRADE" or "CHOOSE_CARD_UPGRADE_HEADER" => "升级",
            "TO_TRANSFORM" => "变化", "TO_REMOVE" => "移除", _ => "选择"
        };
        var chosen = rated.Option;
        return (chosen with { Legal = chosen.Legal with { Label = $"{verb}「{rated.Card.Title}」" } }, rated.Rating.Reason);
    }

    private static ForcedChoicePolicy.Card ChoiceFacts(CardModel card)
    {
        int Value(string key) => card.DynamicVars.TryGetValue(key, out var value) ? (int)Math.Clamp(value.BaseValue, 0m, 10000m) : 0;
        int hits = Math.Clamp(Math.Max(Value("HitCount"), Value("Repeat")), 1, 100);
        int cost = card.EnergyCost.CostsX ? 0 : Math.Max(0, card.EnergyCost.GetResolved());
        return new(card.Id.Entry, card.Type.ToString(), cost, Math.Max(0, card.CurrentStarCost),
            Math.Max(Value("Damage"), Value("CalculatedDamage")) * hits,
            Math.Max(Value("Block"), Value("CalculatedBlock")), Value("Cards"),
            card.Rarity == CardRarity.Basic, card.IsUpgraded, card.Enchantment != null,
            card.Keywords.Contains(CardKeyword.Unplayable), card.Keywords.Contains(CardKeyword.Retain),
            Value("DisintegrationPower"));
    }
}
