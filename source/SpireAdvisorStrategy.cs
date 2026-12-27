using System.Diagnostics;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAutopilot;

internal static class SpireAdvisorStrategy
{
    internal static Task<ModelDecision?> ChooseAsync(DecisionFrame frame, CancellationToken cancellationToken) =>
#if SPIRE_AUTOPILOT_WORKSHOP
        Task.FromResult<ModelDecision?>(null);
#else
        SpireAdvisorBridge.ChooseStrategyAsync(frame, cancellationToken);
#endif
}

#if !SPIRE_AUTOPILOT_WORKSHOP
internal sealed partial class SpireAdvisorBridge
{
    // Scoped only to the synchronous Scan inside Step on the game thread. The combat scanner
    // and the standalone advisor retain their usual input, presentation and execution guards.
    [ThreadStatic] private static bool ReadingStrategy;
    private static bool strategyWarning;
    private static long reconnectAfter;

    // Read and map native references synchronously, before another Step reuses the scanner's lists.
    // The host independently re-captures and validates the frame token before executing the action.
    internal static async Task<ModelDecision?> ChooseStrategyAsync(DecisionFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (frame.IsCombatDecision || frame.Actions.Count == 0 || embedded == null || binding is not { } api ||
            SynchronizationContext.Current == null || frame.Scene is "ConnectionTest" or "PilotChat" or "RunReflection") return null;
        try
        {
            var run = RunManager.Instance.DebugOnlyGetState();
            if (run?.Players.Count != 1 || CombatManager.Instance.IsInProgress || compatibilityIssue != null) return null;
            var screen = GameAdapter.AdvisorScreen(frame);
            if (screen == null) return null;
            if (!started) new SpireAdvisorBridge().Prepare();
            var elapsed = Stopwatch.StartNew();
            bool Active() => !CombatManager.Instance.IsInProgress && ReferenceEquals(run, RunManager.Instance.DebugOnlyGetState())
                && !RunManager.Instance.IsChangingRooms && !RunManager.Instance.IsPaused
                && ReferenceEquals(screen, GameAdapter.AdvisorScreen(frame));
            object? loop;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!Active() || compatibilityIssue != null) return null;
                loop = api.Loop.GetValue(null);
                if (loop != null)
                {
                    // The embedded loop has no OnFrame. Drive the handshake here even if
                    // the player uses another combat engine or starts the helper mid-run.
                    api.CheckReconnect.Invoke(loop, null);
                    api.PollControl.Invoke(loop, null);
                    if (api.IsConnected(loop)) break;
                }
                if (Environment.TickCount64 < reconnectAfter) return null;
                if (api.Server.GetValue(null) is { } server &&
                    api.ServerState.GetValue(server)?.ToString() is "NoPython" or "InstallFailed" or "Failed" or "NoServerFiles")
                    return null;
                if (elapsed.ElapsedMilliseconds >= 6000)
                {
                    // A disconnected mobile helper should not add a cold-start delay to every decision.
                    reconnectAfter = Environment.TickCount64 + 30000;
                    return null;
                }
                await Task.Delay(50, token);
            }
            reconnectAfter = 0;
            elapsed.Restart();
            object? serial = null;
            while (elapsed.ElapsedMilliseconds < 5000)
            {
                token.ThrowIfCancellationRequested();
                if (!Active() || !ReferenceEquals(loop, api.Loop.GetValue(null)) || !api.IsConnected(loop) ||
                    (serial != null && !Equals(serial, api.Serial.GetValue(loop)))) return null;
                api.CheckReconnect.Invoke(loop, null);
                api.PollControl.Invoke(loop, null);
                api.PollReply.Invoke(loop, null);
                if (serial == null || Equals(api.LastHash.GetValue(loop), 0UL))
                {
                    try
                    {
                        ReadingStrategy = true;
                        StepWithForecast(api, loop);
                    }
                    finally { ReadingStrategy = false; }
                    serial = api.Serial.GetValue(loop);
                }
                if (api.LastScan.GetValue(loop) is not { } scan) return null;
                if (Equals(api.ScanState.GetValue(scan), api.Busy) && elapsed.ElapsedMilliseconds < 450)
                {
                    serial = null;
                    await Task.Delay(40, token);
                    continue;
                }
                if (api.ScanState.GetValue(scan)?.ToString() is not ("Ask" or "Auto") ||
                    api.ScanDecision.GetValue(scan) is not { } decision || api.Kind.GetValue(decision)?.ToString() is not { } kind ||
                    !Matches(frame.Scene, kind) || api.Actions.GetValue(decision) is not System.Collections.IList actions ||
                    api.ServerError.GetValue(loop) is string { Length: > 0 }) return null;
                ModelDecision? MapRow(int row)
                {
                    if ((uint)row >= (uint)actions.Count || actions[row] is not { } action ||
                        api.Source.GetValue(action) is not { } source || api.Verb.GetValue(action)?.ToString() is not { } verb)
                        return null;
                    int aux = verb == "CrystalClick" ? (int)Field(action.GetType(), "Aux").GetValue(action)! : 0;
                    object? selection = kind == "CardSelect" && verb == "SelectCard"
                        ? scan.GetType().GetField("Selection", Members)?.GetValue(scan) : null;
                    var target = GameAdapter.AdvisorAction(frame, screen, kind, verb, api.RefObject.GetValue(source),
                        (int)api.RefIndex.GetValue(source)!, aux, selection);
                    return target == null ? null : new ModelDecision(target.Id, "");
                }
                if (api.ScanState.GetValue(scan)?.ToString() == "Auto")
                    return MapRow((int)api.AutoIndex.GetValue(scan)!);
                if (api.AskReply.GetValue(loop) is JsonObject reply && reply["actions"] is JsonArray ranks)
                {
                    if ((bool)api.ModelSwitching.GetValue(loop)! || (bool)api.CharacterMismatch.Invoke(loop, null)!) return null;
                    RememberForecast(api, loop, reply);
                    // Never substitute a lower rank: it might skip a reward while the top card is unavailable.
                    if (ranks.Count == 0 || ranks[0]?["row"] is not JsonValue value || !value.TryGetValue(out int best))
                        return null;
                    return MapRow(best);
                }
                await Task.Delay(15, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            if (!strategyWarning) Godot.GD.PushWarning("[SpireAutopilot] SpireAdvisor strategy: " + error.GetBaseException().GetType().Name);
            strategyWarning = true;
        }
        return null;
    }

    private static bool Matches(string scene, string kind) => kind switch
    {
        "CardReward" => scene == "NCardRewardSelectionScreen",
        "CardSelect" => scene.Contains("Select", StringComparison.Ordinal),
        "Bundle" => scene == "NChooseABundleSelectionScreen",
        "Reward" => scene == "NRewardsScreen",
        "Treasure" => scene is "NTreasureRoom" or "NChooseARelicSelection",
        "Map" => scene == "NMapScreen",
        "Event" => scene == "NEventRoom",
        "Shop" => scene is "NMerchantRoom" or "NStandardMerchantRoom" or "NEventRoom" or
            "NMerchantInventory" or "NFakeMerchant" or "NFakeMerchantInventory",
        "Rest" => scene == "NRestSiteRoom",
        "Crystal" => scene == "NCrystalSphereScreen",
        _ => false
    };
}
#endif
