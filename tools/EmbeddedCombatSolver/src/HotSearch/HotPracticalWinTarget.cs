using CombatSolver.HotKernel;

namespace CombatSolver.HotSearch;

// A per-root target for the adaptive portfolio only. It never changes branch
// evaluation, TT dominance, or the bounds used to certify a search.
internal readonly record struct HotPracticalWinTarget(int FinalMaxHp, int Kills)
{
    public bool Reached(in HotRouteKey win, in HotSearchPolicy policy)
        => FinalMaxHp > 0 && win.HasCentiPrecision && win.Won && win.Survives
            && win.EnemyHp == 0 && win.DeathSaveUseCount == 0
            && win.OutstandingStolen == 0 && !win.ForfeitsGold
            && win.ProjectedBattleHpLost == policy.BattleHpLostSoFar
            && win.ProjectedBattleHpLost <= policy.AcceptableBattleHpLoss
            && win.ProjectedBattlePotionCount == policy.BattlePotionsUsedSoFar
            && win.PotionMask == 0 && win.OptionalPaidPotionCount == 0
            && win.GrowthRewardCount == Kills && win.AllRelicTargetsSatisfied
            && (!policy.HasBoundedGrowthTargets || win.AllGrowthTargetsSatisfied)
            && win.EndPlayerMaxHp == FinalMaxHp
            && win.PlayerHp + HotRouteQuality.RankedPostCombatRelicHeal(
                policy.PostCombatRelicHeal, true, win.PlayerHp, FinalMaxHp) >= FinalMaxHp
            && HotPotionPolicy.SatisfiesHardConstraints(in win, in policy);

    public static HotPracticalWinTarget Capture(
        in CombatHotState state, HotRootBundle root, SearchPolicySnapshot settings, in HotSearchPolicy policy)
    {
        if (!settings.StopAtAcceptableBattleHpLoss || settings.IgnoreLongTermRewards
            || policy.HasHardPotionConstraint || policy.HasMeatOnTheBoneTarget
            || policy.HasRootCombatGeneratedPotion || policy.HasAlchemizeInDeck
            || policy.BaseReplacementCreditCenti > 0 || policy.InitialPlayerMaxHp <= 0
            || policy.InitialPlayerMaxHp != state.Player.MaxHp || state.PlayerTurnNumber > 1
            || !settings.GrowthOpportunityTargets.RequiredRewards.Extras.IsEmpty)
            return default;

        var goals = settings.GrowthOpportunityTargets;
        if (goals.RequiredRewards.Total != goals.RequiredRewards.Feed)
            return default;
        foreach (var source in goals.UnboundedSources)
            if (source.SourceId != nameof(GrowthSource.Feed))
                return default;

        HotRules rules = root.Rules;
        var caps = rules.SubtreeCapabilities;
        const HotEntityCapabilityFlags risks = HotEntityCapabilityFlags.PotionGen
            | HotEntityCapabilityFlags.UnknownGen | HotEntityCapabilityFlags.AlwaysGrowth
            | HotEntityCapabilityFlags.DeckOnlyGrowth;
        if (((caps.PersistentRelicCaps | caps.Turn0BossRelicCaps | caps.Turn1SetupRelicCaps) & risks) != 0
            || root.RootCold?.DetachedCards is { Length: > 0 }
            || (state.CombatFlags & HotCombatFlags.HasHistoryCourseCard) != 0)
            return default;
        for (int i = 0; i < state.PotionSlotCount; i++)
        {
            ushort id = state.Potions[i];
            if (id == 0) continue;
            if (id >= caps.PotionCaps.Length || (caps.PotionCaps[id] & risks) != 0
                || HotPotionPolicy.ResolvePotionId(rules.Potions[id]) is HotCustomPotionId.FruitJuice
                    or HotCustomPotionId.EntropicBrew or HotCustomPotionId.None)
                return default;
        }
        for (int i = 0; i < state.PowerCount; i++)
        {
            ushort id = state.Powers[i].PowerDefId;
            if (id >= caps.PowerCaps.Length || (caps.PowerCaps[id] & risks) != 0)
                return default;
        }

        // Feed is the only card in this kernel which increases maximum HP.
        // Another growth source (including one reachable via a generator) or
        // a resurrection requires the general portfolio.
        bool hasFeed = false;
        for (int i = 0; i < state.TotalCardCount; i++)
        {
            ref readonly var card = ref state.Cards[i];
            ushort id = card.CardDefId;
            if (id == 0 || id >= caps.CardCaps.Length || (card.EnchId != 0 && card.EnchId == caps.GoopyEnchId))
                return default;
            var def = rules.Cards[id];
            if (def.CardId != HotCustomCardId.Feed)
            {
                if ((caps.CardCaps[id] & risks) != 0) return default;
                continue;
            }
            if (card.DampenOrigUpg != 0 || card.Var0Delta != 0 || card.Var1Delta != 0)
                return default;
            int gain = HotCombatEngine.GetNamedVarInt(in card, def, "MaxHp", 0);
            if (gain is not (3 or 4)) return default;
            hasFeed = true;
        }

        if (!hasFeed)
            return !policy.HasPotentialGrowthUpside && policy.HasNonPotionNonDeathSaveHeal
                ? new(policy.InitialPlayerMaxHp, 0) : default;
        if (!policy.HasPureGrowthTargets || state.Growth[2] != 0 || state.RosterCount == 0
            || state.RosterCount != state.EnemyCount || policy.EffectiveGrowthBudgets.Feed < 0)
            return default;
        for (byte i = 0; i < state.EnemyCount; i++)
        {
            ref readonly var enemy = ref state.Enemies[i];
            if (enemy.MonsterDefId == 0 || enemy.MonsterDefId >= rules.Monsters.Length
                || enemy.DeathPhase != HotDeathPhase.None || enemy.SteamPhase != 0
                || (enemy.Vital.Flags & HotCreatureFlags.Alive) == 0
                || enemy.Vital.CurrentHp is <= 0 or >= HotMonsters.InfiniteHpSentinel
                || !HotCombatEngine.ShouldEnemyDeathTriggerFatal(in state, rules, i)
                || HotMonsters.HasPendingDeathContinuationPower(in state, rules, i)
                || HotCombatEngine.GetPowerAmountById(in state, rules, (byte)(3 + i), HotPowerId.IllusionPower) > 0
                || HotCombatEngine.GetPowerAmountById(in state, rules, (byte)(3 + i), HotPowerId.ReattachPower) > 0)
                return default;
            HotMonsterId monster = rules.Monsters[enemy.MonsterDefId].MonsterId;
            if (!HotMonsterCatalog.GetSpawnClosure(monster).IsEmpty || monster is not (
                HotMonsterId.DevotedSculptor or HotMonsterId.MechaKnight or HotMonsterId.Chomper
                or HotMonsterId.ScrollOfBiting or HotMonsterId.Mawler or HotMonsterId.Tunneler
                or HotMonsterId.BowlbugEgg or HotMonsterId.BowlbugNectar or HotMonsterId.BowlbugRock
                or HotMonsterId.BowlbugSilk or HotMonsterId.ShrinkerBeetle or HotMonsterId.FuzzyWurmCrawler
                or HotMonsterId.Nibbit or HotMonsterId.CalcifiedCultist or HotMonsterId.DampCultist))
                return default;
        }
        // Even an unupgraded Feed can gain a level during combat via a power,
        // relic or generated card. Keep searching while that upside remains.
        return new(policy.InitialPlayerMaxHp + state.EnemyCount * 4, state.EnemyCount);
    }
}
