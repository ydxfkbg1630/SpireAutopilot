using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.ValueProps;
using static SpireAutopilot.CoopTurnSearch;

namespace SpireAutopilot;

// Capture on the game thread. The worker never calls game hooks, reads a card
// object, advances a random stream or enqueues a teammate's action.
internal sealed class CoopTactics
{
    internal readonly Board Board;
    internal readonly bool SimpleHand;
    internal readonly bool HasTeamMoves;
    internal readonly bool OnlyBlockPotions;
    private CoopTactics(Board board, bool simple, bool team, bool onlyBlockPotions)
        => (Board, SimpleHand, HasTeamMoves, OnlyBlockPotions) = (board, simple, team, onlyBlockPotions);

    internal static SandpitPower? Sandpit(ApiCombatFrame frame, Creature player)
    {
        foreach (var enemy in frame.Battle.Enemies)
        {
            if (!enemy.IsAlive) continue;
            foreach (var power in enemy.Powers)
                if (power is SandpitPower { Amount: > 0 } pit && pit.Target == player) return pit;
        }
        return null;
    }

    // A draw is a recovery attempt, never a guaranteed rescue in the search.
    // Only offer the local seat a potion that passed the user's slot policy.
    internal static ApiCombatOption? FindEscape(ApiCombatFrame frame, Player me, PlayerCombatState state)
    {
        bool canGain = !me.Creature.HasPower<NoEnergyGainPower>();
        bool canDraw = !me.Creature.HasPower<NoDrawPower>() && state.DrawPile.Cards
            .Concat(state.DiscardPile.Cards).Any(c => c.Id.Entry == "FRANTIC_ESCAPE");
        int missing = state.Hand.Cards.Where(c => c.Id.Entry == "FRANTIC_ESCAPE" &&
            !c.CanPlay(out var reason, out _) && reason == UnplayableReason.EnergyCostTooHigh)
            .Select(c => c.EnergyCost.GetWithModifiers(CostModifiers.All) - state.Energy)
            .DefaultIfEmpty(int.MaxValue).Min();
        ApiCombatOption? draw = null, energy = null;
        foreach (var option in frame.Options)
        {
            if (option.Legal.Kind == "play_card" && option.Hint?.Card is { } card && canDraw &&
                state.Energy > option.Cost && card.Id.Entry is "FLASH_OF_STEEL" or "BACKFLIP" or "POMMEL_STRIKE" or
                    "SHRUG_IT_OFF" or "SWEEPING_BEAM" or "ACROBATICS" or "DAGGER_THROW")
            {
                if (draw == null || draw.Cost > option.Cost) draw = option;
            }
            if (option.Legal.Kind != "use_potion" || option.Hint is not { PotionSlot: int slot } hint ||
                hint.Target != me.Creature || me.PotionSlots[slot] is not { } potion) continue;
            string name = potion.Id.Entry;
            bool gain = canGain && name is "ENERGY_POTION" or "RADIANT_TINCTURE" or "CURE_ALL";
            if (gain && missing > 0 && missing <= potion.DynamicVars.Energy.IntValue) return option;
            if (canDraw && state.Hand.Cards.Count < CardPile.MaxCardsInHand)
            {
                if (name is "SWIFT_POTION" or "CLARITY" && state.Energy > 0 || gain && name == "CURE_ALL")
                    draw ??= option;
                if (gain && state.Energy == 0 && frame.Options.Any(o => o.Hint?.Target == me.Creature &&
                    o.Hint.PotionSlot is int other && me.PotionSlots[other]?.Id.Entry is "SWIFT_POTION" or "CLARITY"))
                    energy = option;
            }
        }
        return draw ?? energy;
    }

    internal static CoopTactics? Capture(ApiCombatFrame frame)
    {
        if (frame.ChoiceKey != null || GameAdapter.LocalCombatPlayer(frame.Battle) is not { PlayerCombatState: { } pcs } me)
            return null;
        var team = frame.Battle.Players.Where(p => p.Creature.IsAlive && p.PlayerCombatState != null)
            .OrderBy(p => p == me ? 0 : 1).ToArray();
        var foes = frame.Battle.Enemies.Where(c => c.IsAlive).ToArray();
        if (team.Length is < 1 or > MaxSeats || team[0] != me || foes.Length is 0 or > MaxFoes) return null;
        bool hardRoom = frame.Battle.RunState.CurrentRoom?.RoomType is RoomType.Boss or RoomType.Elite;
        bool pressure = team.Any(p => p.Creature.CurrentHp * 3 <= p.Creature.MaxHp) ||
            hardRoom && (frame.Turn >= 3 || team.Any(p => p.Creature.CurrentHp * 2 < p.Creature.MaxHp));
        var seats = new Seat[team.Length];
        var hits = new Hit[team.Length][];
        int[]? bombs = null, slick = null, stun = null;
        bool enraged = foes.Any(e => e.GetPowerAmount<EnragePower>() > 0);
        bool withering = foes.Any(e => e.Powers.Any(p => p is WitheringPresencePower w && w.Target == me.Creature));
        bool hazards = enraged || withering;
        int cardLimit = me.Creature.Powers.OfType<SlothPower>()
            .Select(p => Math.Max(0, p.Amount - p.DisplayAmount)).DefaultIfEmpty(int.MaxValue).Min();
        int skillPlays = 0;
        Dictionary<string, int>? counts = null;
        bool sequencing = CoopCardOrder.Relevant(frame);
        if (hazards || cardLimit != int.MaxValue || sequencing)
        {
            counts = new(StringComparer.Ordinal);
            var skills = new Dictionary<CardModel, int>(ReferenceEqualityComparer.Instance);
            foreach (var option in frame.Options)
            {
                if (option.Legal.Kind != "play_card" || option.Hint is not { Card: { } card } hint || card.Owner != me) continue;
                int plays = Math.Clamp(MegaCrit.Sts2.Core.Hooks.Hook.ModifyCardPlayCount(frame.Battle, card,
                    1 + card.GetEnchantedReplayCount(), hint.Target, out _), 1, 100);
                counts[option.Legal.Id] = plays;
                if (enraged && card.Type == CardType.Skill) skills[card] = Math.Max(plays, skills.GetValueOrDefault(card));
            }
            if (enraged) skillPlays = Math.Min(100, pcs.Hand.Cards.Where(c => c.Type == CardType.Skill)
                .Sum(c => skills.GetValueOrDefault(c, 1)));
        }
        bool longFight = foes.Sum(e => e.CurrentHp) >= team.Length * (hardRoom ? 33 : 45);
        var resources = new Dictionary<object,int>(ReferenceEqualityComparer.Instance);
        ulong bound = 0;
        int protect = 0, weak = 0, vulnerable = 0, debuffable = 0;
        for (int i = 0; i < foes.Length; i++)
        {
            Creature e = foes[i];
            int mask = 1 << i;
            int bomb = e.GetPowerAmount<ExplosivePower>();
            if (bomb > 0) (bombs ??= new int[foes.Length])[i] = bomb;
            int layers = e.GetPowerAmount<SlipperyPower>();
            if (layers > 0) (slick ??= new int[foes.Length])[i] = layers;
            int trigger = e.GetPowerAmount<ShriekPower>();
            if (trigger > 0) (stun ??= new int[foes.Length])[i] = trigger;
            if (e.HasPower<WeakPower>()) weak |= mask;
            if (e.HasPower<VulnerablePower>()) vulnerable |= mask;
            if (!e.HasPower<ArtifactPower>()) debuffable |= mask;
            if (!e.IsHittable || e.HasPower<BufferPower>() || e.HasPower<IntangiblePower>() ||
                e.Powers.Any(p => p.Id.Entry is "INVINCIBLE_POWER" or "THORNS_POWER" or "CURL_UP_POWER" or
                    "MODE_SHIFT_POWER" or "SHARP_HIDE_POWER" or "FLIGHT_POWER" or "MALLEABLE_POWER")) protect |= mask;
        }
        for (int s = 0; s < team.Length; s++)
        {
            var body = team[s].Creature;
            var pit = Sandpit(frame, body);
            seats[s] = new(body.CurrentHp,
                body.MaxHp, body.Block, body.GetPowerAmount<PlatingPower>(),
                body.GetPowerAmount<BufferPower>(), body.HasPower<IntangiblePower>(), body.HasPower<ExtraTurnPower>(),
                body.GetPowerAmount<RegenPower>(), pit?.Amount ?? 0, pit == null ? -1 : Array.IndexOf(foes, pit.Owner),
                team[s].Osty?.CurrentHp ?? 0);
            var attacks = new List<Hit>();
            seats[s] = CoopEndTurn.WithPassiveBlock(frame, team[s], seats[s]);
            CoopEndTurn.Hand(frame, team[s], attacks, s == 0 ? resources : null);
            if (s == 0 && withering)
            {
                foreach (var foe in foes)
                foreach (var presence in foe.Powers.OfType<WitheringPresencePower>())
                {
                    if (presence.Target != body) continue;
                    int upgrades = foe.Monster is Aeonglass boss ? boss.WitherUpgradeCount : 0;
                    int amount = CoopTeam.EndDamage(frame, body, 3m * (1 + upgrades), ValueProp.Unpowered | ValueProp.Move);
                    attacks.Add(new(Hit.NextWither, amount, 1, Math.Max(1, presence.DisplayAmount)));
                }
            }
            CoopEndTurn.Powers(frame, body, foes, attacks);
            for (int i = 0; i < foes.Length; i++)
            {
                if (foes[i].Monster?.NextMove is not { } next) continue;
                foreach (var intent in next.Intents.OfType<AttackIntent>())
                {
                    if (intent is MultiAttackIntent && intent.Repeats <= 0) continue;
                    int repeats = Math.Clamp(intent.Repeats, 1, 100);
                    int enrage = foes[i].GetPowerAmount<EnragePower>();
                    if (enrage > 0 && skillPlays > 0 && intent.DamageCalc is { } calc &&
                        intent is SingleAttackIntent or MultiAttackIntent)
                    {
                        // Strength is additive. Run the real hooks with the projected
                        // bonus for this player, before Vulnerable, Weak and rounding.
                        decimal damage = calc();
                        var curve = new decimal[skillPlays + 1];
                        for (int n = 0; n < curve.Length; n++)
                            curve[n] = Math.Clamp(MegaCrit.Sts2.Core.Hooks.Hook.ModifyDamage(frame.Battle.RunState,
                                frame.Battle, body, foes[i], damage + (decimal)n * enrage, ValueProp.Move, null, null,
                                MegaCrit.Sts2.Core.Hooks.ModifyDamageHookType.All, CardPreviewMode.None, out _), 0m, 1000000m);
                        attacks.Add(new(i, (int)curve[0], repeats, PerSkill: curve));
                    }
                    else
                    {
                        int amount = CoopTeam.DamagePerHit(frame, foes[i], body, intent, repeats);
                        if (amount > 0) attacks.Add(new(i, amount, repeats));
                    }
                }
            }
            hits[s] = attacks.ToArray();
        }
        var moves = new List<Move>();
        bool simple = protect == 0 && !me.Creature.Powers.Any(p => p.Id.Entry is "VIGOR_POWER" or "PEN_NIB_POWER" or
            "DUPLICATION_POWER" or "DOUBLE_DAMAGE_POWER" or "ECHO_FORM_POWER" or "NECRONOMICON_POWER");
        bool support = false;
        foreach (var option in frame.Options)
        {
            if (option.Hint is not { } hint || option.Selected) continue;
            var target = hint.Target;
            int enemy = Array.IndexOf(foes, target);
            int recipient = target == null ? 0 : Array.FindIndex(team, p => p.Creature == target);
            string id = option.Legal.Id;
            if (hint.Card is { } card && option.Legal.Kind == "play_card" && card.Owner == me)
            {
                if (!resources.TryGetValue(card, out int resource)) resources.Add(card, resource = resources.Count);
                int cost = Math.Max(0, option.Cost ?? 0);
                int stars = Math.Max(0, card.GetStarCostWithModifiers());
                string name = card.Id.Entry;
                bool basic = name.StartsWith("STRIKE_", StringComparison.Ordinal) || name.StartsWith("DEFEND_", StringComparison.Ordinal)
                    || name is "BASH" or "NEUTRALIZE" or "FEAR" or "LIFT" or "RALLY" or "SHIV"
                    or "BEAM_CELL" or "THUNDERCLAP" or "SUCKER_PUNCH" or "TWIN_STRIKE"
                    or "IRON_WAVE" or "DASH" or "SLICE" or "BACKSTAB" or "DAGGER_SPRAY" or "DEFLECT";
                simple &= basic && card.Enchantment == null;
                if (card.EnergyCost.CostsX && !CoopCardOrder.EnergyX(name) || resource >= 64) continue;
                if (card.Affliction is Bound) bound |= 1UL << resource;
                if (name is "BECKON" or "TOXIC")
                {
                    moves.Add(new(id, resource, cost, stars));
                    continue;
                }
                if (name == "FRANTIC_ESCAPE")
                {
                    if (seats[0].Sandpit > 0) moves.Add(new(id, resource, cost, stars, Escape: true));
                    continue;
                }
                if (card.Type == CardType.Power)
                {
                    int plating = name == "STONE_ARMOR" ? card.DynamicVars["PlatingPower"].IntValue : 0;
                    int strength = name == "INFLAME" ? card.DynamicVars.Strength.IntValue : 0;
                    if (me.Creature.HasPower<WeakPower>()) strength = strength * 3 / 4;
                    // Only immediate effects enter the survival check. Benefits
                    // of subsequent draws or scaling can break ties in long fights.
                    int future = !longFight ? 0 : name switch
                    {
                        "STONE_ARMOR" => 3 * plating,
                        "INFLAME" or "FOOTWORK" or "CALTROPS" or "NOXIOUS_FUMES" or "AFTERIMAGE" => 18,
                        "DEMON_FORM" => 36,
                        _ => 0
                    };
                    if (plating + strength + future > 0) moves.Add(new(id, resource, cost, stars,
                        Plating: plating, Strength: strength, Support: future));
                    continue;
                }
                if (card.TargetType == TargetType.AnyAlly || name == "RALLY")
                {
                    support = true;
                    if (name == "LIFT" && recipient > 0 || name == "RALLY")
                    {
                        if (name == "RALLY")
                            moves.Add(new(id, resource, cost, stars, TeamBlock: true,
                                PartyBlock: team.Select(p => CoopSupport.Shield(card, p.Creature)).ToArray()));
                        else moves.Add(new(id, resource, cost, stars, recipient, Block: CoopSupport.Shield(card, team[recipient].Creature)));
                    }
                    else if (name == "MIMIC" && recipient > 0)
                        moves.Add(new(id, resource, cost, stars, Block: CoopSupport.Shield(card, me.Creature, target)));
                    else if (name == "DEMONIC_SHIELD" && recipient > 0)
                        moves.Add(new(id, resource, cost, stars, recipient, CoopSupport.Shield(card, target!, target),
                            HpCost: card.DynamicVars.HpLoss.IntValue, Terminal: true));
                    continue;
                }
                if (name is "FEAR" or "TRIP" or "TERROR" && enemy >= 0)
                {
                    if ((debuffable & 1 << enemy) != 0) moves.Add(new(id, resource, cost, stars, Expose: 1 << enemy));
                    continue;
                }
                if (name == "ENERGY_SURGE")
                {
                    support = true;
                    int gain = card.DynamicVars.Energy.IntValue;
                    moves.Add(new(id, resource, cost, stars, GainEnergy: me.Creature.HasPower<NoEnergyGainPower>() ? 0 : gain,
                        Support: team.Skip(1).Count(p => !CombatManager.Instance.IsPlayerReadyToEndTurn(p) &&
                            p.PlayerCombatState!.Hand.Cards.Any(c => c.EnergyCost.GetAmountToSpend() > p.PlayerCombatState.Energy)) * 5));
                    continue;
                }
                if (sequencing && CoopCardOrder.Setup(card, new(id, resource, cost, stars), target, enemy, debuffable) is { } setup)
                {
                    moves.Add(setup);
                    continue;
                }
                if (card.Type == CardType.Attack && (enemy >= 0 || card.TargetType == TargetType.AllEnemies ||
                    card.TargetType == TargetType.RandomEnemy && foes.Length == 1 && name is "VOLLEY" or "STARDUST"))
                {
                    if (card.Tags.Contains(CardTag.OstyAttack) && !me.IsOstyAlive) continue;
                    var damage = new int[foes.Length];
                    int mask = 0, hitCount = 0;
                    for (int i = 0; i < foes.Length; i++)
                    {
                        if (!foes[i].IsHittable || enemy >= 0 && enemy != i) continue;
                        damage[i] = Math.Clamp(CoopTeam.DamageBeforeSlippery(frame, card, foes[i], out int hitsForTarget), 0, 99999);
                        hitCount = Math.Max(hitCount, hitsForTarget);
                        mask |= 1 << i;
                    }
                    int amount = card.DynamicVars.TryGetValue("HpLoss", out var hp) ? Math.Max(0, hp.IntValue) : 0;
                    int shield = name is "IRON_WAVE" or "DASH" && card.DynamicVars.TryGetValue("Block", out _)
                        ? CoopSupport.Shield(card, me.Creature) : 0;
                    bool stable = basic || name is "DINGY_DAGGER" or "STOMP" || name == "ECHOING_SLASH" && foes.Length == 1;
                    moves.Add(new(id, resource, cost, stars, Damage: damage, IsAttack: true, HpCost: amount, Stomp: name == "STOMP",
                        Block: shield, Hits: hitCount,
                        Weaken: name is "NEUTRALIZE" or "CLOTHESLINE" or "SUCKER_PUNCH" or "UPPERCUT" ? mask & debuffable : 0,
                        Expose: name is "BASH" or "BEAM_CELL" or "THUNDERCLAP" or "UPPERCUT" or "HIGH_FIVE" ? mask & debuffable : 0,
                        Terminal: !stable || card.Enchantment != null));
                }
                else if (card.GainsBlock && card.DynamicVars.TryGetValue("Block", out _) && !CoopSupport.ReserveForTeam(card))
                {
                    int block = CoopSupport.Shield(card, me.Creature);
                    int weakMask = name == "LEG_SWEEP" && enemy >= 0 ? (1 << enemy) & debuffable : 0;
                    if (block > 0) moves.Add(new(id, resource, cost, stars, Block: block, Weaken: weakMask,
                        Compact: name == "COMPACT",
                        Support: name == "DODGE_AND_ROLL" && longFight ? block * 2 : 0,
                        // Survivor ends this search branch. Only credit one Burn when
                        // the live discard policy has no higher-priority Sly card.
                        DiscardBurn: name == "SURVIVOR" && hits[0].Any(h => h.DiscardRank > 0) &&
                            !me.PlayerCombatState!.Hand.Cards.Any(c => c != card && c.IsSlyThisTurn),
                        Terminal: !basic && name is not ("DODGE_AND_ROLL" or "LEG_SWEEP")));
                }
            }
            else if (option.Legal.Kind == "use_potion" && hint.PotionSlot is int slot &&
                (uint)slot < (uint)me.PotionSlots.Count && me.PotionSlots[slot] is { } potion)
            {
                if (!resources.TryGetValue(potion, out int resource))
                {
                    if (CoopPotionSupport.Required(slot, potion)) return null;
                    resources.Add(potion, resource = resources.Count);
                }
                if (resource >= 64) continue;
                var vars = potion.DynamicVars;
                string name = potion.Id.Entry;
                if (name is "FIRE_POTION" or "EXPLOSIVE_AMPOULE" or "EXPLOSIVE_POTION")
                {
                    if (enemy < 0 && potion.TargetType != TargetType.AllEnemies) continue;
                    int[] damage = foes.Select((e,i) => (enemy < 0 || i == enemy) && e.IsHittable
                        ? e.HasPower<IntangiblePower>() ? 1 : (int)Math.Clamp(vars.Damage.BaseValue, 0m, 99999m) : 0).ToArray();
                    moves.Add(new(id, resource, Damage: damage, Price: pressure ? 2 : 10));
                    continue;
                }
                if (name == "POTION_OF_BINDING")
                {
                    int mask = debuffable;
                    for (int i = 0; i < foes.Length; i++) if (!foes[i].IsHittable) mask &= ~(1 << i);
                    if (mask != 0) moves.Add(new(id, resource, Weaken: mask, Expose: mask, Price: pressure ? 4 : 10));
                    continue;
                }
                if (enemy >= 0 && name is "WEAK_POTION" or "VULNERABLE_POTION" or "FEAR_POTION")
                {
                    if ((debuffable & 1 << enemy) != 0)
                        moves.Add(new(id, resource, Weaken: name == "WEAK_POTION" ? 1 << enemy : 0,
                            Expose: name != "WEAK_POTION" ? 1 << enemy : 0, Price: pressure ? 3 : 8));
                    continue;
                }
                if (recipient < 0) continue;
                int price = CoopPotionSupport.Reserve(potion);
                Move bottle = new(id, resource, Target: recipient, Price: price);
                var ally = team[recipient];
                var choice = name switch
                {
                    "BLOCK_POTION" or "SHIP_IN_A_BOTTLE" => bottle with { Block = vars.Block.IntValue },
                    "FORTIFIER" => bottle with { DoubleBlock = true },
                    "GHOST_IN_A_JAR" => bottle with { Ghost = true },
                    "LUCKY_TONIC" => bottle with { Buffer = vars["BufferPower"].IntValue },
                    "BONE_BREW" => bottle with { Summon = vars.Summon.IntValue },
                    "HEART_OF_IRON" => bottle with { Plating = vars["PlatingPower"].IntValue },
                    "REGEN_POTION" => bottle with { Regen = vars["RegenPower"].IntValue },
                    "BLOOD_POTION" or "AMBERGRIS" => bottle with
                    {
                        Heal = (int)(seats[recipient].MaxHp * vars["HealPercent"].BaseValue / 100m),
                        NextTurn = name == "AMBERGRIS"
                    },
                    "ENERGY_POTION" or "RADIANT_TINCTURE" when recipient == 0 && !ally.Creature.HasPower<NoEnergyGainPower>()
                        => bottle with { GainEnergy = vars.Energy.IntValue, Price = pressure ? 2 : price },
                    "FLEX_POTION" or "STRENGTH_POTION" or "FYSH_OIL" when recipient == 0
                        => bottle with { Strength = ally.Creature.HasPower<WeakPower>() ? vars.Strength.IntValue * 3 / 4 :
                            vars.Strength.IntValue, Price = pressure ? (name == "FLEX_POTION" ? 2 : 1) : price },
                    "STAR_POTION" when recipient == 0 => bottle with { GainStars = vars.Stars.IntValue },
                    _ => null
                };
                if (choice != null) moves.Add(choice);
            }
        }
        // Future moves participate only after an energy gain. They never enter
        // the live action list, even if the gain is interrupted by a teammate.
        if (moves.Any(m => m.GainEnergy > 0) || pcs.Hand.Cards.Any(c => CoopCardOrder.Discount(c.Id.Entry)))
        {
            foreach (var card in pcs.Hand.Cards)
            {
                if (resources.Count >= 64 || resources.ContainsKey(card) || card.Owner != me ||
                    card.Enchantment != null || card.EnergyCost.CostsX ||
                    card.CanPlay(out var reason, out _) || reason != UnplayableReason.EnergyCostTooHigh) continue;
                int cost = card.EnergyCost.GetWithModifiers(CostModifiers.All);
                if (cost <= pcs.Energy) continue;
                int stars = Math.Max(0, card.GetStarCostWithModifiers());
                int resource = resources.Count;
                resources.Add(card, resource);
                var name = card.Id.Entry;
                if (card.Affliction is Bound) bound |= 1UL << resource;
                if (name is "STOMP" or "BANSHEES_CRY" && card.IsValidTarget(null))
                {
                    int[] damage = foes.Select(e => e.IsHittable
                        ? Math.Clamp(CoopTeam.DamageBeforeSlippery(frame, card, e, out _), 0, 99999) : 0).ToArray();
                    moves.Add(CoopCardOrder.Describe(frame,
                        new($"future:{resource}", resource, cost, stars, Damage: damage, IsAttack: true,
                            FollowUpOnly: true, Stomp: name == "STOMP"), card, null, foes, debuffable, 1));
                }
                else if (name == "FRANTIC_ESCAPE" && seats[0].Sandpit > 0)
                    moves.Add(new($"future:{resource}", resource, cost, stars, FollowUpOnly: true, Escape: true));
                else if (name == "CHO_LIMBS" && card.IsValidTarget(null))
                    moves.Add(CoopCardOrder.Describe(frame,
                        new($"future:{resource}", resource, cost, stars, Block: CoopSupport.Shield(card, me.Creature),
                            FollowUpOnly: true), card, null, foes, debuffable, 1));
                else if (name.StartsWith("DEFEND_", StringComparison.Ordinal) && card.IsValidTarget(null))
                    moves.Add(new($"future:{resource}", resource, cost, stars,
                        Block: CoopSupport.Shield(card, me.Creature), FollowUpOnly: true));
                else if (name.StartsWith("STRIKE_", StringComparison.Ordinal) || name is "BASH" or "PINPOINT" or "CODA"
                    || name == "FLATTEN" && me.IsOstyAlive)
                {
                    for (int i = 0; i < foes.Length; i++)
                    {
                        if (!foes[i].IsHittable || !card.IsValidTarget(foes[i])) continue;
                        var damage = new int[foes.Length];
                        damage[i] = Math.Clamp(CoopTeam.DamageBeforeSlippery(frame, card, foes[i], out int hitCount), 0, 99999);
                        moves.Add(CoopCardOrder.Describe(frame,
                            new($"future:{resource}:{i}", resource, cost, stars, Damage: damage, IsAttack: true, Hits: hitCount,
                                Expose: name == "BASH" ? (1 << i) & debuffable : 0, FollowUpOnly: true),
                            card, foes[i], foes, debuffable, 1));
                    }
                }
            }
        }
        if (counts != null)
        {
            if (hazards)
            {
                var known = moves.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var option in frame.Options)
                {
                    if (!counts.TryGetValue(option.Legal.Id, out int copies) || known.Contains(option.Legal.Id) ||
                        option.Hint?.Card is not { } card || !resources.TryGetValue(card, out int index) || index >= 64) continue;
                    if (enraged && card.Type == CardType.Skill ||
                        withering && hits[0].Any(h => h.Foe == Hit.NextWither && h.Resource <= copies))
                        moves.Add(new(option.Legal.Id, index, HazardOnly: true));
                }
            }
            for (int i = 0; i < moves.Count; i++)
            {
                var move = moves[i];
                if (move.Price > 0) continue;
                if (move.FollowUpOnly)
                {
                    if (move.Block > 0) moves[i] = move with { Skill = true };
                    continue;
                }
                var option = frame.Options.FirstOrDefault(o => o.Legal.Id == move.Id);
                if (option?.Hint?.Card is not { } card) continue;
                moves[i] = move with { Plays = counts.GetValueOrDefault(move.Id, 1),
                    Skill = card.Type == CardType.Skill, Compact = card.Id.Entry == "COMPACT" };
                if (sequencing && !move.HazardOnly)
                    moves[i] = CoopCardOrder.Describe(frame, moves[i], card, option.Hint.Target, foes, debuffable,
                        moves[i].Plays, card.Id.Entry == "MIMIC" ? Array.FindIndex(team, p => p.Creature == option.Hint.Target) : 0);
            }
        }
        bool onlyBlockPotions = simple && moves.Count == frame.Options.Count - 1 &&
            moves.All(m => m.Price > 0 && m.Block > 0 && m.Damage == null) &&
            !hits.Any(row => row.Any(h => h.Foe < 0));
        var strike = new int[foes.Length];
        if (moves.Any(m => m.Expose != 0 || foes.Length > 1 && m.Damage != null))
        {
            foreach (var ally in team.Skip(1))
            {
                var state = ally.PlayerCombatState!;
                if (CombatManager.Instance.IsPlayerReadyToEndTurn(ally) || state.Phase != PlayerTurnPhase.Play) continue;
                foreach (var card in state.Hand.Cards)
                {
                    if (card.Type != CardType.Attack || card.TargetType != TargetType.AnyEnemy ||
                        card.EnergyCost.CostsX || card.Owner != ally || !card.CanPlay()) continue;
                    for (int i = 0; i < foes.Length; i++)
                    {
                        if ((protect & 1 << i) != 0 || !card.IsValidTarget(foes[i])) continue;
                        strike[i] = Math.Max(strike[i], CoopTeam.Damage(frame, card, foes[i]));
                    }
                }
            }
        }
        return new(new(seats, hits, foes.Select(e => e.CurrentHp + e.Block).ToArray(), pcs.Energy, pcs.Stars,
            moves.ToArray(), protect, weak, vulnerable, foes.Select(e => e.Block).ToArray(), strike,
            bombs, slick, cardLimit, bound, stun,
            hazards ? frame.Options.FirstOrDefault(o => o.Legal.Kind == "end_turn")?.Legal.Id : null,
            Reinforcements: foes.Any(CoopEndTurn.NextPhase), Sequence: sequencing,
            DrawLeft: me.Creature.HasPower<NoDrawPower>() ? 0 : pcs.DrawPile.Cards.Count,
            OrbSpace: Math.Max(0, pcs.OrbQueue.Capacity - pcs.OrbQueue.Orbs.Count),
            Poisoned: foes.Select((e,i) => e.HasPower<PoisonPower>() ? 1 << i : 0).Sum(),
            Doomed: foes.Select((e,i) => e.HasPower<DoomPower>() ? 1 << i : 0).Sum(),
            BasePoison: sequencing ? foes.Select(e => e.GetPowerAmount<PoisonPower>()).ToArray() : null),
            simple, support, onlyBlockPotions);
    }

    internal bool TakePriority(Plan plan, bool busyParty, bool fast)
    {
        if (plan.First == null) return false;
        if (plan.HazardEnd != null && !plan.Best.Win) return false;
        // Let the native simulation check for a same-turn kill before reserving
        // energy to escape. The final live guard also covers cached actions.
        if (Board.Seats[0].Sandpit is 1 or 2 && !plan.Best.Win) return false;
        if (plan.Best.Stuns > 0 && plan.Best.Deaths == 0 && plan.Best.Loss < plan.Start.Loss &&
            plan.Best.Price == 0) return true;
        if (plan.Best.Win && plan.HasExplosions && plan.Best.Loss == 0 && plan.Best.Price == 0) return true;
        if (SimpleHand && fast && plan.Best.Deaths == 0 && plan.Best.Price == 0 &&
            (plan.Best.Loss == 0 || plan.Best.Removed > 0 && plan.Best.AllyLoss < plan.Start.AllyLoss)) return true;
        if (SimpleHand && fast && plan.Best.Deaths == 0 && plan.Best.Loss == 0 &&
            plan.Start.Loss > plan.Best.Price && plan.Best.Removed > 0) return true;
        if (SimpleHand && (plan.Saves || plan.Best.Kills > 0 && plan.Best.Price == 0
            || HasTeamMoves && plan.Start.AllyLoss > plan.Best.AllyLoss || busyParty)) return true;
        // In an emergency a full-party rescue must not wait behind an obsolete deep search.
        return plan.Saves && plan.Best.Deaths == 0 && (busyParty ||
            plan.Depth == 1 && plan.Best.Loss == 0 && plan.Best.Price == 0 &&
            Board.Moves.Any(m => m.Id == plan.First && m.Block > 0 && m.HpCost == 0));
    }

    internal static bool Prefer(Plan plan, ApiCombatOption native, bool winsNow)
        => PreferTactic(plan, native.Legal.Id, native.Legal.Kind == "end_turn", winsNow,
            native.Hint?.Card?.Id.Entry == "SURVIVOR");
}
