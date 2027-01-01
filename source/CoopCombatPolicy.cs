using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models.Powers;

namespace SpireAutopilot;

/// <summary>Ranks only actions the current local player can issue. All execution stays in the native queue.</summary>
internal static class CoopCombatPolicy
{
    internal static ApiCombatOption? Pick(ApiCombatFrame frame, int plays)
    {
        if (frame.ChoiceKey != null) return PickChoice(frame);
        if (frame.Actor is not { PlayerCombatState: { } state } player) return null;
        var end = frame.Options.FirstOrDefault(o => o.Legal.Kind == "end_turn");
        // Stop non-progressing generated-card loops without limiting model plans.
        if (plays >= 64) return end;
        var enemies = frame.Battle.Enemies.Where(c => c.IsAlive && c.IsHittable).ToArray();
        var threats = enemies.ToDictionary(c => c, c => CoopTeam.Threat(frame, c, player.Creature));
        int incoming = threats.Values.Sum();
        int gap = Math.Max(0, incoming - player.Creature.Block);
        bool lethal = gap >= player.Creature.CurrentHp;
        var defense = CoopEndTurn.EmergencyDefense(frame, player);
        bool canDraw = !player.Creature.HasPower<NoDrawPower>() &&
            (state.DrawPile.Cards.Count > 0 || state.DiscardPile.Cards.Count > 0);
        bool canFinish = frame.Battle.Enemies.All(e => !e.IsAlive || e.IsHittable && !CoopEndTurn.NextPhase(e));
        var slam = frame.Options.FirstOrDefault(o => o.Legal.Kind == "play_card" && o.Hint?.Card?.Id.Entry == "BODY_SLAM");

        double Score(ApiCombatOption option)
        {
            var target = option.Hint?.Target;
            CoopTurnSearch.Outcome after = default;
            bool projected = defense != null && defense.ByFirst.TryGetValue(option.Legal.Id, out after);
            int prevented = projected ? Math.Max(0, defense!.Start.Loss - after.Loss) : 0;
            bool rescue = projected && after.Deaths < defense!.Start.Deaths;
            if (option.Hint?.PotionSlot is int slot && player.PotionSlots[slot] is { } potion)
            {
                if (projected) return rescue ? 140 + Math.Min(20, prevented) : -1;
                // Spend a potion for a decisive kill or to cover a lethal attack.
                int potionDamage = Value(potion.DynamicVars, "Damage");
                if (target is { IsEnemy: true } && potionDamage >= target.CurrentHp + target.Block &&
                    (lethal || gap > 0 && threats.GetValueOrDefault(target) > 0 && player.PlayerCombatState?.Energy == 0))
                    return 90;
                return lethal && (target == null || target == player.Creature)
                    && (Value(potion.DynamicVars, "Block") > 0 || Value(potion.DynamicVars, "Heal") > 0) ? 85 : -1;
            }
            if (option.Hint?.Card is not { } card || CoopPotionSupport.BlockedDraw(card)) return -1;
            var vars = card.DynamicVars.Clone(card);
            card.UpdateDynamicVarPreview(CardPreviewMode.Normal, target, vars);
            int cost = Math.Max(0, option.Cost ?? 0);
            int block = CoopEndTurn.Shield(card, target, out var recipient);
            if (card.Id.Entry != "BECKON" && Value(vars, "HpLoss") >= player.Creature.CurrentHp) return -1;
            if (projected && after.Deaths > defense!.Start.Deaths) return -1;

            int need = recipient == player.Creature ? gap : Math.Max(0, CoopTeam.Incoming(frame, recipient) - recipient.Block);
            double score = projected ? prevented * (defense!.Start.Residual > after.Residual ? 5.2d : 3.6d)
                : Math.Min(need, block) * (lethal ? 5d : 1.9d);
            if (block > 0 && slam != null && cost + (slam.Cost ?? 0) <= state.Energy &&
                recipient == player.Creature && card.Id.Entry != "SURVIVOR")
                score += block;
            if (card.Type == CardType.Attack)
            {
                int damage = 0, kills = 0, removedThreat = 0;
                foreach (var enemy in enemies)
                {
                    if (target is { IsEnemy: true } && target != enemy) continue;
                    int dealt = CoopTeam.Damage(frame, card, enemy);
                    int hp = enemy.CurrentHp + enemy.Block;
                    damage += Math.Min(hp, dealt);
                    if (dealt < hp) continue;
                    kills++;
                    removedThreat += threats.GetValueOrDefault(enemy);
                }
                bool area = card.TargetType == TargetType.AllEnemies;
                if (!area && target is not { IsEnemy: true } && enemies.Length > 1)
                {
                    damage /= enemies.Length;
                    kills = 0; // A random target is not a guaranteed kill.
                }
                if (kills > 0 && kills == enemies.Length && canFinish) return 250 - cost;
                if (kills > 0 && !rescue)
                    score += 10 + Math.Min(40, 3.6 * removedThreat);
                // Zero hits (Finisher, Barrage) and zero damage (Body Slam)
                // earn no attack credit. Keep actual block/draw/debuff utility.
                score += damage;
            }
            if (rescue) return 170 + Math.Min(20, prevented) - cost;
            if (card.Type == CardType.Power) score += frame.Turn <= 2 ? 10 : 5;
            if (Value(vars, "VulnerablePower") > 0 || Value(vars, "WeakPower") > 0) score += 5;
            if (canDraw && cost < state.Energy && DrawsNow(card.Id.Entry)) score += 4;
            if (card.Type == CardType.Skill && !card.GainsBlock && card.Id.Entry != "COMPACT") score += 3;
            return score <= 0 ? -1 : Math.Min(130, (score + (cost == 0 ? 4 : 0)) / (1 + cost * .35));
        }

        return frame.Options.Where(o => o.Legal.Kind is "play_card" or "use_potion")
            .Select(o => (Option: o, Score: Score(o))).Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).Select(x => x.Option).FirstOrDefault() ?? end;
    }

    private static int Value(DynamicVarSet vars, string key) => vars.TryGetValue(key, out var value)
        ? (int)Math.Clamp(value.PreviewValue, 0m, 10000m) : 0;

    // "Cards" can also count generated, discarded or exhausted cards. Some
    // one-card draws (Dagger Throw, Escape Plan) have no Cards variable at all.
    private static bool DrawsNow(string name) => name is "SHRUG_IT_OFF" or "BACKFLIP" or "POMMEL_STRIKE"
        or "FLASH_OF_STEEL" or "FINESSE" or "SWEEPING_BEAM" or "SOUL" or "SKIM" or "ADRENALINE"
        or "OFFERING" or "SPOILS_OF_BATTLE" or "COOLHEADED" or "MASTER_OF_STRATEGY" or "BATTLE_TRANCE"
        or "ACROBATICS" or "PREPARED" or "DAGGER_THROW" or "ESCAPE_PLAN" or "BURNING_PACT";

    private static ApiCombatOption? PickChoice(ApiCombatFrame frame)
    {
        if (CoopEndTurn.PickDiscard(frame) is { } discard) return discard;
        if (GameAdapter.RecommendForcedChoice(frame) is { } choice) return choice.Option;
        // Bundles have no individual CardModel. Leave incomplete card prompts to the next capture.
        return frame.Options.FirstOrDefault(o => !o.Selected && o.Legal.Kind == "select_bundle");
    }
}
