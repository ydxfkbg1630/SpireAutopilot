using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Models.Powers;

namespace SpireAutopilot;

// Multiplayer keeps ownership and execution in the game's synchronized queue.
// Only detached searches run on a worker. All moves go through the local player's queue.
internal sealed class CoopSolver
{
    private sealed class Bridge
    {
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly MethodInfo settings, policy, capture, names, solve;
        private readonly Type damage;
        private static readonly Harmony patcher = new("local.spire-autopilot.coop-search");

        [ThreadStatic] private static bool capturingParty;

        internal Bridge()
        {
            var controller = OfficialSolver.EmbeddedController ??
                throw new InvalidOperationException("内置求解器尚未加载");
            Type TypeOf(string name) => controller.Assembly.GetType("CombatSolver." + name, true)!;
            MethodInfo Method(string type, string name) =>
                TypeOf(type).GetMethod(name, Static) ?? throw new MissingMethodException(type, name);
            settings = Method("SolverSettings", "Capture");
            policy = Method("SolverController", "CaptureSearchPolicy");
            capture = Method("CombatRootSnapshot", "Capture");
            names = Method("SolverDisplayNames", "Capture");
            solve = Method("HotSearch.HotSearchCoordinator", "SolveSingleBeam");
            damage = TypeOf("BattleDamageSnapshot");
            patcher.Patch(Method("HotKernel.HotRootBuilder", "BuildCard"),
                postfix: new HarmonyMethod(typeof(Bridge), nameof(ReserveAllyCards)));
            patcher.Patch(Method("MadScienceGrowth", "CaptureRemainingCapacity"),
                prefix: new HarmonyMethod(typeof(Bridge), nameof(LocalCapacity)));
        }

        // Only the captured HotCard value changes. The live card remains legal,
        // keeps its pile position and can still be selected for discard or exhaust.
        private static bool IsAllyCard(CardModel card) => capturingParty && CoopSupport.ReserveForTeam(card);

        private static MethodInfo ReserveAllyCards(MethodBase original)
        {
            var hotCard = ((MethodInfo)original).ReturnType;
            var mask = hotCard.GetField("LocalKeywordsMask")!;
            int unplayable = Convert.ToInt32(Enum.Parse(mask.FieldType, "Unplayable"));
            var patch = new DynamicMethod("ReservePartyCard", typeof(void),
                [typeof(CardModel), hotCard.MakeByRefType()], typeof(Bridge), true);
            patch.DefineParameter(1, ParameterAttributes.None, "__1");
            patch.DefineParameter(2, ParameterAttributes.None, "__result");
            var il = patch.GetILGenerator();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(Bridge).GetMethod(nameof(IsAllyCard), Static)!);
            il.Emit(OpCodes.Brfalse_S, done);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldfld, mask);
            il.Emit(OpCodes.Ldc_I4, unplayable);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stfld, mask);
            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);
            return patch;
        }

        // The 1.0.10 importer calls Players.Single() here even without Mad Science.
        // Reserve only this seat's already committed post-combat upgrades.
        private static bool LocalCapacity(CombatState __0, ref int __result)
        {
            if (!CoopRun.IsMultiplayer(__0.RunState)) return true;
            var player = PartyCombatProjection.Owner(__0) ?? throw new InvalidOperationException("等待本机角色");
            int reserved = player.Creature.Powers.OfType<ImprovementPower>()
                .Where(power => power.Amount > 0).Sum(power => checked((int)decimal.Ceiling(power.Amount)));
            __result = Math.Max(0, player.Deck.Cards.Count(c => c.IsUpgradable) - reserved);
            return false;
        }

        internal Func<object> Prepare(CombatState state, CancellationToken token, int milliseconds)
        {
            var me = PartyCombatProjection.Owner(state) ?? throw new InvalidOperationException("等待本机角色");
            var config = settings.Invoke(null, null)!;
            var snapshot = policy.Invoke(null, [config, state, false, null, null])!;
            var type = snapshot.GetType();
            void Set(string name, object value) => type.GetProperty(name)!.SetValue(snapshot, value);
            int threads = (int)type.GetProperty("MaxDegreeOfParallelism")!.GetValue(snapshot)!;
            double seconds = (double)type.GetProperty("MaxCombatSolveSeconds")!.GetValue(snapshot)!;
            int cap = SolverPresentation.WorkerLimit;
            int available = Math.Clamp(System.Environment.ProcessorCount - 1, 1, 8);
            if (PartyCombatProjection.IsBot) available = Math.Max(1, available / state.Players.Count);
            Set("MaxDegreeOfParallelism", Math.Clamp(threads, 1, cap > 0 ? Math.Min(cap, available) : available));
            Set("BudgetOverrideMilliseconds", (int)Math.Clamp(seconds * 1000, 1, milliseconds));
            Set("TranspositionEntryLimit", 120000);
            Set("PredictPotionReward", false);
            // The standalone policy collects growth and relic targets for every seat.
            // A local projection cannot promise to trigger another player's relics.
            Set("RelicTargets", Array.CreateInstance(type.GetProperty("RelicTargets")!.PropertyType.GenericTypeArguments[0], 0));
            Set("IgnoreLongTermRewards", true);
            object root;
            capturingParty = true;
            try { root = capture.Invoke(null, [state, false, null, null])!; }
            finally { capturingParty = false; }
            var labels = names.Invoke(null, [state])!;
            var history = CombatManager.Instance.History.Entries;
            var potions = history.OfType<PotionUsedEntry>().Where(e => e.Potion.Owner == me)
                .Select(e => e.Potion.Id.Entry).ToArray();
            var lost = history.OfType<DamageReceivedEntry>().Where(e => e.Receiver == me.Creature)
                .Sum(e => Math.Max(0, e.Result.UnblockedDamage));
            // A small recoverable cost is worth taking a guaranteed win before a
            // teammate or shared RNG changes the following turn. Keep the solver's
            // own potion, death-save and theft constraints for any early acceptance.
            if (me.Creature.CurrentHp > 10)
            {
                Set("StopAtAcceptableBattleHpLoss", true);
                Set("AcceptableBattleHpLoss", lost + 2);
            }
            var spent = Activator.CreateInstance(damage, lost, 0, potions.Length, potions, 0)!;
            return () => solve.Invoke(null, [root, labels, spent, snapshot, token])!;
        }
    }

    private static Bridge? bridge;
    private static Func<(int, ulong)[]?, (int, ulong)[]?>? swapBlood;
    private Func<object> PrepareSearch(ApiCombatFrame frame, CancellationToken token, int budget)
    {
        Func<object> Capture() => hexRoute?.Prepare(token) ??
            (bridge ??= new Bridge()).Prepare(frame.Battle, token, budget);
        var me = frame.Actor;
        if (me == null || !me.PotionSlots.Any(p => p?.Id.Entry == "BLOOD_POTION")) return Capture();
        var swap = swapBlood ??= OfficialSolver.EmbeddedController?.Assembly.GetType("CombatSolver.CombatSeat")?
            .GetMethod("SwapBloodTargets", BindingFlags.Static | BindingFlags.NonPublic)?
            .CreateDelegate<Func<(int, ulong)[]?, (int, ulong)[]?>>();
        if (swap == null) return Capture();
        var targets = new List<(int, ulong)>();
        foreach (var action in frame.Options)
            if (action.Legal.Kind == "use_potion" &&
                action.Hint is { PotionSlot: int slot, Target.Player: { } recipient } &&
                me.PotionSlots[slot]?.Id.Entry == "BLOOD_POTION") targets.Add((slot, recipient.NetId));
        var previous = swap(targets.ToArray());
        try { return Capture(); }
        finally { swap(previous); }
    }
    private readonly Stopwatch clock = new();
    private Task<object>? job;
    private Task draining = Task.CompletedTask;
    private CancellationTokenSource? source;
    private CoopSolverMoves? route;
    private CoopHexRoute? hexRoute;
    private int? rootStamp;
    private int? faultStamp;
    private long nodes;
    private double routeSeconds;
    private int total;
    private bool winsNow;
    private ApiCombatOption? teamOverride;
    private CoopTurnSearch.Plan? tactics;
    private (int Depth, CoopTurnSearch.Outcome Outcome)? rescue;
    private bool evaluatingTeam;
    private bool checkingRoute;
    private int interruptions;
    private bool loggedProjectionError;

    internal void Reset()
    {
        Invalidate();
        interruptions = 0;
        route = null;
        hexRoute = null;
    }

    internal void Invalidate()
    {
        if (job != null) interruptions = Math.Min(3, interruptions + 1);
        evaluatingTeam = false;
        checkingRoute = false;
        tactics = null;
        rescue = null;
        // Keep only the drain task. A pause or disconnect may never poll again.
        if (job is { } previous && source is { } stop)
        {
            job = null;
            source = null;
            stop.Cancel();
            clock.Stop();
            draining = previous.ContinueWith(done =>
            {
                if (done.IsFaulted) _ = done.Exception;
                stop.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        route?.ForgetRoute();
        if (hexRoute?.SubmittedMove != true) hexRoute = null;
        teamOverride = null;
        rootStamp = faultStamp = null;
    }

    internal void Submitted(ApiCombatOption option, bool advisor = false)
    {
        // A team rescue can supersede the entire single-seat route. Carry its
        // objective only, never a blind sequence of stale cards or recipients.
        var completed = advisor && hexRoute == null && ReferenceEquals(option, teamOverride) &&
            tactics is { Saves: true, Depth: > 1, Best.Deaths: 0 } step && step.First == option.Legal.Id
            ? step : null;
        tactics = null;
        interruptions = 0;
        if (ReferenceEquals(option, teamOverride) || hexRoute == null && CoopSupport.IsSupport(option))
        {
            Reset();
            if (completed != null) rescue = (completed.Depth, completed.Best);
            return;
        }
        route?.Submitted(option);
        hexRoute?.Submitted(option);
        rootStamp = faultStamp = null;
    }

    internal ApiCombatOption? Poll(ApiCombatFrame frame, int plays, out SolverProgressView view)
    {
        if (frame.ChoiceKey == null) frame = CoopPotionSupport.Filter(frame);
        var chosen = Choose(frame, plays, out view);
        if (chosen == null || frame.ChoiceKey != null || chosen.Hint?.Card?.Id.Entry == "FRANTIC_ESCAPE" ||
            frame.Actor is not { PlayerCombatState: { } state } me ||
            CoopTactics.Sandpit(frame, me.Creature) is not { } pit) return chosen;

        // Inspect the live power on every dispatch, including cached steps,
        // emergency actions and end turn. Never interrupt a winning route.
        bool ending = chosen.Legal.Kind == "end_turn";
        if (winsNow && teamOverride == null && route != null ||
            !ending && (winsNow && teamOverride == null && hexRoute != null ||
            tactics?.Best.Win == true && chosen.Legal.Id == tactics.First)) return chosen;
        var escape = frame.Options.Where(o => o.Legal.Kind == "play_card" && o.Hint?.Card?.Id.Entry == "FRANTIC_ESCAPE")
            .MinBy(o => o.Cost ?? int.MaxValue);
        ApiCombatOption? rescue = null;
        if (escape != null && (pit.Amount == 1 || pit.Amount == 2 && (ending ||
            state.Energy - (chosen.Cost ?? 0) < escape.Cost &&
            CoopTeam.Incoming(frame, me.Creature) < me.Creature.CurrentHp + me.Creature.Block) ||
            pit.Amount == 3 && ending && pit.Owner.CurrentHp > 100))
            rescue = escape;
        else if (escape == null && pit.Amount == 1 && plays < 64)
            rescue = CoopTactics.FindEscape(frame, me, state);
        if (rescue == null || rescue.Legal.Id == chosen.Legal.Id) return chosen;
        route = null;
        hexRoute = null;
        teamOverride = rescue;
        view = new("deployment", "联机 · 脱离流沙", clock.Elapsed.TotalSeconds, nodes, CurrentAction: rescue.Legal.Label);
        GD.Print($"[SpireAutopilot] COOP_SANDPIT turn={frame.Turn} remaining={pit.Amount} energy={state.Energy} action={rescue.Legal.Id}");
        return rescue;
    }

    private ApiCombatOption? Choose(ApiCombatFrame frame, int plays, out SolverProgressView view)
    {
        view = new("waiting", "等待战斗选项");
        if (frame.ChoiceKey != null)
        {
            var choice = hexRoute?.Resolve(frame) ?? route?.Resolve(frame);
            if (choice != null) { view = Playing(choice); return choice; }
            Reset();
            view = new("deployment", "联机选牌");
            return CoopEndTurn.PickDiscard(frame) ?? CoopCombatPolicy.Pick(frame, plays);
        }

        if (hexRoute?.SubmittedMove == true) hexRoute = null;
        // Apply per-slot and global locks to the entire decision, including a
        // cached recommendation, a no-solution fallback and the final end turn.
        int stamp = CoopTeam.Stamp(frame);
        if (rootStamp is { } prior && prior != stamp) Invalidate();
        if (!draining.IsCompleted) { view = new("waiting", "更新联机路线"); return null; }
        try
        {
            bool hex = CoopHexRoute.Active(frame.Battle);
            if (rootStamp != null && (hexRoute != null) != hex ||
                hexRoute != null && !hexRoute.Current(frame, compareCounters: job?.IsCompleted != false))
            {
                Invalidate();
                view = new("waiting", "更新联机路线");
                return null;
            }
            if (rootStamp == stamp && teamOverride != null &&
                frame.Options.FirstOrDefault(o => o.Legal.Id == teamOverride.Legal.Id) is { } advised)
            {
                teamOverride = advised;
                view = Playing(advised);
                return advised;
            }
            if (faultStamp == stamp) return Emergency(frame, plays, out view);
            // A submitted vanilla step clears rootStamp but may leave a queued route.
            // Drop it if a Hextech effect appears before the next step.
            if (hex && route != null) route = null;
            if (!hex && frame.Options.Count == 1 && frame.Options[0].Legal.Kind == "end_turn")
            {
                if (route?.Resolve(frame) is { } end) { view = Playing(end); return end; }
                Invalidate();
                view = new("deployment", "回合结算");
                return frame.Options[0];
            }
            if (job != null)
            {
                if (!job.IsCompleted)
                {
                    view = Searching(hex);
                    return null;
                }
                object result;
                bool wasTeam = evaluatingTeam, wasChecking = checkingRoute;
                try { result = job.GetAwaiter().GetResult(); }
                finally { FinishJob(); }
                if (wasTeam)
                {
                    var (plan, take, hold) = ((CoopTurnSearch.Plan, bool, bool))result;
                    tactics = plan;
                    // Recheck the live team every step. An unchanged rescue with
                    // fewer steps left needs no second single-seat simulation.
                    if (rescue is { } priorRescue && plan.Saves && plan.Depth < priorRescue.Depth &&
                        plan.Best.Deaths == 0 && plan.Best.Loss <= priorRescue.Outcome.Loss &&
                        plan.Best.AllyLoss <= priorRescue.Outcome.AllyLoss && plan.Best.Price <= priorRescue.Outcome.Price &&
                        plan.Best.Critical <= priorRescue.Outcome.Critical && plan.Best.Kills >= priorRescue.Outcome.Kills &&
                        plan.HazardEnd == null && !plan.HasExplosions)
                        take = true;
                    rescue = null;
                    if (hold && frame.Options.FirstOrDefault(o => o.Legal.Kind == "end_turn") is { } done)
                    {
                        if (wasChecking && route?.Resolve(frame) is { Legal.Kind: "end_turn" } end)
                        {
                            view = Playing(end);
                            return end;
                        }
                        route = null;
                        teamOverride = done;
                        view = new("deployment", "保留药水", CurrentAction: done.Legal.Label);
                        return done;
                    }
                    if (wasChecking && route?.Resolve(frame) is { } queued)
                    {
                        if (CoopTactics.Prefer(plan, queued, winsNow) && TacticalMove(frame) is { } rescue)
                            return PlayTactic(frame, rescue, plan, out view);
                        return SelectMove(frame, queued, out view);
                    }
                    if (take && TacticalMove(frame) is { } quick)
                        return PlayTactic(frame, quick, plan, out view);
                    clock.Start();
                    StartSearch(frame, false);
                    view = Searching(false);
                    return null;
                }
                if (hexRoute != null)
                {
                    if (result is HexAssessment assessed)
                    {
                        tactics = assessed.Team;
                        result = assessed.Native;
                    }
                    hexRoute.Read(result, out int evaluated, out winsNow);
                    nodes = evaluated;
                    total = 1;
                    var next = hexRoute.Resolve(frame) ?? throw new InvalidOperationException("海克斯动作与本机合法动作不符");
                    if (tactics is { } team && CoopTactics.Prefer(team, next, winsNow)
                        && TacticalMove(frame) is { } better)
                        return PlayTactic(frame, better, team, out view);
                    var selected = SelectMove(frame, next, out view);
                    GD.Print($"[SpireAutopilot] COOP_HEX_SOLVE turn={frame.Turn} nodes={nodes} ms={clock.ElapsedMilliseconds} action={selected.Legal.Id} planned={next.Legal.Id} target={selected.Hint?.Target?.CombatId}");
                    return selected;
                }
                route = CoopSolverMoves.Read(result);
                routeSeconds = clock.Elapsed.TotalSeconds;
                total = route.Count;
                nodes = Convert.ToInt64(result.GetType().GetProperty("TotalExpandedNodes")!.GetValue(result));
                var endTurn = result.GetType().GetProperty("CombatEndedTurn")?.GetValue(result) as int?;
                winsNow = endTurn == frame.Turn;
                GD.Print($"[SpireAutopilot] COOP_SOLVE turn={frame.Turn} nodes={nodes} moves={total} ms={clock.ElapsedMilliseconds} endTurn={endTurn}");
                if (route.Resolve(frame) is not { } first)
                    throw new InvalidOperationException("搜索结果与本机合法动作不符");
                if (tactics is { } analysis && CoopTactics.Prefer(analysis, first, winsNow)
                    && TacticalMove(frame) is { } stronger)
                    return PlayTactic(frame, stronger, analysis, out view);
                return SelectMove(frame, first, out view);
            }
            if (hexRoute?.Resolve(frame) is { } proposed)
                return SelectMove(frame, proposed, out view);
            if (!hex && route?.Resolve(frame) is { } move)
            {
                // A skill can raise the next attack against both players, and another
                // play can add Wither even if the hand and energy still match the route.
                bool reassess = rootStamp == null && frame.Options.Count > 1 &&
                    (move.Legal.Kind == "end_turn" || !winsNow && (move.Legal.Kind == "use_potion" || CoopEndTurn.Pending(frame) ||
                     CoopCardOrder.Relevant(frame) ||
                     move.Hint?.Card is { } card && frame.Battle.Enemies.Any(enemy => enemy.IsAlive &&
                         (enemy.HasPower<WitheringPresencePower>() ||
                          card.Type == CardType.Skill && enemy.HasPower<EnragePower>()))));
                rootStamp = stamp;
                if (reassess)
                {
                    clock.Restart();
                    if (StartTeamSearch(frame))
                    {
                        checkingRoute = true;
                        view = Searching(false);
                        return null;
                    }
                    clock.Stop();
                }
                return SelectMove(frame, move, out view);
            }
            route = null;
            rootStamp = stamp;
            clock.Restart();
            if (hex || !StartTeamSearch(frame)) StartSearch(frame, hex);
            view = Searching(hex);
            return null;
        }
        catch (Exception ex)
        {
            FinishJob();
            route = null;
            hexRoute = null;
            faultStamp = stamp;
            GD.PrintErr("[SpireAutopilot] COOP_SOLVE_ERROR " + ex.GetBaseException());
            if (tactics is { } fallback && TacticalMove(frame) is { } usable)
                return PlayTactic(frame, usable, fallback, out view);
            return Emergency(frame, plays, out view);
        }
    }

    private CoopTactics? CaptureTeam(ApiCombatFrame frame)
    {
        try { return CoopTactics.Capture(frame); }
        catch (Exception ex)
        {
            if (!loggedProjectionError) GD.PrintErr("[SpireAutopilot] COOP_PROJECTION " + ex.GetBaseException());
            loggedProjectionError = true;
            return null;
        }
    }

    private bool StartTeamSearch(ApiCombatFrame frame)
    {
        var study = CaptureTeam(frame);
        if (study == null || study.Board.Moves.Length == 0) return false;
        source = new();
        var token = source.Token;
        evaluatingTeam = true;
        bool busy = interruptions >= 2;
        bool fast = SolverPresentation.MaxSpeed;
        job = Task.Run<object>(() =>
        {
            var plan = CoopTurnSearch.Search(study.Board, token);
            return (plan, study.TakePriority(plan, busy, fast),
                fast && study.OnlyBlockPotions && plan.First == null && plan.Start.Deaths == 0);
        }, token);
        return true;
    }

    private sealed record HexAssessment(object Native, CoopTurnSearch.Plan Team);

    private void StartSearch(ApiCombatFrame frame, bool hex)
    {
        rescue = null;
        source = new();
        var token = source.Token;
        hexRoute = hex ? new CoopHexRoute(frame) : null;
        bool active = frame.Battle.Players.Any(p => p != frame.Actor &&
            p.Creature.IsAlive && !CombatManager.Instance.IsPlayerReadyToEndTurn(p));
        int budget = !SolverPresentation.MaxSpeed ? 2200 :
            interruptions >= 2 ? 180 : active ? 520 : 1100;
        var solve = PrepareSearch(frame, token, budget);
        // The Hex arena models rune-specific effects but stops before a
        // multiplayer end step. Compare both projections of the same snapshot.
        if (hex && (CoopEndTurn.Pending(frame) || CoopCardOrder.Relevant(frame))
            && CaptureTeam(frame) is { Board.Moves.Length: > 0 } study)
            job = Task.Run<object>(() => new HexAssessment(solve(), CoopTurnSearch.Search(study.Board, token)), token);
        else job = Task.Run(solve, token);
    }

    private ApiCombatOption? TacticalMove(ApiCombatFrame frame) =>
        tactics?.First == null ? null : frame.Options.FirstOrDefault(o => o.Legal.Id == tactics.First &&
            (o.Legal.Kind != "use_potion" || CoopPotionSupport.Allowed(frame, o)));

    private ApiCombatOption PlayTactic(ApiCombatFrame frame, ApiCombatOption move, CoopTurnSearch.Plan plan,
        out SolverProgressView view)
    {
        route = null;
        // Keep an active arena stamp until dispatch, including any rune
        // change during the configured presentation delay.
        teamOverride = move;
        nodes = plan.Nodes;
        total = plan.Depth;
        string title = plan.Best.Win ? "联机 · 集火斩杀" : plan.Saves ? "联机 · 保全队伍" : "联机 · 团队配合";
        view = new("deployment", title, clock.Elapsed.TotalSeconds, nodes, CurrentAction: move.Legal.Label);
        GD.Print($"[SpireAutopilot] COOP_TEAM turn={frame.Turn} nodes={nodes} depth={total} ms={clock.ElapsedMilliseconds} action={move.Legal.Id} loss={plan.Start.Loss}->{plan.Best.Loss} deaths={plan.Start.Deaths}->{plan.Best.Deaths}");
        return move;
    }

    private ApiCombatOption SelectMove(ApiCombatFrame frame, ApiCombatOption move, out SolverProgressView view)
    {
        teamOverride = null;
        if (!winsNow && hexRoute == null && tactics is { } team && CoopCardOrder.EmptyAttackOnly(frame, team, move)
            && frame.Options.FirstOrDefault(o => o.Legal.Kind == "end_turn") is { } end)
        {
            route = null;
            teamOverride = move = end;
        }
        if ((!winsNow || move.Legal.Kind == "end_turn" ||
             move.Legal.Kind == "use_potion" && !CoopPotionSupport.Allowed(frame, move)) &&
            CoopTeam.Select(frame, move, false) is { } support
            && !ReferenceEquals(move, support))
        {
            teamOverride = support;
            view = new("deployment", "联机支援", clock.Elapsed.TotalSeconds, nodes, CurrentAction: support.Legal.Label);
            return support;
        }
        view = Playing(move);
        return move;
    }

    private SolverProgressView Searching(bool hex) =>
        checkingRoute || rescue != null ? new("waiting", "核对队伍状态") :
        new("search", hex ? "海克斯 · 联机求解" : "CombatSolver · 联机求解", clock.Elapsed.TotalSeconds);

    private SolverProgressView Playing(ApiCombatOption option) =>
        new("deployment", hexRoute != null ? "海克斯 · 联机路线" : "CombatSolver · 联机路线",
            route != null ? routeSeconds : clock.Elapsed.TotalSeconds, nodes,
            CompletedActions: hexRoute != null ? 0 : Math.Max(0, total - (route?.Count ?? 0)), TotalActions: total,
            CurrentAction: option.Legal.Label);

    private static ApiCombatOption? Emergency(ApiCombatFrame frame, int plays, out SolverProgressView view)
    {
        var option = CoopCombatPolicy.Pick(frame, plays);
        if (plays < 64) option = CoopTeam.Select(frame, option, false);
        view = new("deployment", "当前局面采用联机应急策略", CurrentAction: option?.Legal.Label);
        return option;
    }

    private void FinishJob()
    {
        evaluatingTeam = checkingRoute = false;
        if (job?.IsFaulted == true) _ = job.Exception;
        source?.Dispose();
        source = null;
        job = null;
        clock.Stop();
    }
}
