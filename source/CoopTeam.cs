using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rooms;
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
        if (PressurePotion(frame, planned, finishing) is { } intervention) return intervention;
        if (support != null && support.Legal.Kind != "end_turn") return support;
        if (potion != null || support != null) return potion ?? support;
        if (!allyPotion) return planned;
        // A rejected throw must not become an unconditional throw or end a playable turn.
        var safe = frame with { Options = frame.Options.Where(o => o.Legal.Kind != "use_potion").ToArray() };
        var next = CoopCombatPolicy.Pick(safe, 0);
        return CoopSupport.Select(safe, next, next?.Legal.Kind == "end_turn", false) ?? next;
    }

    // Refresh our own clogged hand only. Glowwater exhausts all cards and
    // must never remove another player's combo. Reinspect the new hand live.
    private static ApiCombatOption? PressurePotion(ApiCombatFrame frame, ApiCombatOption? planned, bool finishing)
    {
        if (planned?.Legal.Kind == "use_potion" ||
            GameAdapter.LocalCombatPlayer(frame.Battle) is not { PlayerCombatState: { } state } me ||
            me.PotionSlots.All(p => p == null) || SandpitUrgent(frame, me.Creature)) return null;
        bool hard = frame.Battle.RunState.CurrentRoom?.RoomType is RoomType.Elite or RoomType.Boss;
        int hp = me.Creature.CurrentHp;
        int gap = Incoming(frame, me.Creature) - me.Creature.Block;
        if (!hard && gap < hp && hp * 3 > me.Creature.MaxHp) return null;
        var hand = state.Hand.Cards;
        foreach (var option in frame.Options)
        {
            if (option.Legal.Kind != "use_potion" || option.Hint is not { PotionSlot: int slot } hint ||
                hint.Target != me.Creature || me.PotionSlots[slot] is not { } potion ||
                !CoopPotionSupport.Allowed(frame, option)) continue;
            if (potion.Id.Entry == "GLOWWATER_POTION" && state.Energy > 0 &&
                !me.Creature.HasPower<NoDrawPower>() && state.DrawPile.Cards.Count + state.DiscardPile.Cards.Count >= 4 &&
                hand.All(c => c.Type is CardType.Status or CardType.Curse || c.Rarity == CardRarity.Basic))
            {
                int junk = hand.Count(c => c.Type is CardType.Status or CardType.Curse);
                if (junk >= 2 && junk * 2 >= hand.Count || finishing && gap >= hp) return option;
            }
            if (!hard || frame.Turn > 3 || finishing) continue;
            if (potion.Id.Entry is "MAZALETHS_GIFT" or "STRENGTH_POTION" or "FYSH_OIL" &&
                state.AllCards.Count(c => c.Type == CardType.Attack) >= 4) return option;
            if (potion.Id.Entry == "DEXTERITY_POTION" && state.AllCards.Count(c => c.GainsBlock) >= 3) return option;
        }
        return null;
    }

    private static bool SandpitUrgent(ApiCombatFrame frame, Creature me) =>
        CoopTactics.Sandpit(frame, me) is { Amount: <= 2 };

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
        int raw = DamageBeforeSlippery(frame, card, target, out int hits);
        int layers = target.GetPowerAmount<SlipperyPower>();
        return CoopTurnSearch.ThroughSlippery(raw, hits, target.Block, ref layers);
    }

    internal static int DamageBeforeSlippery(ApiCombatFrame frame, MegaCrit.Sts2.Core.Models.CardModel card, Creature target, out int hits)
    {
        var vars = card.DynamicVars.Clone(card);
        card.UpdateDynamicVarPreview(CardPreviewMode.Normal, target, vars);
        int Read(string key) => vars.TryGetValue(key, out var v) ? (int)Math.Clamp(v.PreviewValue, 0m, 10000m) : 0;
        int repeat = CoopCardOrder.HitCount(frame, card, target, vars);
        int copies = Hook.ModifyCardPlayCount(frame.Battle, card, 1 + card.GetEnchantedReplayCount(), target, out _);
        hits = repeat * Math.Clamp(copies, 0, 100);
        // Targeted native previews already apply the first layer. Rebuild the
        // damage before HP-loss hooks so subsequent hits can break through.
        if (target.HasPower<SlipperyPower>() && vars.TryGetValue("Damage", out var raw) &&
            raw is MegaCrit.Sts2.Core.Localization.DynamicVars.DamageVar damage && !vars.TryGetValue("CalculatedDamage", out _))
        {
            decimal perHit = Hook.ModifyDamage(frame.Battle.RunState, frame.Battle, target, card.Owner.Creature,
                damage.BaseValue, damage.Props, card, null, ModifyDamageHookType.All, CardPreviewMode.Normal, out _);
            return (int)Math.Clamp(perHit, 0, 10000) * hits;
        }
        return Math.Max(Read("OstyDamage"), Math.Max(Read("Damage"), Read("CalculatedDamage"))) * hits;
    }

    internal static int EndDamage(ApiCombatFrame frame, Creature target, decimal amount,
        ValueProp props, MegaCrit.Sts2.Core.Models.CardModel? card = null, Creature? dealer = null)
    {
        decimal damage = Hook.ModifyDamage(frame.Battle.RunState, frame.Battle, target,
            dealer ?? card?.Owner.Creature, amount, props, card, null, ModifyDamageHookType.All, CardPreviewMode.None, out _);
        return (int)Math.Clamp(damage, 0, 100000);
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
            total += intent.DamageCalc == null || intent is not (SingleAttackIntent or MultiAttackIntent)
                ? Math.Max(0, intent.GetTotalDamage(frame.Battle.PlayerCreatures, enemy))
                : (long)DamagePerHit(frame, enemy, target, intent, 1) * Math.Max(0, intent.Repeats);
        return (int)Math.Min(int.MaxValue, total);
    }

    internal static int DamagePerHit(ApiCombatFrame frame, Creature enemy, Creature target, AttackIntent intent, int repeats)
    {
        if (intent.DamageCalc == null || intent is not (SingleAttackIntent or MultiAttackIntent))
            return Math.Max(0, intent.GetTotalDamage(frame.Battle.PlayerCreatures, enemy)) / repeats;
        decimal damage = Hook.ModifyDamage(frame.Battle.RunState, frame.Battle, target, enemy,
            intent.DamageCalc(), ValueProp.Move, null, null, ModifyDamageHookType.All, CardPreviewMode.None, out _);
        return (int)Math.Clamp(damage, 0, 1_000_000);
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
            foreach (var power in actor.Powers)
            {
                hash.Add(power.Id);
                hash.Add(power.Amount);
                hash.Add(power.Applier?.CombatId);
                if (power is SandpitPower pit) hash.Add(pit.Target?.CombatId);
                if (power is WitheringPresencePower wither) hash.Add(wither.Target?.CombatId);
                if (power is SlothPower or InsatiableDominionPower or WitheringPresencePower) hash.Add(power.DisplayAmount);
            }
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
                hash.Add(card.Affliction);
                if (card.Id.Entry == "WITHER") hash.Add(card.DynamicVars.Damage.BaseValue);
            }
        }
        foreach (var option in frame.Options) { hash.Add(option.Legal.Id); hash.Add(option.Cost); hash.Add(option.Selected); }
        return hash.ToHashCode();
    }
}
