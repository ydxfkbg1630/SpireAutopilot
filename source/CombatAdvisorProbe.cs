using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal static class CombatAdvisorProbe
{
    internal static async Task<object> Verify(AutopilotHost host, CombatBridge bridge, Func<Task> nextFrame)
    {
        const BindingFlags members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var controller = OfficialSolver.FindController()!;
        var overlay = controller.Assembly.GetType("CombatSolver.SolverOverlay", true)!;
        var executor = RunManager.Instance.ActionExecutor;
        var played = new List<string>();
        var recorded = new List<string>();
        void OnAction(GameAction action)
        {
            if (action is PlayCardAction or UsePotionAction or EndPlayerTurnAction) played.Add(action.GetType().Name);
        }
        void AssertHidden()
        {
            foreach (string field in new[] { "_layer", "_postCombatWorldlineLayer" })
                if (overlay.GetField(field, members)?.GetValue(null) is CanvasLayer layer
                    && GodotObject.IsInstanceValid(layer) && layer.Visible)
                    throw new InvalidOperationException("Visible solver layer: " + field);
        }
        async Task<SolverProgressView> AwaitAdvice(long previous)
        {
            while (true)
            {
                var view = bridge.UpdateAdvice();
                AssertHidden();
                if (controller.GetProperty("IsDeploying", members)!.GetValue(null) is true)
                    throw new InvalidOperationException("Solver deployed in advice mode.");
                if (view.Mode == "advice" && bridge.AdvisoryRevision > previous) return view;
                await nextFrame();
            }
        }
        executor.BeforeActionExecuted += OnAction;
        bridge.PlayerCombatAction += recorded.Add;
        try
        {
            bridge.SetAutomaticDeploymentAllowed(false);
            var first = await AwaitAdvice(0);
            long firstRevision = bridge.AdvisoryRevision;
            overlay.GetMethod("ToggleVisibilityFromShortcut", members)!.Invoke(null, null);
            AssertHidden();
            for (int i = 0; i < 30; i++)
            {
                await nextFrame();
                if (bridge.UpdateAdvice() != first || bridge.AdvisoryRevision != firstRevision || played.Count != 0)
                    throw new InvalidOperationException("A stationary decision changed or played.");
            }
            var state = CombatManager.Instance.DebugOnlyGetState()!;
            var player = state.Players.Single();
            var card = PileType.Hand.GetPile(player).Cards
                .Where(c => c.CanPlay(out _, out _) && c.TargetType is TargetType.AnyEnemy or TargetType.Self)
                .OrderBy(c => first.CurrentAction?.Contains(c.Title) == true)
                .First();
            var target = card.TargetType == TargetType.AnyEnemy ? state.Enemies.First(e => e.IsAlive) : null;
            if (!card.TryManualPlay(target)) throw new InvalidOperationException("Manual card play was rejected.");
            var second = await AwaitAdvice(firstRevision);
            if (played.Count != 1 || played[0] != nameof(PlayCardAction))
                throw new InvalidOperationException("Unexpected native actions: " + string.Join(",", played));
            string expectedCard = "打出「" + card.Title + "」" + (target == null ? "" : " → " + target.Name);
            if (!recorded.SequenceEqual([expectedCard]))
                throw new InvalidOperationException("Unexpected actual card: " + string.Join(",", recorded));
            var potion = ModelDb.Potion<FirePotion>().ToMutable();
            if (!player.AddPotionInternal(potion, 0, silent: false).success)
                throw new InvalidOperationException("Could not prepare test potion.");
            var potionTarget = state.Enemies.First(e => e.IsAlive);
            potion.EnqueueManualUse(potionTarget);
            while (recorded.Count < 2) await nextFrame();
            string expectedPotion = "使用药水「" + potion.Title.GetFormattedText() + "」 → " + potionTarget.Name;
            if (recorded[1] != expectedPotion) throw new InvalidOperationException("Unexpected actual potion: " + recorded[1]);
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, player.PlayerCombatState!.TurnNumber));
            while (recorded.Count < 3) await nextFrame();
            if (recorded[2] != "结束回合" || played.Count != 3)
                throw new InvalidOperationException("Unexpected actual end turn: " + string.Join(",", recorded));
            bridge.PauseOwnedAutomation();
            overlay.GetMethod("Show", members)!.Invoke(null, [NGame.Instance!, "probe"]);
            overlay.GetMethod("ToggleVisibilityFromShortcut", members)!.Invoke(null, null);
            AssertHidden();
            return new { solver = controller.Assembly.GetName().Version?.ToString(), first = first.CurrentAction,
                manualCard = card.Title, second = second.CurrentAction, stableFrames = 30,
                actualActions = recorded, manualActions = played.Count, solverDeployments = 0, shortcutAndPauseHidden = true };
        }
        finally
        {
            bridge.PlayerCombatAction -= recorded.Add;
            executor.BeforeActionExecuted -= OnAction;
        }
    }
}
