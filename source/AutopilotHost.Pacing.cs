using Godot;
using MegaCrit.Sts2.Core.Nodes;

namespace SpireAutopilot;

public partial class AutopilotHost
{
    // Godot's delta can be scaled by combat speed or another mod. These are
    // player-facing seconds, measured independently of the scene clock.
    private ulong navigationReadyAt;
    private ulong NavigationDelayMs => (ulong)Math.Round(Math.Clamp(config.DecisionDelaySeconds, .3, 30) * 1000);
    private bool WaitingForNavigation => !config.AdvisorMode && Time.GetTicksMsec() < navigationReadyAt;

    private void NavigationSent(string? token)
    {
        lastActionToken = token;
        lastActionTime = clock;
        navigationReadyAt = Time.GetTicksMsec() + NavigationDelayMs;
        nextPoll = clock;
    }

    private bool DispatchNavigation(DecisionFrame frame, LegalAction action, bool keepPotions = false)
    {
        if (WaitingForNavigation || !game.TryExecuteCurrent(frame.Token, action.Id, keepPotions, frame)) return false;
        NavigationSent(frame.Token);
        panel.PlayActionCue(action.Kind);
        return true;
    }

    private async Task<bool> ExecuteNavigationAsync(DecisionFrame frame, LegalAction action, bool keepPotions, CancellationToken token)
    {
        if (frame.Scene == "NMapScreen")
        {
            var tree = GetTree();
            ulong until = navigationReadyAt;
            if (action.Kind == "travel")
            {
                game.UpdateMapRoute(route, RouteStyle, config.LocalNavigation && (!InParty || CoopNavigation));
                // Give deferred map controls a chance to appear. A sole Ancient
                // entrance or a mod without a drawable path still gets a dwell.
                ulong layoutDeadline = Time.GetTicksMsec() + 750;
                do
                {
                    await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                    token.ThrowIfCancellationRequested();
                    if (!game.TravelReady) return false;
                } while (NGame.Instance?.Transition.InTransition == true ||
                    route.Remaining.Count > 0 && !game.TravelRouteVisible && Time.GetTicksMsec() < layoutDeadline);
                // A visible node can still be waiting for the first render (shader
                // compilation, map transition). Count the dwell after that frame.
                if (!DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase))
                {
                    var frameNumber = Engine.GetFramesDrawn();
                    ulong drawDeadline = Time.GetTicksMsec() + 1_000;
                    do
                    {
                        await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                        token.ThrowIfCancellationRequested();
                        if (!game.TravelReady) return false;
                    } while (Engine.GetFramesDrawn() == frameNumber && Time.GetTicksMsec() < drawDeadline);
                }
                until = Time.GetTicksMsec() + NavigationDelayMs;
            }
            while (Time.GetTicksMsec() < until)
            {
                await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                token.ThrowIfCancellationRequested();
                if (!game.TravelReady) return false;
            }
        }
        token.ThrowIfCancellationRequested();
        // Native dispatch re-captures the token and legal actions after the wait.
        return enabled && !exiting && !config.AdvisorMode && DispatchNavigation(frame, action, keepPotions);
    }
}
