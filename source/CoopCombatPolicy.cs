using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;

namespace SpireAutopilot;

/// <summary>Ranks only actions the current local player can issue. All execution stays in the native queue.</summary>
internal static class CoopCombatPolicy
{
    internal static ApiCombatOption? Pick(ApiCombatFrame frame, int plays)
    {
        if (frame.ChoiceKey != null) return PickChoice(frame);
        if (GameAdapter.LocalCombatPlayer(frame.Battle) is not { } player) return null;
        var end = frame.Options.FirstOrDefault(o => o.Legal.Kind == "end_turn");
        // Stop non-progressing generated-card loops without limiting model plans.
        if (plays >= 64) return end;
        var enemies = frame.Battle.Enemies.Where(c => c.IsAlive && c.IsHittable).ToArray();
        var threats = enemies.ToDictionary(c => c, c => c.Monster?.NextMove?.Intents.OfType<AttackIntent>()
            .Sum(i => i.GetTotalDamage(frame.Battle.PlayerCreatures, c)) ?? 0);
        int incoming = threats.Values.Sum();
        int gap = Math.Max(0, incoming - player.Creature.Block);
        bool lethal = gap >= player.Creature.CurrentHp;

        double Score(ApiCombatOption option)
        {
            var target = option.Hint?.Target;
            if (option.Hint?.PotionSlot is int slot && player.PotionSlots[slot] is { } potion)
            {
                // Spend a potion for a decisive kill or to cover a lethal attack.
                int potionDamage = Value(potion.DynamicVars, "Damage");
                if (target is { IsEnemy: true } && potionDamage >= target.CurrentHp + target.Block &&
                    (lethal || gap > 0 && threats.GetValueOrDefault(target) > 0 && player.PlayerCombatState?.Energy == 0))
                    return 90;
                return lethal && (target == null || target == player.Creature)
                    && (Value(potion.DynamicVars, "Block") > 0 || Value(potion.DynamicVars, "Heal") > 0) ? 85 : -1;
            }
            if (option.Hint?.Card is not { } card) return -1;
            var vars = card.DynamicVars.Clone(card);
            card.UpdateDynamicVarPreview(CardPreviewMode.Normal, target, vars);
            int cost = Math.Max(0, option.Cost ?? 0);
            int hits = Math.Max(1, Math.Max(Value(vars, "HitCount"), Value(vars, "Repeat")));
            int damagePerHit = Math.Max(Value(vars, "Damage"), Value(vars, "CalculatedDamage"));
            int damage = damagePerHit * hits;
            int block = Math.Max(Value(vars, "Block"), Value(vars, "CalculatedBlock"));
            int effective = target is { IsEnemy: true } ? target.CurrentHp + target.Block : 0;
            if (effective > 0 && damage >= effective)
                return 100 + Math.Min(40, threats.GetValueOrDefault(target!)) - cost;
            if (Value(vars, "HpLoss") >= player.Creature.CurrentHp) return -1;

            int need = target is { IsPlayer: true } ? Math.Max(0, incoming - target.Block) : gap;
            double score = Math.Min(need, block) * (lethal ? 5d : 1.9d);
            if (card.Type == CardType.Attack)
            {
                if (card.TargetType == TargetType.AllEnemies) damage *= enemies.Length;
                score += Math.Max(5, damage) + (effective > 0 ? 12d / effective : 0d);
            }
            if (card.Type == CardType.Power) score += frame.Turn <= 2 ? 10 : 5;
            if (Value(vars, "VulnerablePower") > 0 || Value(vars, "WeakPower") > 0) score += 5;
            if (Value(vars, "Cards") > 0 && cost < player.PlayerCombatState?.Energy) score += 4;
            if (card.Type == CardType.Skill && block == 0) score += 3;
            return score <= 0 ? -1 : (score + (cost == 0 ? 4 : 0)) / (1 + cost * .35);
        }

        return frame.Options.Where(o => o.Legal.Kind is "play_card" or "use_potion")
            .Select(o => (Option: o, Score: Score(o))).Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).Select(x => x.Option).FirstOrDefault() ?? end;
    }

    private static int Value(DynamicVarSet vars, string key) => vars.TryGetValue(key, out var value)
        ? (int)Math.Clamp(value.PreviewValue, 0m, 10000m) : 0;

    private static ApiCombatOption? PickChoice(ApiCombatFrame frame)
    {
        var confirm = frame.Options.FirstOrDefault(o => o.Legal.Kind == "confirm");
        if (frame.Selected >= frame.MinSelect && confirm != null) return confirm;
        bool hand = frame.ChoiceKey!.StartsWith("hand:", StringComparison.Ordinal);
        var pick = frame.Options.Where(o => !o.Selected && o.Legal.Kind is "select_card" or "select_bundle")
            .OrderByDescending(o => o.CardType is "Status" or "Curse" ? (hand ? 2 : -1) :
                o.Hint?.Card?.IsUpgraded == true ? (hand ? -1 : 1) : 0)
            .FirstOrDefault();
        return pick ?? confirm ?? frame.Options.FirstOrDefault(o => o.Legal.Kind == "alternative");
    }
}
