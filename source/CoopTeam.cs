using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireAutopilot;

// The native intent label always uses LocalContext.GetMe, even if supplied with an
// ally as its only target. Replay the same damage hooks with the actual recipient.
internal static class CoopTeam
{
    internal static ApiCombatOption? Select(ApiCombatFrame frame, ApiCombatOption? planned, bool advisor)
    {
        if (frame.ChoiceKey != null || frame.Battle.Players.Count < 2) return planned;
        if (planned?.Legal.Kind == "use_potion" && !CoopPotionSupport.Allowed(frame, planned))
        {
            frame = frame with { Options = frame.Options.Where(o => o.Legal.Kind != "use_potion" ||
                CoopPotionSupport.Allowed(frame, o)).ToArray() };
            planned = CoopCombatPolicy.Pick(frame, 0);
        }
        var focus = Focus(frame, planned);
        if (focus != null) return focus;
        bool allyPotion = planned != null && CoopPotionSupport.IsAllyPotion(frame, planned);
        bool finishing = planned == null || planned.Legal.Kind == "end_turn";
        var support = CoopSupport.SelectWithPriority(frame, planned, finishing, advisor, out bool saves);
        if (saves) return support;
        var potion = CoopPotionSupport.PickWithPriority(frame, planned, finishing || support?.Legal.Kind == "end_turn", out bool rescue);
        if (rescue) return potion;
        if (support != null && support.Legal.Kind != "end_turn") return support;
        if (potion != null || support != null) return potion ?? support;
        if (!allyPotion) return planned;
        // A rejected throw must not become an unconditional throw or end a playable turn.
        var safe = frame with { Options = frame.Options.Where(o => o.Legal.Kind != "use_potion").ToArray() };
        var next = CoopCombatPolicy.Pick(safe, 0);
        return CoopSupport.Select(safe, next, next?.Legal.Kind == "end_turn", false) ?? next;
    }

    // Compare only legal targets of the same attack. A tag placed by this player
    // belongs to their teammates. Reading the preview keeps one-shot tags intact.
    private static ApiCombatOption? Focus(ApiCombatFrame frame, ApiCombatOption? planned)
    {
        bool finishing = planned == null || planned.Legal.Kind == "end_turn";
        if (!finishing && planned?.Hint?.Card is not { Type: CardType.Attack, TargetType: TargetType.AnyEnemy })
            return null;
        if (GameAdapter.LocalCombatPlayer(frame.Battle) is not { } me) return null;
        bool Marked(Creature enemy) => enemy.Powers.Any(p => p.Applier != me.Creature &&
            p.Amount > 0 && p is FlankingPower or KnockdownPower or TagTeamPower);
        if (!frame.Battle.Enemies.Any(e => e.IsAlive && e.IsHittable && Marked(e))) return null;

        if (!finishing && planned?.Hint?.Target is { } original &&
            Damage(frame, planned.Hint.Card!, original) >= original.CurrentHp + original.Block) return planned;
        int best = int.MinValue;
        ApiCombatOption? pick = null;
        foreach (var option in frame.Options)
        {
            if (option.Legal.Kind != "play_card" || option.Hint is not
                { Card: { Type: CardType.Attack, TargetType: TargetType.AnyEnemy } card,
                  Target: { IsAlive: true, IsEnemy: true, IsHittable: true } target } ||
                card.Owner != me || !finishing && card != planned?.Hint?.Card || !Marked(target)) continue;
            if (Damage(frame, card, target) < target.CurrentHp + target.Block) continue;
            int saved = frame.Battle.Players.Where(p => p.Creature.IsAlive)
                .Sum(p => Math.Min(Threat(frame, target, p.Creature), Math.Max(0, Incoming(frame, p.Creature) - p.Creature.Block)));
            int score = 10 * saved - Math.Max(0, option.Cost ?? 0);
            if (score <= best) continue;
            pick = option;
            best = score;
        }
        return pick;
    }

    internal static int Damage(ApiCombatFrame frame, MegaCrit.Sts2.Core.Models.CardModel card, Creature target)
    {
        var vars = card.DynamicVars.Clone(card);
        card.UpdateDynamicVarPreview(CardPreviewMode.Normal, target, vars);
        int Read(string key) => vars.TryGetValue(key, out var v) ? (int)Math.Clamp(v.PreviewValue, 0m, 10000m) : 0;
        int hits = Math.Clamp(Math.Max(Read("HitCount"), Read("Repeat")), 1, 100);
        int copies = Hook.ModifyCardPlayCount(frame.Battle, card, 1 + card.GetEnchantedReplayCount(), target, out _);
        return Math.Max(Read("Damage"), Read("CalculatedDamage")) * hits * Math.Clamp(copies, 0, 100);
    }

    internal static int Incoming(ApiCombatFrame frame, Creature target)
    {
        if (!target.IsAlive) return 0;
        if (frame.IncomingByTarget.TryGetValue(target, out int value)) return value;
        long sum = 0;
        foreach (var enemy in frame.Battle.Enemies)
            sum += Threat(frame, enemy, target);
        return frame.IncomingByTarget[target] = (int)Math.Min(int.MaxValue, sum);
    }

    internal static int Threat(ApiCombatFrame frame, Creature enemy, Creature target)
    {
        if (!enemy.IsAlive || enemy.Monster?.NextMove is not { } move) return 0;
        long total = 0;
        foreach (var intent in move.Intents.OfType<AttackIntent>())
        {
            if (intent.DamageCalc == null || intent is not (SingleAttackIntent or MultiAttackIntent))
            {
                total += Math.Max(0, intent.GetTotalDamage(frame.Battle.PlayerCreatures, enemy));
                continue;
            }
            decimal damage = Hook.ModifyDamage(frame.Battle.RunState, frame.Battle, target, enemy,
                intent.DamageCalc(), ValueProp.Move, null, null, ModifyDamageHookType.All, CardPreviewMode.None, out _);
            total += (long)Math.Clamp(damage, 0, int.MaxValue) * Math.Max(0, intent.Repeats);
        }
        return (int)Math.Min(int.MaxValue, total);
    }

    internal static int Stamp(ApiCombatFrame frame)
    {
        var hash = new HashCode();
        hash.Add(frame.Turn);
        if (frame.ChoiceKey != null) hash.Add(frame.ChoiceStamp());
        foreach (var actor in frame.Battle.Creatures)
        {
            hash.Add(actor.CombatId);
            hash.Add(actor.CurrentHp);
            hash.Add(actor.Block);
            hash.Add(actor.Monster?.NextMove);
            foreach (var power in actor.Powers) { hash.Add(power.Id); hash.Add(power.Amount); hash.Add(power.Applier?.CombatId); }
        }
        foreach (var player in frame.Battle.Players)
        {
            hash.Add(player.NetId);
            hash.Add(CombatManager.Instance.IsPlayerReadyToEndTurn(player));
            foreach (var potion in player.PotionSlots) { hash.Add(potion); hash.Add(potion?.IsQueued); }
            if (player.PlayerCombatState is not { } pcs) continue;
            hash.Add(pcs.Energy);
            hash.Add(pcs.Stars);
            hash.Add(pcs.Phase);
            hash.Add(pcs.DrawPile.Cards.Count);
            hash.Add(pcs.DiscardPile.Cards.Count);
            hash.Add(pcs.ExhaustPile.Cards.Count);
            foreach (var card in pcs.Hand.Cards)
            {
                hash.Add(card);
                hash.Add(card.CurrentUpgradeLevel);
                hash.Add(card.EnergyCost.GetAmountToSpend());
            }
        }
        foreach (var option in frame.Options) { hash.Add(option.Legal.Id); hash.Add(option.Cost); hash.Add(option.Selected); }
        return hash.ToHashCode();
    }
}
