using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using static SpireAutopilot.CoopTurnSearch;

namespace SpireAutopilot;

// All live hooks and history reads stay here on the main thread. The worker
// receives values, never CardModels or callbacks into the game.
internal static class CoopCardOrder
{
    private static Scale Measure(string name) => name switch
    {
        "BODY_SLAM" or "DEMONIC_SHIELD" => Scale.Block, "MIMIC" => Scale.AllyBlock,
        "FINISHER" => Scale.Attacks, "LUNAR_BLAST" => Scale.Skills,
        "HELIX_DRILL" => Scale.Energy, "RADIATE" => Scale.Stars,
        "FLECHETTES" => Scale.HandSkills, "FIEND_FIRE" => Scale.Hand,
        "PRECISE_CUT" => Scale.ThinHand, "GOLD_AXE" => Scale.Played,
        "STACK" => Scale.Discard, "ASHEN_STRIKE" => Scale.Exhaust, "SOUL_STORM" => Scale.Souls,
        "PULL_FROM_BELOW" => Scale.Ethereal, "DEATH_MARCH" or "MURDER" => Scale.Drawn,
        "MIND_BLAST" => Scale.DrawPile, "BARRAGE" => Scale.Orbs, "RATTLE" => Scale.OstyHits,
        "UNLEASH" or "PROTECTOR" => Scale.OstyHp, "TEAR_ASUNDER" => Scale.Injuries, "SPITE" => Scale.Spite,
        "PACTS_END" => Scale.Pact, "ECHOING_SLASH" => Scale.Echo, "DEATHS_DOOR" => Scale.Door,
        "FLATTEN" => Scale.Flatten, "WAH_BLAST" => Scale.Wah, "FTL" => Scale.Ftl,
        "CHO_LIMBS" => Scale.ChoLimbs,
        "WHIRLWIND" or "SKEWER" or "ERADICATE" or "HEAVENLY_DRILL" or "REPEAT_SHOT" or "VOLLEY" => Scale.EnergyX,
        "STARDUST" => Scale.StarX,
        "BULLY" => Scale.Vulnerable, "REND" => Scale.Debuffs, "DISMANTLE" => Scale.Dismantle,
        "TIMES_UP" => Scale.Doom, "MIRAGE" => Scale.Poison, "CLAW" => Scale.Claw, "MAUL" => Scale.Maul,
        "SOVEREIGN_BLADE" => Scale.Blade, "BEAT_INTO_SHAPE" => Scale.Beat,
        "SUPERMASSIVE" => Scale.Generated, "EVIL_EYE" => Scale.EvilEye, "FORGOTTEN_RITUAL" => Scale.Ritual,
        "PINPOINT" => Scale.Pinpoint, "BANSHEES_CRY" => Scale.Banshee,
        "RHYTHM_STRIKE" or "MELODIC_SHOT" => Scale.Melody, "HARMONIC_SHIELD" => Scale.Harmony,
        "CODA" => Scale.Coda, _ => Scale.None
    };

    internal static bool Relevant(ApiCombatFrame frame) =>
        GameAdapter.LocalCombatPlayer(frame.Battle)?.PlayerCombatState?.Hand.Cards.Any(c =>
            Measure(c.Id.Entry) != Scale.None || c.Id.Entry is "ENTRENCH" or "GANG_UP" or "STOMP") == true;

    internal static int HitCount(ApiCombatFrame frame, CardModel card, Creature target, DynamicVarSet vars)
    {
        if (Measure(card.Id.Entry) is Scale.EnergyX or Scale.StarX)
        {
            int resources = card.HasStarCostX ? card.Owner.PlayerCombatState!.Stars : card.Owner.PlayerCombatState!.Energy;
            int n = Math.Clamp(Hook.ModifyXValue(frame.Battle, card, resources), 0, 1000);
            return card.Id.Entry == "HEAVENLY_DRILL" && n >= vars.Energy.IntValue ? n * 2 : n;
        }
        if (card.Id.Entry == "PACTS_END")
            return card.Owner.PlayerCombatState!.ExhaustPile.Cards.Count >= vars.Cards.IntValue ? 1 : 0;
        if (card.Id.Entry == "WAH_BLAST")
            return MelodyCmd.HasChoMelody(card.Owner) || MelodyCmd.HasKiMelody(card.Owner) ? 2 : 1;
        if (vars.TryGetValue("CalculatedHits", out var hits))
            return (int)Math.Clamp(hits.PreviewValue, 0, 1000);
        if (card.Id.Entry == "DISMANTLE" && !target.HasPower<VulnerablePower>() ||
            card.Id.Entry == "SPITE" && !CombatManager.Instance.History.Entries.OfType<DamageReceivedEntry>()
                .Any(e => e.HappenedThisTurn(frame.Battle) && e.Receiver == card.Owner.Creature && e.Result.UnblockedDamage > 0))
            return 1;
        int Read(string key) => vars.TryGetValue(key, out var v) ? (int)Math.Clamp(v.PreviewValue, 0, 100) : 0;
        return Math.Max(1, Math.Max(Read("HitCount"), Read("Repeat")));
    }

    internal static bool Discount(string name) => name is "STOMP" or "PINPOINT" or "BANSHEES_CRY" or "CODA" or "FLATTEN" or "CHO_LIMBS";

    internal static bool EnergyX(string name) => Measure(name) == Scale.EnergyX;

    // A zero-hit attack can still power relics, trigger a play effect or make
    // another card affordable. Only veto an isolated, plain, spent attack.
    internal static bool EmptyAttackOnly(ApiCombatFrame frame, Plan plan, ApiCombatOption move)
    {
        if (plan.First != null || plan.EmptyMoves?.Contains(move.Legal.Id) != true ||
            move.Hint?.Card is not { Enchantment: null, Affliction: null } card ||
            card.Id.Entry is not ("BODY_SLAM" or "FINISHER" or "PACTS_END" or "LUNAR_BLAST" or
                "HELIX_DRILL" or "RADIATE" or "BARRAGE" or "FLECHETTES")) return false;
        var owner = card.Owner;
        return owner.Creature.Powers.Count == 0 && owner.Relics.All(r => r.IsMelted || r.IsUsedUp ||
            r.Id.Entry is "BURNING_BLOOD" or "RING_OF_THE_SNAKE" or "CRACKED_CORE" or "DIVINE_RIGHT")
            && owner.PlayerCombatState!.Hand.Cards.All(c => c == card || c.Keywords.Contains(CardKeyword.Unplayable))
            && frame.Battle.Enemies.All(e => !e.IsAlive || e.Powers.Count == 0);
    }

    internal static Move? Setup(CardModel card, Move move, Creature? target, int enemy, int debuffable)
    {
        var vars = card.DynamicVars;
        var body = card.Owner.Creature;
        string name = card.Id.Entry;
        return name switch
        {
            "ENTRENCH" => move with { DoubleBlock = true },
            "STACK" or "MIRAGE" => move with { Block = CoopSupport.Shield(card, body, body) },
            "BODYGUARD" or "AFTERLIFE" or "REANIMATE" => move with { Summon = vars.Summon.IntValue },
            "VENERATE" or "SPOILS_OF_BATTLE" or "REFINE_BLADE" or "ZAP" or "DARKNESS" or "COOLHEADED" or "SOUL" or
            "SKIM" or "MASTER_OF_STRATEGY" or "BATTLE_TRANCE" or "BLADE_DANCE" => move,
            "FORGOTTEN_RITUAL" or "ADRENALINE" or "BLOODLETTING" or "OFFERING" or "TURBO"
                when !body.HasPower<NoEnergyGainPower>() => move with
                {
                    GainEnergy = vars.Energy.IntValue,
                    HpCost = vars.TryGetValue("HpLoss", out var hp) ? hp.IntValue : 0
                },
            "DEADLY_POISON" or "NO_ESCAPE" when enemy >= 0 && (debuffable & 1 << enemy) != 0 => move,
            "SHOCKWAVE" => move with { Weaken = debuffable, Expose = debuffable },
            "DEATHBRINGER" => move with { Weaken = debuffable },
            _ => null
        };
    }

    private static bool Continues(string name, Scale scale) =>
        scale is not (Scale.None or Scale.Hand) || name is "GANG_UP" or "SHRUG_IT_OFF" or "POMMEL_STRIKE"
            or "BACKFLIP" or "FLASH_OF_STEEL" or "SWEEPING_BEAM" or "FINESSE" or "UPPERCUT"
            or "SOLAR_STRIKE" or "GATHER_LIGHT" or "SHINING_STRIKE" or "BALL_LIGHTNING" or "COLD_SNAP"
            or "GLACIER" or "BULWARK" or "WROUGHT_IN_WAR" or "NEGATIVE_PULSE" or "POISONED_STAB"
            or "IMPERVIOUS" or "LEAP" or "AUTO_SHIELDS" or "GOOD_INSTINCTS" or "STEAM_BARRIER"
            or "POKE" or "SNAP" or "HIGH_FIVE" or "BLIGHT_STRIKE";

    internal static Move Describe(ApiCombatFrame frame, Move m, CardModel card, Creature? target, Creature[] foes,
        int debuffable, int plays, int copyFrom = 0)
    {
        string name = card.Id.Entry;
        var vars = card.DynamicVars;
        var kind = Measure(name);
        int Read(string key) => vars.TryGetValue(key, out var v) ? v.IntValue : 0;
        int idx = Array.IndexOf(foes, target);
        int mask = idx >= 0 ? 1 << idx : 0;
        if (card.TargetType == TargetType.AllEnemies || card.TargetType == TargetType.RandomEnemy && foes.Length == 1)
            for (int i = 0; i < foes.Length; i++) if (foes[i].IsHittable) mask |= 1 << i;
        int enemy = idx >= 0 ? idx : Array.FindIndex(foes, f => f.IsHittable);
        int perHit = 0, repeats = 1, bonus = 0;
        int[]? targetHits = null;
        bool osty = card.Tags.Contains(CardTag.OstyAttack);
        decimal start = m.Block, step = 1;
        if (m.IsAttack && enemy >= 0 && kind != Scale.None)
        {
            var foe = foes[enemy];
            var preview = vars.Clone(card);
            card.UpdateDynamicVarPreview(CardPreviewMode.Normal, foe, preview);
            repeats = HitCount(frame, card, foe, preview);
            int Preview(string key) => preview.TryGetValue(key, out var v) ? (int)Math.Clamp(v.PreviewValue, 0, 10000) : 0;
            perHit = Math.Max(Preview("OstyDamage"), Math.Max(Preview("Damage"), Preview("CalculatedDamage")));
            if (card.TargetType == TargetType.AllEnemies && (kind is Scale.Stars or Scale.Wah or Scale.Pact or Scale.Ethereal or Scale.Injuries or Scale.EnergyX))
            {
                targetHits = new int[foes.Length];
                for (int i = 0; i < foes.Length; i++)
                {
                    if ((mask & 1 << i) == 0) continue;
                    targetHits[i] = (int)Math.Clamp(Hook.ModifyDamage(frame.Battle.RunState, frame.Battle, foes[i],
                        osty ? card.Owner.Osty : card.Owner.Creature, vars.Damage.BaseValue, vars.Damage.Props,
                        card, null, ModifyDamageHookType.All, CardPreviewMode.Normal, out _), 0, 10000);
                }
            }
            start = perHit;
            if (vars.TryGetValue("CalculatedDamage", out var calc) && calc is CalculatedDamageVar damage)
            {
                decimal raw = damage.Calculate(foe);
                decimal Modify(decimal value) => Hook.ModifyDamage(frame.Battle.RunState, frame.Battle, foe,
                    damage.IsFromOsty ? card.Owner.Osty : card.Owner.Creature, value, damage.Props, card,
                    null, ModifyDamageHookType.All, CardPreviewMode.Normal, out _);
                start = Modify(raw);
                step = (Modify(raw + 32) - start) / 32 * vars.ExtraDamage.BaseValue;
            }
            else if (kind is Scale.Claw or Scale.Maul or Scale.Blade)
            {
                decimal Modify(decimal value) => Hook.ModifyDamage(frame.Battle.RunState, frame.Battle, foe,
                    card.Owner.Creature, value, vars.Damage.Props, card, null, ModifyDamageHookType.All,
                    CardPreviewMode.Normal, out _);
                start = Modify(vars.Damage.BaseValue);
                step = (Modify(vars.Damage.BaseValue + 32) - start) / 32;
            }
            bonus = kind switch
            {
                Scale.Dismantle or Scale.Spite => Math.Max(0, Read("HitCount") - repeats),
                Scale.Claw or Scale.Maul => Read("Increase") * plays,
                Scale.Beat => Read("CalculationExtra"), Scale.Banshee => Read("Energy"),
                Scale.Pact => Math.Max(0, Read("Cards") - card.Owner.PlayerCombatState!.ExhaustPile.Cards.Count),
                Scale.EnergyX or Scale.StarX => Hook.ModifyXValue(frame.Battle, card, 0),
                Scale.Ftl => Math.Max(0, Read("PlayMax") - CombatManager.Instance.History.CardPlaysFinished
                    .Count(e => e.HappenedThisTurn(frame.Battle) && e.CardPlay.Player == card.Owner)),
                _ => 0
            };
        }
        if (kind is Scale.Discard or Scale.Poison or Scale.AllyBlock || name == "DEMONIC_SHIELD")
        {
            var recipient = name == "DEMONIC_SHIELD" ? target! : card.Owner.Creature;
            var calc = vars.CalculatedBlock;
            decimal raw = calc.Calculate(target);
            decimal Modify(decimal value) => Hook.ModifyBlock(frame.Battle, recipient, value, calc.Props, card, null, out _);
            start = Modify(raw);
            step = (Modify(raw + 32) - start) / 32 * vars.CalculationExtra.BaseValue;
        }
        if (kind is Scale.EvilEye or Scale.Ritual)
        {
            bool active = CombatManager.Instance.History.Entries.OfType<CardExhaustedEntry>()
                .Any(e => e.HappenedThisTurn(frame.Battle) && e.Actor == card.Owner.Creature);
            if (kind == Scale.EvilEye)
            {
                if (active) m = m with { Block = m.Block * 2 };
                else bonus = m.Block;
            }
            else bonus = active ? 1 : 0;
        }
        if (kind == Scale.ChoLimbs) m = m with { Block = m.Block * 2 };
        if (kind == Scale.Door)
        {
            int extra = m.Block * Read("Repeat");
            if (CombatManager.Instance.History.Entries.OfType<PowerReceivedEntry>().Any(e =>
                e.HappenedThisTurn(frame.Battle) && e.Power is DoomPower && e.Applier == card.Owner.Creature))
                m = m with { Block = m.Block + extra };
            else bonus = extra;
        }
        if (kind == Scale.Harmony)
        {
            bonus = m.Block;
            m = m with { Block = m.Block * (1 + MelodyCmd.MelodyCount(card.Owner)) };
        }
        int forge = Read("Forge");
        if (kind == Scale.Beat && vars["CalculatedForge"] is CalculatedVar f) forge = (int)f.Calculate(target);
        int doom = name == "NO_ESCAPE" && vars["CalculatedDoom"] is CalculatedVar d
            ? (int)d.Calculate(target) : name is "NEGATIVE_PULSE" or "DEATHBRINGER" ? Read("DoomPower") : 0;
        int poison = name is "DEADLY_POISON" or "POISONED_STAB" ? Read("PoisonPower") : 0;
        if (poison > 0 || doom > 0 || name == "BLIGHT_STRIKE") mask &= debuffable;
        int melody = 0;
        if (card.Tags.Contains(CardTag.Wah) && !MelodyCmd.HasWahMelody(card.Owner)) melody |= 1;
        if (card.Tags.Contains(CardTag.Cho) && !MelodyCmd.HasChoMelody(card.Owner)) melody |= 2;
        if (card.Tags.Contains(CardTag.Ki) && !MelodyCmd.HasKiMelody(card.Owner)) melody |= 4;
        int draw = name is "SHRUG_IT_OFF" or "BACKFLIP" or "POMMEL_STRIKE" or "FLASH_OF_STEEL" or "FINESSE"
            or "SWEEPING_BEAM" or "SOUL" or "SKIM" or "ADRENALINE" or "OFFERING" or "SPOILS_OF_BATTLE"
            or "COOLHEADED" or "MASTER_OF_STRATEGY" or "BATTLE_TRANCE" ? Read("Cards") : 0;
        int channel = name switch
        {
            "ZAP" or "DARKNESS" or "COOLHEADED" or "BALL_LIGHTNING" or "COLD_SNAP" => 1,
            "GLACIER" => 2, _ => 0
        };
        int stars = name is "SOLAR_STRIKE" or "GATHER_LIGHT" or "VENERATE" or "SHINING_STRIKE" ? Read("Stars") : 0;
        int expose = m.Expose == 0 ? 0 : Math.Max(1, Math.Max(Read("VulnerablePower"), Read("Power")));
        var order = new Order(kind, mask, perHit, repeats, start, step, bonus,
            card.Keywords.Contains(CardKeyword.Exhaust), card.Keywords.Contains(CardKeyword.Ethereal),
            card.Type == CardType.Power, osty, kind == Scale.Ftl ? Read("Cards") : draw * plays, channel * plays, forge * plays,
            expose * plays, doom * plays, poison * plays, name == "BLADE_DANCE" ? Read("Cards") * plays : 0,
            melody, copyFrom, name == "SOUL", targetHits, name == "BLIGHT_STRIKE",
            name == "HEAVENLY_DRILL" ? Read("Energy") : 0);
        return m with
        {
            Order = order, Plays = plays, Skill = card.Type == CardType.Skill,
            GainStars = m.GainStars + stars * plays,
            Terminal = m.Terminal && (!Continues(name, kind) || card.Enchantment != null || name == "DEMONIC_SHIELD")
        };
    }
}
