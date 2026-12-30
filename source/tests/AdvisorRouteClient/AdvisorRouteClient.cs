using System.Collections;
using System.Runtime.Loader;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;
using SpireAutopilot;

// Separate test mod: runs the packaged host and solver, including their normal startup callbacks.
[ModInitializer(nameof(Start))]
public static class AdvisorRouteClient
{
    private const string Seed = "SAPPHIRE0526";
    private static readonly string? Output = System.Environment.GetEnvironmentVariable("ADVISOR_ROUTE_OUTPUT");

    public static void Start()
    {
        if (string.IsNullOrEmpty(Output) ||
            !Path.GetFullPath(OS.GetUserDataDir()).StartsWith(Path.GetDirectoryName(Output)! + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)) return;

        var patcher = new Harmony("SpireAutopilot.Tests.AdvisorRoute");
        patcher.Patch(AccessTools.Method(typeof(NGame), "_Ready"),
            postfix: new HarmonyMethod(typeof(AdvisorRouteClient), nameof(Ready)));
    }

    private static void Ready(NGame __instance) => Callable.From(() => { _ = Run(__instance); }).CallDeferred();

    private static object? Read(object? obj, string property) =>
        obj == null ? null : AccessTools.Property(obj.GetType(), property).GetValue(obj);

    private static T Field<T>(object obj, string name) => (T)AccessTools.Field(obj.GetType(), name).GetValue(obj)!;

    private static IEnumerable<Node> Descendants(Node root) =>
        root.GetChildren().SelectMany(child => Descendants(child).Prepend(child));

    private static async Task Run(NGame game)
    {
        var steps = new List<object>();
        bool hex = System.Environment.GetEnvironmentVariable("ADVISOR_HEX_ARENA") == "1";
        bool deviate = System.Environment.GetEnvironmentVariable("ADVISOR_ROUTE_DEVIATE") == "1";
        var report = new Dictionary<string, object?> { ["passed"] = false, ["deviate"] = deviate, ["seed"] = Seed, ["steps"] = steps };
        var manager = CombatManager.Instance;
        var run = RunManager.Instance;
        var tree = game.GetTree();
        async Task Wait(Func<bool> condition, string stage)
        {
            long until = System.Environment.TickCount64 + 30000;
            while (!condition())
            {
                if (System.Environment.TickCount64 > until) throw new TimeoutException(stage);
                await game.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
        }
        try
        {
            await Wait(() => Descendants(tree.Root).OfType<NMainMenu>().Any(m => m.IsNodeReady()) &&
                !game.Transition.InTransition && game.HasNode("SpireAutopilotHost"), "main menu");
            var host = game.GetNode<AutopilotHost>("SpireAutopilotHost");
            var bridge = Field<CombatBridge>(host, "combat");
            var cfg = Field<AutopilotConfig>(host, "config");
            if (!cfg.AdvisorMode || !cfg.AutoCombat || cfg.BattleMethod != CombatMethod.CombatSolver || !cfg.LocalBattleOnly)
                throw new InvalidOperationException("Expected local CombatSolver advice.");
            void Toggle() => AccessTools.Method(typeof(AutopilotHost), "Toggle").Invoke(host, null);
            if (Field<bool>(host, "enabled")) Toggle();

            var player = Player.CreateForNewRun(ModelDb.AllCharacters.Single(c => c.Id.Entry == (hex ? "REGENT" : "IRONCLAD")), UnlockState.all, 1UL);
            await game.StartNewSingleplayerRun(player, false, ActModel.GetDefaultList(), [], Seed, GameMode.Standard, false, 0);
            await Wait(() => !game.Transition.InTransition, "start run");
            // On a fresh profile the spare-energy and reshuffle tutorials interrupt the turn transition.
            SaveManager.Instance.SetFtuesEnabled(false);
            if (hex)
            {
                var rune = ModelDb.GetById<RelicModel>(ModelDb.GetId(AccessTools.TypeByName("HextechRunes.LoopRune")));
                player.AddRelicInternal(rune.ToMutable(), silent: true);
                foreach (var card in player.Deck.Cards.ToArray()) player.Deck.RemoveInternal(card, silent: true);
                // Every draw offers a real choice, but the player never plays it in this test.
                var quasar = ModelDb.Card<MegaCrit.Sts2.Core.Models.Cards.Quasar>();
                for (int i = 0; i < 10; i++)
                    player.Deck.AddInternal(player.RunState.CreateCard(quasar, player), silent: true);
            }
            int actions = 0;
            run.ActionExecutor.BeforeActionExecuted += action =>
            {
                if (action is PlayCardAction or UsePotionAction or EndPlayerTurnAction) actions++;
            };
            var encounter = ModelDb.AllEncounters.Single(e => e.GetType().Name == "MawlerNormal");
            await run.EnterRoomDebug(RoomType.Monster, model: encounter.ToMutable(), showTransition: false);
            await Wait(() => manager.IsInProgress && player.PlayerCombatState?.Phase == PlayerTurnPhase.Play &&
                !manager.PlayerActionsDisabled, "opening draw");
            var playerState = player.PlayerCombatState!;
            var battle = manager.DebugOnlyGetState()!;
            var binding = typeof(CombatBridge).Assembly.GetType("SpireAutopilot.OfficialSolver", true)!;
            var controller = (Type)AccessTools.Method(binding, "FindController", Type.EmptyTypes).Invoke(null, null)!;
            report["solver"] = controller.Assembly.FullName;
            if (hex)
            {
                var sim = controller.Assembly.GetType("CombatSolver.HexSimulation", true)!;
                var capture = (Delegate)AccessTools.Method(sim, "Capture").Invoke(null, [battle])!;
                var result = await Task.Run(() => capture.DynamicInvoke(CancellationToken.None)!);
                int evaluated = (int)Read(result, "Evaluated")!;
                var arena = AssemblyLoadContext.All.Single(a => a.Name == "SpireAutopilot.HexArena");
                var managerType = arena.Assemblies.Single(a => a.GetName().Name == "hxg2")
                    .GetType("MegaCrit.Hxg2.Core.Combat.CombatManager", true)!;
                var isolated = AccessTools.Property(managerType, "Instance").GetValue(null);
                var ended = AccessTools.Field(managerType, "CombatEnded").GetValue(isolated) as Delegate;
                int listeners = ended?.GetInvocationList().Count(d => d.Target?.GetType().Name is
                    "RewardSynchronizer" or "NetCombatCardDb") ?? 0;
                report["evaluated"] = evaluated;
                report["retainedListeners"] = listeners;
                report["nativeActions"] = actions;
                if (evaluated < 2 || listeners != 0 || actions != 0 || playerState.Stars < 2)
                    throw new InvalidOperationException("Expected an isolated multi-branch Quasar search with no retained listeners.");
                report["passed"] = true;
                return;
            }
            var session = AccessTools.Field(controller, "_combat").GetValue(null)!;
            int Searches() => (int)Read(session, "SearchesStarted")!;
            object[] Plan() => ((IEnumerable)Read(Read(Read(session, "LatestResult"), "BestNode"), "Actions")!).Cast<object>().ToArray();
            bool ReadyAfter(long revision) => playerState.Phase == PlayerTurnPhase.Play && !manager.PlayerActionsDisabled &&
                run.ActionQueueSet.IsEmpty && run.ActionExecutor.CurrentlyRunningAction == null &&
                bridge.AdvisoryRevision > revision && bridge.GetProgress().Mode == "advice";

            report["searchesBeforeEnable"] = Searches();
            Toggle();
            await Wait(() => ReadyAfter(0), "opening advice");
            report["initialSearches"] = Searches();
            if (Searches() != 1 || actions != 0)
                throw new InvalidOperationException($"Opening had {Searches()} searches and {actions} native inputs.");

            // Snapshot the full original plan once. The solver may keep that result intact
            // or replace it with a suffix. Compare the displayed hint against the snapshot.
            var plan = Plan();
            bool deviated = false;
            int cursor = 0, openingCards = 0, transitions = 0;
            while (manager.IsInProgress)
            {
                var step = plan[cursor++];
                int turn = playerState.TurnNumber;
                var hint = Read(bridge, "Hint");
                var card = Read(hint, "Card") as CardModel;
                var target = Read(hint, "Target") as Creature;
                var kind = Read(step, "Kind")!.ToString();
                bool end = kind == "EndTurn";
                if ((int)Read(step, "Turn")! != turn || (end
                    ? hint != null || bridge.GetProgress().CurrentAction != "结束回合"
                    : kind != "PlayCard" || card == null || card.Id.Entry != (string?)Read(step, "CardId") ||
                      target?.CombatId != (uint?)Read(step, "TargetCombatId")))
                    throw new InvalidOperationException($"Displayed hint diverged at turn {turn}, step {cursor}.");

                bool change = false;
                if (deviate && !deviated && turn >= 2 && card != null &&
                    playerState.Hand.Cards.FirstOrDefault(c => c.Id != card.Id && c.CanPlayTargeting(null)) is { } alternative)
                {
                    card = alternative;
                    target = null;
                    change = deviated = true;
                }

                long revision = bridge.AdvisoryRevision;
                if (end)
                {
                    var button = NCombatRoom.Instance!.Ui!.EndTurnButton;
                    await Wait(() => button.IsEnabled, "end turn button");
                    button.ForceClick();
                }
                else
                {
                    if (!card!.TryManualPlay(target)) throw new InvalidOperationException("Manual play rejected.");
                    if (turn == 1) openingCards++;
                }
                await Wait(() => !manager.IsInProgress ||
                    (actions > steps.Count && (!end || playerState.TurnNumber > turn) && ReadyAfter(revision)), "advice after " + cursor);
                if (end && manager.IsInProgress) transitions++;
                int count = Searches();
                steps.Add(new { turn, actual = card?.Id.Entry ?? "EndTurn", change, searches = count });
                if (actions != steps.Count || count != (deviated ? 2 : 1))
                    throw new InvalidOperationException($"Step {steps.Count}: {actions} native inputs, {count} searches.");
                if (change)
                {
                    plan = Plan();
                    cursor = 0;
                }
            }

            report["turnChanges"] = transitions;
            report["openingCards"] = openingCards;
            report["searches"] = Searches();
            if (deviate != deviated || openingCards < 2 || transitions < 1 || cursor != plan.Length ||
                !player.Creature.IsAlive || battle.Enemies.Any(c => c.IsAlive) || Field<int>(host, "totalRequests") != 0)
                throw new InvalidOperationException("Expected a manual multi-turn victory without API requests.");
            report["passed"] = true;
        }
        catch (Exception ex) { report["error"] = ex.ToString(); }
        finally
        {
            File.WriteAllText(Output!, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            tree.Quit();
        }
    }
}
