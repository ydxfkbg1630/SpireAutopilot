using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CombatSolver;

internal static class HexRouteResult
{
    // Dispatch one verified step. HexSimulation owns the projected suffix across turns.
    internal static SolverResult Create(Player player, Creature[] enemies, PlanAction action, HexMove move,
        BattleDamageSnapshot battle, TimeSpan elapsed)
    {
        var pcs = player.PlayerCombatState!;
        int turn = action.Turn;
        int lost = Math.Max(0, player.Creature.CurrentHp - move.PredictedHp);
        int gained = Math.Max(0, move.PredictedHp - player.Creature.CurrentHp);
        int hp = move.PredictedEnemyHp.Sum();
        int used = move.PotionSlot >= 0 ? 1 : 0;
        int count = move.PredictedEnemyHp.Count(h => h > 0);
        var boundary = SearchBoundaryReason.DynamicResolution;
        Dictionary<int, int> At(int n) => new() { [turn] = n };
        return new SolverResult
        {
            StartTurnNumber = turn, TurnSetupChoices = [], BestNode = new([action], 1, 0),
            Snapshot = new(false, move.PredictedHp <= 0, false, move.PredictedHp, player.Creature.MaxHp,
                lost, gained, 0, 0, 0, move.PredictedHp, player.Creature.Block, hp, count, pcs.Energy,
                pcs.Stars, pcs.Hand.Cards.Count, 0, turn, 0, boundary, []),
            Forecast = new() { Rounds = [], HasUnsupportedIntent = false, IsExactForModeledDamage = false,
                UnsupportedDetails = [], ApproximationDetails = [], MonsterAiCountersByRound = [] },
            ExpandedNodes = move.Evaluated, TotalExpandedNodes = move.Evaluated, DominatedActionsPruned = 0,
            TopQueueActionsDropped = 0, ActionAdmissionRepresentativesProtected = 0, DuplicateCardBranchesPruned = 0,
            ChoiceBranchesEvaluated = move.Choices.Length, ShuffleBranchesPruned = 0, SoldHpBranchesPruned = 0,
            HpInvestmentBranchesProtected = 0, ReplayCount = 0, ForkCount = move.Evaluated, TransitionCount = move.Evaluated,
            ReusedNodeSnapshots = move.Reused ? 1 : 0, TranspositionBranchesPruned = 0, RepeatableNoProgressBranchesPruned = 0,
            StandPatProbes = 0, TransitionCacheHits = 0, WorkerAllocatedBytes = 0, Gen0Collections = 0,
            Gen1Collections = 0, Gen2Collections = 0, GcPauseDuration = default, WorkerYieldCount = 0,
            SearchedTurns = move.Horizon, BoundaryReason = boundary, UnavoidableHpLost = 0, SoldHp = 0, FutureSoldHp = 0,
            BattleHpLostSoFar = battle.HpLostSoFar, BattleHpRecoveredOrGainedSoFar = battle.HpRecoveredOrGainedSoFar,
            ProjectedBattleHpLost = battle.HpLostSoFar + lost, BattlePotionsUsedSoFar = battle.PotionsUsedSoFar,
            BattlePotionIdsUsedSoFar = battle.PotionIdsUsedSoFar, PlannedPotionIds = used == 0 ? [] : [action.PotionId],
            PotionRewardOutlook = default, PotionCount = used, ExplicitPotionCount = used,
            PotionHpSaved = 0, PotionHpRequired = 0, PotionBranchesRejected = 0, TheftPolicy = null,
            OutstandingStolenResource = 0, SoldHpByTurn = At(0), HpLostByTurn = At(lost), HpRecoveredByTurn = At(gained),
            PostCombatRelicHeal = 0, EnemyHpLostByTurn = At(Math.Max(0, enemies.Sum(c => c.CurrentHp) - hp)),
            MaxBlockByTurn = At(player.Creature.Block), ActualBlockByTurn = At(player.Creature.Block),
            EnergyLeftByTurn = At(pcs.Energy), PotionCountByTurn = At(used), PotionStrategicCostByTurn = At(0),
            KillsAfterAction = new Dictionary<int, IReadOnlyList<string>>(), CombatEndedTurn = null,
            DeathTurn = move.PredictedHp <= 0 ? turn : null, OnlyDeathRoutesFound = move.LossEndTurn,
            IsActEndingBoss = false, BossHpRelief = BossHpRelief.None, Elapsed = elapsed,
            TotalSearchElapsed = elapsed, Continuations = []
        };
    }
}
