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
            var player = GameAdapter.LocalCombatPlayer(__0) ?? throw new InvalidOperationException("等待本机角色");
            int reserved = player.Creature.Powers.OfType<ImprovementPower>()
                .Where(power => power.Amount > 0).Sum(power => checked((int)decimal.Ceiling(power.Amount)));
            __result = Math.Max(0, player.Deck.Cards.Count(c => c.IsUpgradable) - reserved);
            return false;
        }

        internal Func<object> Prepare(CombatState state, CancellationToken token)
        {
            var me = GameAdapter.LocalCombatPlayer(state) ?? throw new InvalidOperationException("等待本机角色");
            var config = settings.Invoke(null, null)!;
            var snapshot = policy.Invoke(null, [config, state, false, null, null])!;
            var type = snapshot.GetType();
            void Set(string name, object value) => type.GetProperty(name)!.SetValue(snapshot, value);
            int threads = (int)type.GetProperty("MaxDegreeOfParallelism")!.GetValue(snapshot)!;
            double seconds = (double)type.GetProperty("MaxCombatSolveSeconds")!.GetValue(snapshot)!;
            int cap = SolverPresentation.WorkerLimit;
            Set("MaxDegreeOfParallelism", Math.Clamp(threads, 1, cap > 0 ? Math.Min(cap, 4) : 4));
            Set("BudgetOverrideMilliseconds", (int)Math.Clamp(seconds * 1000, 1, 2200));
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
    private readonly Stopwatch clock = new();
    private Task<object>? job;
    private Task draining = Task.CompletedTask;
    private CancellationTokenSource? source;
    private CoopSolverMoves? route;
    private CoopHexRoute? hexRoute;
    private int? rootStamp;
    private int? faultStamp;
    private long nodes;
    private int total;
    private bool winsNow;
    private ApiCombatOption? teamOverride;

    internal void Reset()
    {
        Invalidate();
        route = null;
        hexRoute = null;
    }

    internal void Invalidate()
    {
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

    internal void Submitted(ApiCombatOption option)
    {
        if (ReferenceEquals(option, teamOverride) || hexRoute == null && CoopSupport.IsSupport(option)) { Reset(); return; }
        route?.Submitted(option);
        hexRoute?.Submitted(option);
        rootStamp = faultStamp = null;
    }

    internal ApiCombatOption? Poll(ApiCombatFrame frame, int plays, out SolverProgressView view)
    {
        view = new("waiting", "等待战斗选项");
        if (frame.ChoiceKey != null)
        {
            var choice = hexRoute?.Resolve(frame) ?? route?.Resolve(frame);
            if (choice != null) { view = Playing(choice); return choice; }
            Reset();
            view = new("deployment", "联机选牌");
            return CoopCombatPolicy.Pick(frame, plays);
        }

        if (hexRoute?.SubmittedMove == true) hexRoute = null;
        int stamp = CoopTeam.Stamp(frame);
        if (rootStamp is { } prior && prior != stamp) Invalidate();
        if (!draining.IsCompleted) { view = new("waiting", "更新联机路线"); return null; }
        if (faultStamp == stamp)
            return Emergency(frame, plays, out view);
        try
        {
            bool hex = CoopHexRoute.Active(frame.Battle);
            // A submitted vanilla step clears rootStamp but may leave a queued route.
            // Drop it if a Hextech effect appears before the next step.
            if (hex && route != null) route = null;
            if (rootStamp != null && (hexRoute != null) != hex ||
                hexRoute != null && !hexRoute.Current(frame, compareCounters: job?.IsCompleted != false))
            {
                Invalidate();
                view = new("waiting", "更新联机路线");
                return null;
            }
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
                try { result = job.GetAwaiter().GetResult(); }
                finally { FinishJob(); }
                if (hexRoute != null)
                {
                    hexRoute.Read(result, out int evaluated, out winsNow);
                    nodes = evaluated;
                    total = 1;
                    var next = hexRoute.Resolve(frame) ?? throw new InvalidOperationException("海克斯动作与本机合法动作不符");
                    var selected = SelectMove(frame, next, out view);
                    GD.Print($"[SpireAutopilot] COOP_HEX_SOLVE turn={frame.Turn} nodes={nodes} ms={clock.ElapsedMilliseconds} action={selected.Legal.Id} planned={next.Legal.Id} target={selected.Hint?.Target?.CombatId}");
                    return selected;
                }
                route = CoopSolverMoves.Read(result);
                total = route.Count;
                nodes = Convert.ToInt64(result.GetType().GetProperty("TotalExpandedNodes")!.GetValue(result));
                var endTurn = result.GetType().GetProperty("CombatEndedTurn")?.GetValue(result) as int?;
                winsNow = endTurn == frame.Turn;
                GD.Print($"[SpireAutopilot] COOP_SOLVE turn={frame.Turn} nodes={nodes} moves={total} ms={clock.ElapsedMilliseconds} endTurn={endTurn}");
                if (route.Resolve(frame) is not { } first)
                    throw new InvalidOperationException("搜索结果与本机合法动作不符");
                return SelectMove(frame, first, out view);
            }
            if (hexRoute?.Resolve(frame) is { } proposed)
                return SelectMove(frame, proposed, out view);
            if (!hex && route?.Resolve(frame) is { } move)
            {
                rootStamp = stamp;
                return SelectMove(frame, move, out view);
            }
            route = null;
            rootStamp = stamp;
            clock.Restart();
            source = new();
            var token = source.Token;
            hexRoute = hex ? new CoopHexRoute(frame) : null;
            var solve = hexRoute?.Prepare(token) ?? (bridge ??= new Bridge()).Prepare(frame.Battle, token);
            job = Task.Run(solve, token);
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
            return Emergency(frame, plays, out view);
        }
    }

    private ApiCombatOption SelectMove(ApiCombatFrame frame, ApiCombatOption move, out SolverProgressView view)
    {
        teamOverride = null;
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
        new("search", hex ? "海克斯 · 联机求解" : "CombatSolver · 联机求解", clock.Elapsed.TotalSeconds);

    private SolverProgressView Playing(ApiCombatOption option) =>
        new("deployment", hexRoute != null ? "海克斯 · 联机路线" : "CombatSolver · 联机路线", clock.Elapsed.TotalSeconds, nodes,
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
        if (job?.IsFaulted == true) _ = job.Exception;
        source?.Dispose();
        source = null;
        job = null;
        clock.Stop();
    }
}
